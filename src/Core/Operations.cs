using System.Diagnostics;
using System.Text.Json.Serialization;

namespace DK.Vm;

public sealed record Request(string Action, string VmId = "", string LeaseId = "", string RunId = "",
    string Project = "", string AppId = "", Profile? Expected = null, UiCommand? Ui = null);
public sealed record Reply(bool Ok, string Code, string VmId = "", string RunId = "",
    string LeaseId = "", object? Evidence = null)
{
    public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;
    public bool HistoryWarning { get; init; }
    [JsonIgnore] public byte[]? Picture { get; init; }
    [JsonIgnore] public string? RegisteredProject { get; init; }
    [JsonIgnore] public string? File { get; init; }
    public static Reply Failure(string code) => new(false, code);
}

public interface IBackend
{
    Task<VmState> Inspect(Profile p, bool toolsOnly, CancellationToken ct);
    Task<BridgeResult> Run(string action, Profile p, Lease lease, Project? project, string folder, CancellationToken ct);
}

public sealed class DemoBackend : IBackend
{
    public Task<VmState> Inspect(Profile p, bool toolsOnly, CancellationToken ct) => Bridge.Check(p, true, ct);
    public async Task<BridgeResult> Run(string action, Profile p, Lease lease, Project? project, string folder, CancellationToken ct)
    {
        await Task.Delay(180, ct);
        if (p.State.Power == Power.Stopped) return new("STOPPED");
        if (p.State.Power == Power.Suspended) return new("SUSPENDED");
        if (p.State.Code is "AUTH_FAILED" or "SESSION_LOCKED" or "STOPPED" or "TOOLS_NOT_READY")
            return new(p.State.Code);
        if (action == "screenshot")
        {
            byte[] png = DemoImage.Build(lease.RunId);
            string path = LocalPath.Below(folder, Guid.NewGuid().ToString("N") + ".png");
            await File.WriteAllBytesAsync(path, png, ct);
            return new("OK", Path.GetFileName(path));
        }
        return action switch
        {
            "deploy" => new("OK", "1"),
            "launch" => new("OK", "REQUESTED"),
            "collect" => new("OK", "MOCK_RESULT"),
            "cleanup" => new("OK"),
            "snapshots" => new("OK", "기본 설치 (모의)"),
            _ => new("UNSUPPORTED")
        };
    }
}

public sealed class Operations
{
    readonly Catalog db;
    readonly IBackend backend;
    readonly TimeSpan timeout;
    public Operations(Catalog db, IBackend? backend = null, TimeSpan? timeout = null)
    {
        this.db = db;
        this.backend = backend ?? (db.Mock ? new DemoBackend() : new VMwareBackend());
        this.timeout = timeout ?? TimeSpan.FromMinutes(3);
    }

    public static Access Permission(string action) => action switch
    {
        "list" or "status" or "acquire" or "release" or "renew" => Access.Read,
        "deploy" => Access.Read | Access.Deploy,
        "launch" => Access.Read | Access.Deploy | Access.Launch,
        "screenshot" => Access.Read | Access.Capture,
        "verify" or "inspect" => Access.Read | Access.Deploy | Access.Launch | Access.Inspect,
        "click" or "type" or "key" => Access.Read | Access.Deploy | Access.Launch | Access.Inspect | Access.Input,
        "collect" => Access.Read | Access.Logs,
        _ => throw new VmException("NOT_ALLOWED")
    };

    public static bool Permitted(Profile p, Caller caller, string action)
    {
        if (caller == Caller.Desktop) return true;
        if (!p.Ai.HasFlag(Permission(action))) return false;
        if (action is "acquire" or "renew")
            return (p.Ai & (Access.Capture | Access.Deploy | Access.Logs)) != 0;
        return true;
    }

