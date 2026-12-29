using System.Diagnostics;

namespace DK.Vm;

public sealed record DevSettings(string VmId = "", bool Enabled = false, bool AutoStart = true,
    bool Background = true, bool StopAfter = false, int KeepDays = 7, int MaxMiB = 1024);
public sealed record DevRequest(string Action, string VmId = "", string Source = "", string Application = "",
    string LeaseId = "", string RunId = "", Profile? Expected = null);
public sealed record DevProgress(string RunId, string Step, DateTimeOffset Updated);

// Only the chosen profile participates in the no-registration workflow. Existing project tools
// keep their original scope. A temporary project belongs to a single lease, never to the catalog.
public sealed class Development(Catalog db)
{
    public const Access All = Access.Read | Access.Capture | Access.Logs | Access.Deploy | Access.Launch | Access.Inspect | Access.Input;
    public Profile? Default => db.All().SingleOrDefault(p => p.Development?.VmId == p.Id);
    public DevSettings Settings => Default?.Development ?? new();
    public string Inbox => LocalPath.Below(db.Root, "Inbox");
    internal bool Enabled(Profile p) => p.Development is { Enabled: true } s && s.VmId == p.Id && p.Ai.HasFlag(All) && (db.Mock || p.FromCodex);
    public bool Available => Default is { } p && Enabled(p);

    public void Save(Profile expected, DevSettings settings, bool preserveAccess = false)
    {
        if (settings.VmId != "" && settings.VmId != expected.Id || settings.KeepDays is < 1 or > 365 ||
            settings.MaxMiB is < 1 or > 102400) throw new VmException("BAD_REQUEST");
        if (preserveAccess && (settings.Enabled || expected.Development?.Enabled == true)) throw new VmException("NOT_ALLOWED");
        if (settings.Enabled)
        {
            if (!db.Mock && !expected.FromCodex) throw new VmException("UNSUPPORTED");
            if (!db.Mock) Legacy.Verify(expected);
            Directory.CreateDirectory(Inbox);
        }
        db.SetDevelopment(expected, settings with { VmId = expected.Id }, preserveAccess);
    }

    public static string[] Applications(string source) => Packages.Applications(source, default);

