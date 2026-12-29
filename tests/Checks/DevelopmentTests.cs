using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using DK.Vm;

internal static partial class Checks
{
    sealed class CancelAfterLaunch(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string step)
        {
            if (step == "실행 영수증 확인") stop.Cancel();
        }
    }

    static async Task CheckDevelopment(string temp)
    {
        var wait = typeof(VmPower).GetMethod("WaitForDesktop", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<bool, VmState, bool>>();
        var pending = Bridge.ToState("TOOLS_READY");
        Assert(wait(true, pending) && wait(true, pending with { Code = "OK" }) && !wait(false, pending),
            "꺼진 VM을 시작해 Tools가 준비되면 첫 인증 전에만 대기");
        foreach (var code in new[] { "OK", "AUTH_FAILED", "SESSION_LOCKED", "SESSION_UNKNOWN", "TOOLS_NOT_READY", "BUSY", "SUSPENDED" })
            Assert(!wait(true, Bridge.ToState(code)), "바탕화면 대기 제외 " + code);
        Assert(!wait(true, pending with { Auth = Link.Failed }) && !wait(true, pending with { Power = Power.Unknown }) &&
            !wait(true, pending with { Tools = Link.Unknown }) && !wait(true, pending with { Session = Link.Locked }),
            "부팅 대기 중 전원, Tools, 인증 및 잠금 교차 검사");
        var db = new Catalog(Path.Combine(temp, "development"), true);
        db.Seed(2);
        var dev = new Development(db);
        var history = new History(db);
        var ops = new Operations(db);
        var vm = db.All()[1] with { Projects = [] };
        db.Save(vm, false);
        db.UpdateState(vm.Id, vm.State, "모의 전원 꺼짐");
        vm = db.Get(vm.Id);
        Task<Reply> Call(string action, string source = "", string app = "") =>
            dev.Execute(new(action, Source: source, Application: app), Caller.Mcp);
        Task<Reply> Finish(Reply r) => dev.Execute(new("finish", vm.Id, LeaseId: r.LeaseId, RunId: r.RunId), Caller.Mcp);
        Assert(!dev.Available && (await Call("prepare")).Code == "NOT_ALLOWED", "간편 실행 기본 비활성");
        Reject(() => dev.Save(vm, new(KeepDays: 0)), "BAD_REQUEST");
        Reject(() => dev.Save(vm, new(MaxMiB: -1)), "BAD_REQUEST");
        var settings = new DevSettings(vm.Id, true, false, StopAfter: true, KeepDays: 2);
        dev.Save(vm, settings);
        Assert(dev.Available && new Development(db).Settings == settings && dev.Default!.Ai == Development.All, "기본 VM 단일 저장 및 재열기");
        Reject(() => dev.Save(vm, settings), "STALE");
        Assert((await Call("observe")).Ok && history.Read(vm.Id).First().Action == "observe", "전원 확인 결과 기록");
        Assert((await dev.Execute(new("start", vm.Id, Expected: vm), Caller.Desktop)).Code == "STALE",
            "전원 설정 변경 전 화면에서 보낸 오래된 요청 거부");
        Assert((await Call("prepare")).Code == "STOPPED" && (await Call("stop")).Code == "INVALID_STAGE", "자동 시작 비활성 및 중복 종료 방지");
        Assert((await Call("start")).Ok && (await Call("start")).Code == "INVALID_STAGE", "시작 및 중복 시작 방지");
        Assert((await Call("suspend")).Ok && (await Call("prepare")).Code == "SUSPENDED", "일시 중지와 수동 재개 대기");
        dev.Save(db.Get(vm.Id), settings with { AutoStart = true });
        Assert((await Call("prepare")).Ok && db.Get(vm.Id).State.Session == Link.Ready, "일시 중지에서 자동 재개와 준비");
        Assert((await Call("reset")).Code == "BAD_REQUEST", "강제 전원 명령 거부");
        var other = db.All()[0];
        Assert((await dev.Execute(new("stop", other.Id), Caller.Mcp)).Code == "NOT_ALLOWED", "기본 VM 외 전원 제어 거부");
        const string build = "배포 폴더 #1";
        var folder = Directory.CreateDirectory(Path.Combine(dev.Inbox, build)).FullName;
        var exe = Path.Combine(folder, "앱.exe");
        File.WriteAllText(exe, "mock");
        File.WriteAllText(Path.Combine(folder, "helper.dll"), "support");
        string archive = Path.Combine(dev.Inbox, "sample.zip");
        ZipFile.CreateFromDirectory(folder, archive);
        Assert(Development.Applications(exe).Single() == "앱.exe" && Development.Applications(archive).Single() == "앱.exe",
            "한글 EXE 및 ZIP 자동 선택");
        foreach (var path in new[] { exe, folder, archive })
        {
            var packed = await Packages.Build(new("선택", path, "앱.exe"), Path.Combine(temp, Guid.NewGuid().ToString("N")), default);
            using var zip = ZipFile.OpenRead(packed.File);
            Assert(zip.GetEntry("앱.exe") != null && packed.Count == (path == exe ? 1 : 2), "단일 파일 및 폴더·압축 파일 전송 범위");
        }
        var broken = Path.Combine(dev.Inbox, "unsafe.zip");
        using (var zip = ZipFile.Open(broken, ZipArchiveMode.Create)) zip.CreateEntry("../escape.exe");
        Reject(() => Development.Applications(broken), "INVALID_PATH");
        var secret = Path.Combine(dev.Inbox, "blocked.zip");
        using (var zip = ZipFile.Open(secret, ZipArchiveMode.Create)) zip.CreateEntry("nested/.env");
        Reject(() => Development.Applications(secret), "PRIVATE_FILE");
        Assert((await Call("run", exe)).Code == "INVALID_PATH" && (await Call("run", @"..\outside")).Code == "INVALID_PATH",
            "MCP 외부 절대·상위 경로 거부");
        Assert((await Call("run", @".codex\nested\sample.exe")).Code == "PRIVATE_FILE",
            "전송함 내 보호 경로의 하위 파일 직접 선택 거부");
        Assert((await dev.Execute(new("start", vm.Id, Expected: other), Caller.Desktop)).Code == "STALE",
            "선택한 대상 변경 시 전원 요청 거부");
        File.WriteAllText(Path.Combine(folder, "도우미.exe"), "mock");
        Assert((await Call("run", build)).Code == "SELECT_APP" && history.Inspect(vm) == null, "여러 EXE 선택 전 무동작");
        Assert((await Call("run", build, "missing.exe")).Code == "ARTIFACT_MISSING", "후보 밖 실행 파일 거부");
        var preview = await ops.Invoke(new("preview", vm.Id), Caller.Desktop);
        Assert(preview.Picture?.Length > 24 && !Directory.EnumerateFiles(Path.Combine(db.Root, "preview")).Any() &&
            history.Read(vm.Id).All(x => x.Action != "preview"), "미리보기 후 임시 이미지와 기록 없음");
        Assert((await ops.Invoke(new("preview", vm.Id), Caller.Mcp)).Code == "NOT_ALLOWED", "MCP 미리보기 직접 호출 차단");
        var claim = await Call("test", build, "앱.exe");
        Assert(claim.Ok && claim.Picture?.Length > 24 && db.Get(vm.Id).Projects.Length == 0, "프로젝트 없이 전송·실행·조회·캡처");
        Assert(history.Read(vm.Id).Any(x => x.RunId == claim.RunId && x.Action == "verify" && x.Code == "OK"), "실행 창 확인 결과 기록");
        Assert((await Call("stop")).Code == "BUSY" && (await ops.Invoke(new("preview", vm.Id), Caller.Desktop)).Code == "BUSY",
            "사용 중 전원과 다른 화면 조회 차단");
        var session = JsonSerializer.Serialize((await Call("session")).Evidence, Data.Json);
        Assert(session.Contains(claim.RunId) && !session.Contains(claim.LeaseId) && !session.Contains("앱.exe"),
            "복구 정보는 사용권과 원본 경로 비노출");
        Assert((await Finish(claim with { RunId = Guid.NewGuid().ToString("N") })).Code == "NOT_ALLOWED", "다른 작업 ID로 정리 금지");
        var deferredId = Guid.NewGuid().ToString("N");
        history.Record(vm, new("cleanup", vm.Id, RunId: deferredId), Reply.Failure("GUEST_BUSY"), 0, "");
        Assert((await Finish(claim)).Ok && db.Get(vm.Id).State.Power == Power.Running, "이미 켜져 있거나 재개한 VM 유지");
        Assert(history.Read(vm.Id).First(x => x.RunId == deferredId).Code == "OK", "직전 실행 중이던 게스트 자료 정리 재확인");
        Assert((await Finish(claim)).Code == "NOT_ALLOWED", "중복 반환 거부");
        var manifest = Path.Combine(Path.GetDirectoryName(claim.File!)!, ".dk-results.json");
        void MarkOld(bool successful)
        {
            var json = JsonNode.Parse(File.ReadAllText(manifest))!;
            json["updated"] = DateTimeOffset.UtcNow.AddDays(-3);
            json["successful"] = successful;
            File.WriteAllText(manifest, json.ToJsonString());
        }
        MarkOld(false);
        Assert(dev.Prune(vm) == 0 && File.Exists(claim.File), "실패 자료 자동 정리 제외");
        MarkOld(true);
        Assert(dev.Prune(vm) > 0 && !File.Exists(claim.File) && File.Exists(exe), "기간 만료 성공 자료만 정리하고 원본 보존");
        Assert((await Call("stop")).Ok, "정상 종료");
        claim = await Call("run", "sample.zip");
        Assert(claim.Ok && (await Finish(claim)).Ok && db.Get(vm.Id).State.Power == Power.Stopped,
            "자동 부팅한 경우에만 완료 후 정상 종료");
        Assert(history.Read(vm.Id).Any(x => x.RunId == claim.RunId && x.Action == "stop" && x.Code == "OK"),
            "자동 종료 확인 이력");
        claim = await Call("run", "sample.zip");
        using (var held = new LeaseGuard(db, vm))
            held.Save(held.Current! with { BootUntil = 0 });
        var unconfirmed = await Finish(claim);
        Assert(unconfirmed.Ok && db.Get(vm.Id).State.Power == Power.Running && history.Inspect(vm) == null &&
            history.Read(vm.Id).Any(x => x.RunId == claim.RunId && x.Action == "stop" && x.Code == "SESSION_UNKNOWN") &&
            JsonSerializer.SerializeToElement(unconfirmed.Evidence, Data.Json).GetProperty("cleanup").GetString() == "OK",
            "부팅 근거가 없으면 정리와 종료 결과를 분리하고 VM 유지");
        Assert((await Call("stop")).Ok, "부팅 근거 누락 모의 시험 후 명시적 종료");
        using var stop = new CancellationTokenSource();
        claim = await dev.Execute(new("test", Source: "sample.zip"), Caller.Mcp, stop.Token, new CancelAfterLaunch(stop));
        Assert(!claim.Ok && claim.LeaseId.Length > 0 && (await Finish(claim)).Ok &&
            db.Get(vm.Id).State.Power == Power.Running, "실행 직후 검사 취소 시 자동 정리 및 종료 금지");
        Assert((await Call("stop")).Ok, "모의 중단 검토 후 수동 종료");
        claim = await Call("run", "sample.zip");
        using (var held = new LeaseGuard(db, vm))
            held.Save(held.Current! with { Expires = DateTimeOffset.UtcNow.AddSeconds(-1) });
        Assert((await Finish(claim)).Ok && db.Get(vm.Id).State.Power == Power.Running,
            "만료 작업은 반환만 허용하고 게스트 파일과 전원 유지");
        claim = await Call("run", build, "앱.exe");
        var now = db.Get(vm.Id);
        db.SetAccess(now, Access.Read | Access.Capture);
        Assert((await ops.Invoke(new("renew", vm.Id, claim.LeaseId), Caller.Mcp)).Code == "NOT_ALLOWED" &&
            (await ops.Invoke(new("screenshot", vm.Id, claim.LeaseId, claim.RunId), Caller.Mcp)).Code == "NOT_ALLOWED",
            "간편 모드 해제 후 기존 간편 사용권의 갱신 및 잔여 개별 권한 호출 거부");
        db.SetAccess(db.Get(vm.Id), Access.Read);
        Assert(!dev.Available && (await Finish(claim)).Ok && history.Inspect(vm) == null &&
            db.Get(vm.Id).State.Power == Power.Running, "권한 축소 후 반환 허용 및 게스트 변경 금지");
        dev.Save(db.Get(vm.Id), new(vm.Id), true);
        Assert(db.Get(vm.Id).Ai == Access.Read, "개별 권한 보존");
        dev.Save(db.Get(other.Id), new(other.Id, true));
        Assert(dev.Default?.Id == other.Id && db.Get(vm.Id).Development == null, "기본 VM 교체 및 이전 간편 모드 해제");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert((await dev.Execute(new("stop"), Caller.Mcp, cancelled.Token)).Code == "CANCELLED" &&
            db.Get(other.Id).State.Power == Power.Running, "취소 후 전원 유지");
        db.UpdateState(other.Id, db.Get(other.Id).State with { Session = Link.Locked }, "보호 화면 모의");
        Assert((await Call("stop")).Code == "SESSION_LOCKED" && (await Call("suspend")).Code == "SESSION_LOCKED" &&
            db.Get(other.Id).State.Power == Power.Running, "로그인 세션 잠금 중 전원 전환 보류");
    }
}
