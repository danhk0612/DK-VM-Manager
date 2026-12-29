using DK.Vm;
using System.Text.Json.Nodes;

internal static partial class Checks
{
    static async Task Phase5(string root)
    {
        var queue = new JobQueue(2);
        var unblock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> Hold(CancellationToken ct) => unblock.Task.WaitAsync(ct);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = queue.Run("A", Hold, stop.Token);
        var second = queue.Run("B", Hold, stop.Token);
        using var cancel = new CancellationTokenSource();
        var waiting = queue.Run("C", Hold, cancel.Token);
        bool ran = false;
        var same = queue.Run("A", _ => { ran = true; return Task.FromResult(true); }, stop.Token);
        Assert(queue.Active == 2 && queue.Waiting == 2 && !ran, "서로 다른 VM 병렬 및 같은 VM 직렬 대기");
        cancel.Cancel();
        try { await waiting; } catch (OperationCanceledException) { }
        Assert(waiting.IsCanceled && queue.Waiting == 1, "대기 취소 및 슬롯 반환");
        unblock.SetResult(true);
        await Task.WhenAll(first, second, same);
        Assert(ran && queue.Active == 0 && queue.Waiting == 0, "대기열 비우기");
        var db = new Catalog(Path.Combine(root, "queue"), true);
        db.Seed(6);
        var p = db.All()[0];
        var p2 = db.All()[5];
        var defaults = new ProjectDefaults(db);
        var build = p.Projects[0];
        Assert(defaults.Resolve(build) == null, "기본 VM은 최초 미지정");
        defaults.Set(build, p);
        Assert(new ProjectDefaults(db).Resolve(build)?.Id == p.Id, "프로젝트별 기본 VM 저장 및 재시작");
        defaults.Set(build, p2);
        Assert(defaults.Resolve(build)?.Id == p2.Id && defaults.Resolve(build with { Folder = @"D:\Demo\다른 폴더" }) == null,
            "같은 프로젝트의 기본 VM 전환 및 다른 빌드 폴더 분리");
        Reject(() => defaults.Set(build with { Name = "미등록" }, p), "STALE");
        defaults.Set(build, null);
        Assert(defaults.Resolve(build) == null && db.Get(p2.Id).Ai == Access.None, "기본 VM 해제 및 접근 권한 유지");
        var service = new Operations(db);
        var history = new History(db);
        var changed = p with { Vmx = @"D:\Demo\replaced.vmx" };
        var staleTarget = await service.Invoke(new("acquire", p.Id, Expected: changed), Caller.Desktop);
        Assert(staleTarget.Code == "STALE" && history.Inspect(p) == null, "작업 대기 중 대상 변경 거부");
        var leases = await Task.WhenAll(new[] { p, p2 }.Select(async vm =>
        {
            var result = await service.Invoke(new("acquire", vm.Id, Project: vm.Projects[0].Name), Caller.Desktop);
            return result;
        }));
        Assert(leases.All(x => x.Ok) && leases[0].RunId != leases[1].RunId, "모의 VM별 독립 사용권과 작업 ID");
        var captures = await Task.WhenAll(leases.Select(lease =>
            service.Invoke(new("screenshot", lease.VmId, lease.LeaseId, lease.RunId), Caller.Desktop)));
        Assert(captures.All(x => x.Ok && x.Picture?.Length > 0) && captures[0].File != captures[1].File, "병렬 캡처 경로 분리");
        foreach (var lease in leases)
        {
            var result = await service.Invoke(new("release", lease.VmId, lease.LeaseId, lease.RunId), Caller.Desktop);
            Assert(result.Ok, "VM별 사용권 반환");
        }
        var records = history.Read(p.Id);
        var end = records.Single(x => x.Action == "release");
        Assert(end.Project == p.Projects[0].Name && end.RunId == leases[0].RunId, "반환 이력의 프로젝트와 작업 번호 보존");
        var image = records.Single(x => x.Action == "screenshot");
        Assert(records.Count >= 3 && records.All(x => x.VmId == p.Id) && history.Image(image) == captures[0].File,
            "이력 대상과 캡처 연계");
        Assert(history.Image(image with { ImageName = @"..\other.png" }) == null, "이력 이미지 상대 경로 제한");
        Assert(history.Prune(p, 0) == 0, "최근 결과 보존");
        string file = captures[0].File!;
        string dir = Path.GetDirectoryName(file)!;
        string personal = Path.Combine(dir, "sample.txt");
        File.WriteAllText(personal, "do not remove");
        string manifest = Path.Combine(dir, ".dk-results.json");
        var json = JsonNode.Parse(File.ReadAllText(manifest))!;
        json["updated"] = DateTimeOffset.UtcNow.AddDays(-9);
        File.WriteAllText(manifest, json.ToJsonString());
        Assert(history.Prune(p, 0) > 0 && File.Exists(personal) && !File.Exists(file) && File.Exists(captures[1].File),
            "오래된 앱 소유 결과만 만료 및 다른 VM과 사용자 파일 보존");
        using (var guarded = new LeaseGuard(db, p))
        {
            var current = guarded.Acquire(p, "", Caller.Desktop);
            guarded.Save(current with { Expires = DateTimeOffset.UtcNow.AddMinutes(-2) });
            Reject(() => guarded.Recover(true), "BUSY");
            guarded.Save(current with { Active = false, Uncertain = true });
            guarded.Recover(true);
            Assert(guarded.Current == null, "중단된 현재 창 작업 확인 후 회수");
            guarded.Save(current with { ProcessId = int.MaxValue, Active = true });
        }
        var stale = history.Inspect(p)!;
        Reject(() => history.Recover(p, stale.RunId, false), "NOT_ALLOWED");
        Reject(() => history.Recover(p, Guid.NewGuid().ToString("N"), true), "NOT_ALLOWED");
        history.Recover(p, stale.RunId, true);
        Assert(history.Inspect(p) == null, "비정상 종료 모의 및 확인 후 회수");
        using (var guard = new LeaseGuard(db, p))
        {
            var l = guard.Acquire(p, "", Caller.Cli);
            guard.Save(l with { ProcessId = int.MaxValue });
            Reject(() => guard.Recover(true), "BUSY");
            var running = guard.Save(l with { Stage = "requested", ProcessId = int.MaxValue,
                Expires = DateTimeOffset.UtcNow.AddSeconds(-1) });
            Reject(() => guard.Acquire(p, "", Caller.Mcp), "REVIEW_REQUIRED");
            Reject(() => guard.Verify(p.Id, l.Id, Caller.Cli), "LEASE_EXPIRED");
            Assert(guard.Verify(p.Id, l.Id, Caller.Cli, ending: true) == running,
                "실행 요청 후 만료된 사용권은 자동 교체 없이 소유자가 반환 가능");
            guard.Recover(true);
            Assert(guard.Current == null, "소유 프로세스 종료와 게스트 확인 후 만료된 실행 회수");
            guard.Save(l with { ProcessId = int.MaxValue, Expires = DateTimeOffset.UtcNow.AddSeconds(-1) });
            Assert(guard.Acquire(p, "", Caller.Cli).Id != l.Id, "만료된 유휴 작업의 소유 프로세스 종료 후 재획득");
            guard.End();
        }
    }
}