    string ProgressPath(Profile p) => LocalPath.Below(db.Root, @"progress\" + p.Id + ".json");
    public DevProgress? Progress(Profile p) => Disk.Read<DevProgress?>(ProgressPath(p), null);

    public long Prune(Profile p)
    {
        var current = db.Get(p.Id);
        if (!current.SameTarget(p)) throw new VmException("STALE");
        var s = current.Development ?? new();
        return new History(db).Prune(current, (long)s.MaxMiB * 1024 * 1024, s.KeepDays, true);
    }

    public async Task<Reply> Execute(DevRequest request, Caller caller, CancellationToken ct = default, IProgress<string>? progress = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(270));
        try
        {
            return await Task.Run(() => Dispatch(request, caller, limit.Token, progress), limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return Reply.Failure(ct.IsCancellationRequested ? "CANCELLED" : "TIMEOUT"); }
        catch (InvalidDataException) { return Reply.Failure("INVALID_ARCHIVE"); }
        catch (Exception ex) { return Reply.Failure(Messages.Code(ex)); }
    }

    async Task<Reply> Dispatch(DevRequest r, Caller caller, CancellationToken ct, IProgress<string>? progress)
    {
        var p = r.VmId == "" ? Default ?? throw new VmException(caller == Caller.Desktop ? "NO_DEFAULT" : "NOT_ALLOWED") : db.Get(r.VmId);
        bool desktop = caller == Caller.Desktop;
        if (r.Expected != null && (!r.Expected.SameTarget(p) || r.Expected.Development != p.Development))
            throw new VmException("STALE");
        if (!desktop && r.Action != "finish" && !Enabled(p)) throw new VmException("NOT_ALLOWED");
        if (r.Action == "session") return Session(p);
        if (r.Action == "finish") return await Finish(p, r, caller, ct);
        if (r.Action is not ("run" or "test" or "prepare" or "start" or "stop" or "suspend" or "observe"))
            throw new VmException("BAD_REQUEST");
        string key = Guid.NewGuid().ToString("N");
        var clock = Stopwatch.StartNew();
        var history = new History(db);
        bool warning = false;
        void Step(string label)
        {
            progress?.Report(label);
            try { Disk.Write(ProgressPath(p), new DevProgress(key, label, DateTimeOffset.UtcNow)); }
            catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
        }
        Reply Complete(Reply result)
        {
            Step(result.Ok ? (result.LeaseId == "" ? "완료" : "실행 요청 완료 · 확인 중") : Messages.Describe(result.Code));
            try { history.Record(p, new(r.Action, p.Id, RunId: key), result, clock.ElapsedMilliseconds, ""); }
            catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
            return result with { HistoryWarning = result.HistoryWarning || warning };
        }

        Project? project = null;
        string source = "";
        if (r.Action is "run" or "test")
        {
            progress?.Report("보낼 파일 확인");
            source = desktop ? LocalPath.Plain(r.Source) : Packages.FromInbox(Inbox, r.Source);
            var apps = Packages.Applications(source, ct);
            if (apps.Length == 0) return Reply.Failure("ARTIFACT_MISSING");
            if (r.Application == "" && apps.Length > 1)
                return new(false, "SELECT_APP", p.Id, Evidence: new { applications = apps.Take(100), total = apps.Length });
            var app = r.Application == "" ? apps[0] : apps.SingleOrDefault(x =>
                x.Equals(r.Application.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
            if (app == null) return Reply.Failure("ARTIFACT_MISSING");
            project = new("빠른 실행", Directory.Exists(source) ? source : Path.GetDirectoryName(source)!, app);
        }

        var ops = new Operations(db);
        Lease claim;
        using (var guard = new LeaseGuard(db, p))
        {
            var current = db.Get(p.Id);
            if (!p.SameTarget(current) || p.Development != current.Development) throw new VmException("STALE");
            if (!desktop && !Enabled(current)) throw new VmException("NOT_ALLOWED");
            p = current;
            if (guard.Current != null || !db.Mock && Bridge.OtherVmrun()) throw new VmException("BUSY");
            var settings = p.Development ?? new();
            if (!db.Mock && !p.FromCodex && r.Action != "observe") throw new VmException("UNSUPPORTED");
            if (project == null)
            {
                Step(r.Action switch { "start" => "시작 중", "stop" => "정상 종료 중", "suspend" => "일시 중지 중",
                    "observe" => "전원 확인", _ => "VM 시작 및 로그인 상태 확인" });
                var state = r.Action switch
                {
                    "observe" => await VmPower.Observe(p, db.Mock, ct),
                    "prepare" => await VmPower.Prepare(p, db.Mock, settings.AutoStart, settings.Background, ct, caller == Caller.Mcp),
                    _ => await VmPower.Change(p, db.Mock, r.Action, settings.Background, ct, caller == Caller.Mcp)
                };
                bool ok = state.Code == "OK" || r.Action == "observe" &&
                    state.Code is "TOOLS_READY" or "TOOLS_NOT_READY" or "STOPPED" or "SUSPENDED";
                try { db.UpdateState(p.Id, state, Messages.Describe(state.Code)); }
                catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
                return Complete(new(ok, ok ? "OK" : state.Code, p.Id, Evidence: state));
            }

            claim = guard.Acquire(p, "", caller);
            key = claim.RunId;
            try
            {
                Step("VM 준비 · 전원 및 로그인 확인");
                long bootFrom = DateTimeOffset.UtcNow.UtcTicks;
                var state = await VmPower.Prepare(p, db.Mock, settings.AutoStart, settings.Background, ct, caller == Caller.Mcp);
                db.UpdateState(p.Id, state, "빠른 실행 · " + state.Code);
                if (state.Code != "OK")
                {
                    guard.End();
                    return Complete(new(false, state.Code, p.Id, key, Evidence: state));
                }
                GuestSafety.CheckSession(state);
                bool stopAfter = settings.StopAfter && state.StartedHere;
                claim = guard.Save(claim with { QuickProject = project, QuickSource = source, VerificationPending = r.Action == "test",
                    StopAfter = stopAfter, BootFrom = stopAfter ? bootFrom : 0,
                    BootUntil = stopAfter ? DateTimeOffset.UtcNow.UtcTicks : 0 });
            }
            catch { guard.End(); throw; }
        }

        Task<Reply> Act(string action) => ops.Invoke(new(action, p.Id, claim.Id, key, AppId: project.Name), caller, ct);
        Reply WithLease(Reply reply) => Complete(reply with { VmId = p.Id, RunId = key, LeaseId = claim.Id });
        async Task<Reply> Abort(Reply error)
        {
            var release = await ops.Invoke(new("release", p.Id, claim.Id, key), caller);
            return release.Ok ? Complete(error with { VmId = p.Id, RunId = key }) : WithLease(error);
        }

        Step("빌드 전송");
        var sent = await Act("deploy");
        if (!sent.Ok) return await Abort(sent);
        Step("게스트 실행 요청");
        var launch = await Act("launch");
        if (!launch.Ok) return await Abort(launch);
        if (r.Action == "run") return WithLease(launch);

        Step("실행 영수증 확인");
        var receipt = await Act("collect");
        if (!receipt.Ok) return WithLease(receipt);
        Step("실행 창 확인");
        var inspected = await Act("verify");
        if (inspected.Code is "SESSION_LOCKED" or "SESSION_UNKNOWN" or "AUTH_FAILED" or "NOT_ALLOWED")
            return WithLease(inspected);
        Step("검증 화면 캡처");
        var image = await Act("screenshot");
        if (inspected.Ok && image.Ok)
        {
            try
            {
                using var guard = new LeaseGuard(db, p);
                var active = guard.Verify(p.Id, claim.Id, caller);
                guard.Save(active with { VerificationPending = false });
            }
            catch (Exception ex) { return WithLease(Reply.Failure(Messages.Code(ex))); }
        }
        return WithLease(new(inspected.Ok && image.Ok, !inspected.Ok ? inspected.Code : image.Code,
            Evidence: new { receipt = receipt.Code, window = inspected.Evidence, capture = image.Code, mock = db.Mock })
            { File = image.File, Picture = image.Picture });
    }

    Reply Session(Profile p)
    {
        var history = new History(db);
        Lease? current = null;
        bool locked = false;
        try { current = history.Inspect(p); }
        catch (VmException ex) when (ex.Code == "BUSY") { locked = true; }
        var latest = history.Read(p.Id, 8).Select(x => new { x.Time, x.RunId, x.Action, x.Code });
        bool alive = current != null && LeaseGuard.Alive(current);
        return new(true, "OK", p.Id, current?.RunId ?? "", Evidence: new
        {
            busy = locked || current != null, stage = current?.Stage, ownerAlive = alive,
            reviewRequired = current != null && (current.Uncertain || !alive && current.Caller != Caller.Cli ||
                current.Expires <= DateTimeOffset.UtcNow),
            progress = Progress(p), latest,
            inbox = db.Mock ? "Inbox" : @"%LOCALAPPDATA%\DK-VM-Manager\Inbox"
        });
    }

    async Task<Reply> Finish(Profile p, DevRequest r, Caller caller, CancellationToken ct)
    {
        var history = new History(db);
        var clock = Stopwatch.StartNew();
        string cleanup = "SKIPPED", shutdown = "SKIPPED", deferred = "SKIPPED";
        bool success = false;
        bool warning = false;
        using (var guard = new LeaseGuard(db, p))
        {
            var claim = guard.Verify(p.Id, r.LeaseId, caller, true);
            if (claim.RunId != r.RunId || claim.QuickProject == null) throw new VmException("NOT_ALLOWED");
            var current = db.Get(p.Id);
            if (!current.SameTarget(p)) throw new VmException("STALE");
            if ((caller == Caller.Desktop || Enabled(current)) && claim.Stage == "requested" && !claim.Failed &&
                !claim.VerificationPending && claim.Expires > DateTimeOffset.UtcNow)
            {
                var folder = LocalPath.Below(db.Root, $@"runs\{p.Id}\{claim.RunId}");
                IBackend backend = db.Mock ? new DemoBackend() : new VMwareBackend();
                try
                {
                    var receipt = await backend.Run("collect", current, claim, claim.QuickProject, folder, ct);
                    if (receipt.Code == "OK" && receipt.LocalFile != null) history.Track(p, claim.RunId, receipt.LocalFile);
                    // Collect may take several seconds. Recheck immediately before changing guest files.
                    ct.ThrowIfCancellationRequested();
                    cleanup = receipt.Code != "OK" ? receipt.Code : claim.Expires <= DateTimeOffset.UtcNow ? "LEASE_EXPIRED" :
                        (await backend.Run("cleanup", current, claim, claim.QuickProject, folder, ct)).Code;
                    // Only revisit a known busy folder, never a modified or uncertain one.
                    if (cleanup is "OK" or "GUEST_BUSY" && !claim.StopAfter && claim.Expires > DateTimeOffset.UtcNow)
                    {
                        var pending = history.Read(p.Id).Where(x => x.Action == "cleanup" && Data.IsId(x.RunId))
                            .DistinctBy(x => x.RunId).LastOrDefault(x => x.Code == "GUEST_BUSY");
                        if (pending != null && claim.Expires > DateTimeOffset.UtcNow && !ct.IsCancellationRequested)
                        {
                            var previous = claim with { RunId = pending.RunId, Stage = "cleanup", QuickProject = null, QuickSource = null };
                            string old = LocalPath.Below(db.Root, $@"runs\{p.Id}\{pending.RunId}");
                            try { deferred = (await backend.Run("cleanup", current, previous, null, old, ct)).Code; }
                            catch (Exception ex) { deferred = Messages.Code(ex); warning = true; }
                            history.Record(p, new("cleanup", p.Id, RunId: pending.RunId),
                                new(deferred == "OK", deferred), clock.ElapsedMilliseconds, "");
                            if (deferred == "OK") history.Complete(p, pending.RunId);
                        }
                    }
                    if (cleanup == "OK" && claim.StopAfter)
                    {
                        if (claim.Expires <= DateTimeOffset.UtcNow) shutdown = "LEASE_EXPIRED";
                        else if (ct.IsCancellationRequested) shutdown = "CANCELLED";
                        else
                        {
                            try
                            {
                                var stopped = await VmPower.StopAfter(current, db.Mock, claim, ct);
                                shutdown = stopped.Code;
                                try { db.UpdateState(p.Id, stopped, "작업 후 정상 종료 · " + shutdown); }
                                catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
                            }
                            catch (Exception ex) { shutdown = Messages.Code(ex); }
                        }
                    }
                    success = cleanup == "OK" && shutdown is "SKIPPED" or "OK";
                    if (success) history.Complete(p, claim.RunId);
                }
                catch (Exception ex)
                {
                    // A later bookkeeping failure cannot undo an already verified guest cleanup.
                    if (cleanup == "SKIPPED") cleanup = Messages.Code(ex);
                    warning = true;
                }
            }
            guard.End();
            try
            {
                string status = shutdown switch
                {
                    "OK" => "정리 및 정상 종료 완료",
                    "SKIPPED" => success ? "빠른 실행 정리 완료" : "사용권 반환 · 시험 자료 유지",
                    _ => "시험 자료 정리 완료 · VM 종료 확인 필요"
                };
                db.UpdateState(p.Id, null, status);
                Disk.Write(ProgressPath(p), new DevProgress(r.RunId, status, DateTimeOffset.UtcNow));
                if (cleanup != "SKIPPED")
                    history.Record(p, new("cleanup", p.Id, RunId: r.RunId), new(cleanup == "OK", cleanup), clock.ElapsedMilliseconds, "");
                if (shutdown != "SKIPPED")
                    history.Record(p, new("stop", p.Id, RunId: r.RunId), new(shutdown == "OK", shutdown), clock.ElapsedMilliseconds, "");
                history.Record(p, new("finish", p.Id, RunId: r.RunId), new(true, "OK"), clock.ElapsedMilliseconds, "");
            }
            catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
        }
        long removed = 0;
        if (success || deferred == "OK")
        {
            try { removed = Prune(p); }
            catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { warning = true; }
        }
        return new(true, "OK", p.Id, r.RunId, Evidence: new { released = true, cleanup, deferred, shutdown, removed, mock = db.Mock })
            { HistoryWarning = warning };
    }
}