    public async Task<Reply> Invoke(Request request, Caller caller, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var clock = Stopwatch.StartNew();
        Reply response;
        try
        {
            response = await Task.Run(() => Dispatch(request, caller, limit.Token), limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { response = Reply.Failure(ct.IsCancellationRequested ? "CANCELLED" : "TIMEOUT"); }
        catch (VmException ex) when (ex.Code == "PACK_CANCELLED")
        { response = Reply.Failure(ct.IsCancellationRequested ? "CANCELLED" : "TIMEOUT"); }
        catch (Exception ex) { response = Reply.Failure(Messages.Code(ex)); }
        if (response.Code != "NOT_ALLOWED" && request.Action is not ("list" or "status") && Data.IsId(request.VmId))
        {
            try
            {
                var p = db.Get(request.VmId);
                var project = response.RegisteredProject ?? (request.Project != "" ? request.Project : p.CurrentProject);
                new History(db).Record(p, request, response, clock.ElapsedMilliseconds, project);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VmException)
            {
                // Logging must never make a successfully issued launch appear retryable.
                response = response with { HistoryWarning = true };
            }
        }
        return response;
    }

    async Task<Reply> Dispatch(Request r, Caller caller, CancellationToken ct)
    {
        if (r.Action == "list")
        {
            var list = db.All().Where(p => Permitted(p, caller, r.Action))
                .Select(p => new { vmId = p.Id, p.Name, p.State.Power, p.State.Checked }).ToArray();
            return new(true, "OK", Evidence: list);
        }
        Profile p = db.Get(r.VmId);
        if (r.Action != "release" && !Permitted(p, caller, r.Action)) throw new VmException("NOT_ALLOWED");
        using var guard = new LeaseGuard(db, p);
        var current = db.Get(p.Id);
        if (r.Action != "release" && !Permitted(current, caller, r.Action) || !LocalPath.Equal(current.Vmx, p.Vmx))
            throw new VmException("NOT_ALLOWED");
        p = current;
        if (r.Expected != null && !current.SameTarget(r.Expected)) throw new VmException("STALE");
        if (r.Action == "preview" && caller == Caller.Desktop)
        {
            if (guard.Current != null && r.LeaseId == "") throw new VmException("BUSY");
            if (r.LeaseId.Length > 0 && guard.Verify(p.Id, r.LeaseId, caller).RunId != r.RunId)
                throw new VmException("NOT_ALLOWED");
            if (p.State.Session == Link.Locked) throw new VmException("SESSION_LOCKED");
            string scratch = LocalPath.Below(db.Root, "preview");
            Directory.CreateDirectory(scratch);
            var sample = new Lease("", p.Id, "", caller, DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"), 0, 0);
            var result = await backend.Run("screenshot", p, sample, null, scratch, ct);
            if (result.Code != "OK") return Reply.Failure(result.Code);
            if (!Data.IsId(Path.GetFileNameWithoutExtension(result.Info)) || Path.GetFileName(result.Info) != result.Info ||
                !result.Info.EndsWith(".png", StringComparison.Ordinal)) throw new VmException("INVALID_IMAGE");
            string file = LocalPath.Below(scratch, result.Info);
            try
            {
                var bytes = await File.ReadAllBytesAsync(file, ct);
                if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }))
                    throw new VmException("INVALID_IMAGE");
                return new(true, "OK", p.Id) { Picture = bytes };
            }
            finally { File.Delete(LocalPath.Plain(file)); }
        }
        if (r.Action == "status")
        {
            // Status never triggers guest authentication or enumerates other VMs.
            var state = p.State;
            if (guard.Current == null && (db.Mock || !p.Encrypted))
            {
                var observed = await backend.Inspect(p, true, ct);
                state = observed;
            }
            return new(true, "OK", p.Id, Evidence: new { state, busy = guard.Current != null,
                source = guard.Current != null || !db.Mock && p.Encrypted ? "saved" : "tools" });
        }
        if (r.Action is "start" or "stop")
        {
            if (!db.Mock || caller != Caller.Desktop) throw new VmException("UNSUPPORTED");
            if (guard.Current != null) throw new VmException("BUSY");
            bool start = r.Action == "start";
            if (p.State.Power != (start ? Power.Stopped : Power.Running)) throw new VmException("INVALID_STAGE");
            var state = start
                ? new VmState(Power.Running, Link.Ready, Checked: DateTimeOffset.Now, Code: "TOOLS_READY", Os: p.State.Os)
                : new VmState(Power.Stopped, Checked: DateTimeOffset.Now, Code: "STOPPED", Os: p.State.Os);
            db.UpdateState(p.Id, state, start ? "시작 (모의)" : "정상 종료 (모의)");
            return new(true, "OK", p.Id, Evidence: new { mock = true, state.Power });
        }
        if (r.Action == "check" && caller == Caller.Desktop)
        {
            if (guard.Current != null) throw new VmException("BUSY");
            var result = await backend.Inspect(p, false, ct);
            db.UpdateState(p.Id, result, "연결 검사 · " + result.Code);
            return new(result.Code == "OK", result.Code, p.Id, Evidence: result);
        }
        if (r.Action == "acquire")
        {
            if (r.Project != "" && !p.Projects.Any(x => x.Name == r.Project)) throw new VmException("NOT_ALLOWED");
            if (!db.Mock && Bridge.OtherVmrun()) throw new VmException("BUSY");
            if (r.RunId != "")
            {
                if (!Permitted(p, caller, "collect") || !Data.IsId(r.RunId) || r.Project == "" ||
                    !new History(db).Read(p.Id).Any(x => x.RunId == r.RunId && x.Project == r.Project &&
                        x.Action == "deploy" && x.Code == "OK"))
                    throw new VmException("NOT_ALLOWED");
            }
            var claim = guard.Acquire(p, r.Project, caller);
            if (r.RunId != "") claim = guard.Save(claim with { RunId = r.RunId, Stage = "receipt" });
            try { db.UpdateState(p.Id, null, "작업 시작", claim.Project); }
            catch { guard.End(); throw; }
            return new(true, "OK", p.Id, claim.RunId, claim.Id, new { claim.Expires });
        }
        var lease = guard.Verify(p.Id, r.LeaseId, caller, r.Action == "release");
        if (lease.QuickProject != null && caller != Caller.Desktop && r.Action != "release" &&
            !new Development(db).Enabled(p)) throw new VmException("NOT_ALLOWED");
        if (r.Action == "release")
        {
            db.UpdateState(p.Id, null, "작업 종료");
            guard.End();
            return new(true, "OK", p.Id, lease.RunId) { RegisteredProject = lease.Project };
        }
        if (r.Action == "renew")
        {
            if (lease.Stage == "receipt" && !Permitted(p, caller, "collect")) throw new VmException("NOT_ALLOWED");
            var next = guard.Save(lease with { Expires = DateTimeOffset.UtcNow.AddMinutes(15) });
            return new(true, "OK", p.Id, next.RunId, next.Id, new { next.Expires });
        }
        if (!GuestWindow.IsUiAction(r.Action) && r.Action is not ("deploy" or "launch" or "collect" or "screenshot" or "snapshots"))
            throw new VmException("UNSUPPORTED");
        if (lease.RunId != r.RunId || r.Project != "" && r.Project != lease.Project) throw new VmException("NOT_ALLOWED");
        var project = lease.QuickProject ?? p.Projects.SingleOrDefault(x => x.Name == lease.Project);
        if (lease.QuickProject != null && r.Action == "deploy" && lease.QuickSource != null)
            project = lease.QuickProject with { Folder = lease.QuickSource };
        if (r.Action is "deploy" or "launch" && project == null) throw new VmException("INVALID_PROJECT");
        if (r.Action == "launch" && (r.AppId != project!.Name || project.Application == "")) throw new VmException("NOT_ALLOWED");
        if (lease.Stage == "receipt" && r.Action != "collect" ||
            r.Action == "deploy" && lease.Stage != "diagnostic" ||
            r.Action == "launch" && lease.Stage != "deployed" ||
            r.Action == "collect" && lease.Stage is not ("deployed" or "requested" or "receipt"))
            throw new VmException("INVALID_STAGE");
        if (!db.Mock && !VMwareBackend.Enabled(r.Action)) throw new VmException("UNSUPPORTED");
        if (r.Action != "snapshots" && p.State.Session == Link.Locked) GuestSafety.CheckSession(p.State);
        string folder = LocalPath.Below(db.Root, $@"runs\{p.Id}\{lease.RunId}");
        Directory.CreateDirectory(folder);
        lease = guard.Save(lease with { Active = true, Expires = DateTimeOffset.UtcNow.AddMinutes(15) });
        bool changing = r.Action is "deploy" or "launch" or "type" or "click" or "key";
        try
        {
            if (GuestWindow.IsUiAction(r.Action))
            {
                if (project == null || lease.Stage != "requested") throw new VmException("INVALID_STAGE");
                var ui = await GuestWindow.Run(db, p, project, lease, folder, r, ct);
                guard.Save(lease with { Active = false });
                return ui;
            }
            var result = await backend.Run(r.Action, p, lease, project, folder, ct);
            if (result.Code != "OK")
            {
                guard.Save(lease with { Active = false, Failed = true, Stage = changing ? "failed" : lease.Stage, Uncertain = changing && (result.Code is "TIMEOUT" or "CANCELLED" or "GUEST_STEP_FAILED" or "INVALID_RECEIPT" or "TRANSFER_FAILED" || result.Code.StartsWith("BRIDGE_FAILED")) });
                return Reply.Failure(result.Code);
            }
            string stage = r.Action switch { "deploy" => "deployed", "launch" => "requested", _ => lease.Stage };
            guard.Save(lease with { Active = false, Stage = stage });
            if (r.Action == "screenshot")
            {
                var path = LocalPath.Below(folder, result.Info);
                var bytes = await File.ReadAllBytesAsync(path, ct);
                if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137,80,78,71,13,10,26,10 }))
                    throw new VmException("INVALID_IMAGE");
                bool tracked = Track(path);
                return new(true, "OK", p.Id, lease.RunId, Evidence: new { bytes = bytes.Length, mock = db.Mock, image = result.Info })
                    { Picture = bytes, File = path, HistoryWarning = !tracked };
            }
            bool Track(string path)
            {
                try { new History(db).Track(p, lease.RunId, path); return true; }
                catch (Exception ex) when (ex is IOException or VmException or UnauthorizedAccessException) { return false; }
            }
            return new(true, "OK", p.Id, lease.RunId, Evidence: new { stage, detail = result.Info, mock = db.Mock })
                { HistoryWarning = result.LocalFile != null && !Track(result.LocalFile) };
        }
        catch (Exception ex)
        {
            bool localFailure = ex is VmException { Code: "PRIVATE_FILE" or "INVALID_PATH" or "LINK_BLOCKED" or
                "INVALID_PROJECT" or "INVALID_ARCHIVE" or "LIMIT" or "ARTIFACT_MISSING" or "CONFIG_MISMATCH" or "PACK_CANCELLED" or "TARGET_CHANGED" or "INVALID_STAGE" or "BAD_REQUEST" or "UNSUPPORTED" };
            bool beforeInput = ex is BeforeDispatchCanceled ||
                GuestWindow.IsUiAction(r.Action) && GuestWindow.BlockedBeforeInput(ex);
            guard.Save(lease with { Active = false, Failed = true, Uncertain = changing && !localFailure && !beforeInput });
            throw;
        }
    }
}
