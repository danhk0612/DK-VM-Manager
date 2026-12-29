using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using DK.Vm;

internal static partial class Checks
{
    sealed class InterruptedTransfer : IBackend
    {
        public int Calls { get; private set; }
        public Task<VmState> Inspect(Profile p, bool toolsOnly, CancellationToken ct) => throw new NotSupportedException();
        public Task<BridgeResult> Run(string action, Profile p, Lease lease, Project? project, string folder, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new BridgeResult("BUSY"));
        }
    }

    sealed class Delayed : IBackend
    {
        public Task<VmState> Inspect(Profile p, bool toolsOnly, CancellationToken ct) => throw new NotSupportedException();
        public async Task<BridgeResult> Run(string action, Profile p, Lease lease, Project? project, string folder, CancellationToken ct)
        {
            await Task.Delay(30000, ct);
            return new("OK");
        }
    }

    const Access AllAccess = Access.Read | Access.Capture | Access.Logs | Access.Deploy | Access.Launch;
    static async Task Phase2(string root, string[] args)
    {
        foreach (string invalid in new[] { @"..\a", @"C:\etc", @"\\server\share", "x:stream", "NUL.txt", "one/../two", "a. /test", ".\\a" })
            Reject(() => LocalPath.Below(root, invalid), "INVALID_PATH");
        string build = Path.Combine(root, "한글 공백 #1");
        Directory.CreateDirectory(Path.Combine(build, "하위"));
        File.WriteAllText(Path.Combine(build, "하위", "demo.exe"), "test only");
        var zip = await Packages.Build(new("모의", build, @"하위\demo.exe"), Path.Combine(root, "pack"), default);
        Assert(zip.Count == 1 && ZipFile.OpenRead(zip.File) is { } z && CheckZip(z), "한글 ZIP 하위 파일 및 내용");
        var invalidZip = Path.Combine(root, "invalid.zip");
        using (var archive = ZipFile.Open(invalidZip, ZipArchiveMode.Create)) archive.CreateEntry("../outside");
        Reject(() => Packages.ValidateArchive(invalidZip, root), "INVALID_PATH");
        File.WriteAllText(Path.Combine(build, "guest-credential.xml"), "NOT_A_CREDENTIAL");
        Reject(() => Packages.Build(new("모의", build), Path.Combine(root, "unsafe"), default).GetAwaiter().GetResult(), "PRIVATE_FILE");
        Assert(!Directory.EnumerateFiles(Path.Combine(root, "unsafe")).Any(), "부분 ZIP 정리");
        var stem = $"config.toml.{Guid.NewGuid():N}.tmp";
        foreach (string name in new[] { stem, stem + ".recovered", stem + ".recovered.new", "backup.dpapi", ".codex", "CodexBackups" })
        {
            string isolated = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"))).FullName;
            string item = Path.Combine(isolated, name);
            if (name is ".codex" or "CodexBackups") Directory.CreateDirectory(item);
            else File.WriteAllText(item, "test fixture");
            Reject(() => Packages.Build(new("모의", isolated), Path.Combine(root, "unsafe"), default).GetAwaiter().GetResult(), "PRIVATE_FILE");
        }
        Assert(!Directory.EnumerateFiles(Path.Combine(root, "unsafe")).Any(), "설정 임시본·동시 저장 복구본 및 보호 백업 전송 차단");

        var db = new Catalog(Path.Combine(root, "work"), true);
        db.Seed(2);
        var p = db.All()[0];
        var ops = new Operations(db);
        var demoVm = db.All()[1];
        Assert((await ops.Invoke(new("start", demoVm.Id), Caller.Desktop)).Ok &&
            db.Get(demoVm.Id).State is { Power: Power.Running, Auth: Link.Unknown }, "모의 시작 및 미인증 구분");
        Assert((await ops.Invoke(new("start", demoVm.Id), Caller.Desktop)).Code == "INVALID_STAGE", "모의 중복 시작 차단");
        Assert((await ops.Invoke(new("check", demoVm.Id), Caller.Desktop)).Ok, "모의 시작 후 연결 검사");
        Assert((await ops.Invoke(new("stop", demoVm.Id), Caller.Desktop)).Ok &&
            db.Get(demoVm.Id).State.Power == Power.Stopped, "모의 정상 종료");
        Task<Reply> Run(Request request) => ops.Invoke(request, Caller.Cli);
        Assert(!(await Run(new("status", p.Id))).Ok, "권한 기본 차단");
        var local = await ops.Invoke(new("acquire", p.Id), Caller.Desktop);
        Assert(local.Ok && (await ops.Invoke(new("renew", p.Id, local.LeaseId), Caller.Desktop)).Ok &&
            (await ops.Invoke(new("release", p.Id, local.LeaseId), Caller.Desktop)).Ok, "AI 차단 중에도 관리 앱 갱신 및 반환 허용");
        db.SetAccess(p, AllAccess);
        p = db.Get(p.Id);
        string project = p.Projects.Single().Name;
        var a = await Run(new("acquire", p.Id, Project: project));
        Assert(a.Ok && Data.IsId(a.LeaseId) && Data.IsId(a.RunId), "진단용 작업 ID");
        Reject(() => db.Remove(p.Id), "BUSY");
        Assert((await ops.Invoke(new("stop", p.Id), Caller.Desktop)).Code == "BUSY", "사용 중인 모의 VM 종료 금지");
        Assert((await Run(new("stop", p.Id))).Code == "NOT_ALLOWED", "외부 클라이언트 전원 동작 거부");
        Reject(() => db.Save(p with { Vmx = @"D:\demo\other.vmx" }, false), "BUSY");
        Request Req(string action) => new(action, p.Id, a.LeaseId, a.RunId, project, project);
        Assert((await ops.Invoke(Req("release"), Caller.Mcp)).Code == "NOT_ALLOWED", "다른 클라이언트의 반환 차단");
        Assert((await Run(Req("launch"))).Code == "INVALID_STAGE", "배포 전 실행 금지");
        Assert((await Run(Req("deploy") with { RunId = "unknown" })).Code == "NOT_ALLOWED", "작업 ID 검증");
        Assert((await Run(Req("deploy"))).Ok && (await Run(Req("launch"))).Ok, "배포와 실행 요청");
        Assert((await Run(Req("launch"))).Code == "INVALID_STAGE", "중복 실행 방지");
        var capture = await Run(Req("screenshot"));
        Assert(capture.Ok && capture.Picture?.Length > 24 && File.Exists(capture.File), "PNG 증거");
        Assert((await Run(Req("collect"))).Ok, "결과 회수");
        db.SetAccess(p, Access.Read | Access.Capture);
        Assert((await Run(Req("renew"))).Ok, "캡처 권한 유지 시 일반 사용권 갱신");
        db.SetAccess(db.Get(p.Id), Access.Read);
        var history = new History(db);
        var before = history.Inspect(p);
        Assert((await Run(Req("renew"))).Code == "NOT_ALLOWED" && before != null && history.Inspect(p) == before,
            "조회 전용 전환 후 갱신 거부 및 만료 시각 유지");
        db.SetAccess(db.Get(p.Id), Access.None);
        Assert((await Run(Req("renew"))).Code == "NOT_ALLOWED", "전체 권한 철회 후 갱신 거부");
        Assert(!(await Run(Req("collect"))).Ok && (await Run(Req("release"))).Ok, "권한 철회 즉시 적용 및 소유자 반납");
        db.Save(p, false);
        Assert(db.Get(p.Id).Ai == Access.None, "이전 속성 창의 권한 덮어쓰기 방지");
        var savedRun = a.RunId;
        var previous = new Request("acquire", p.Id, RunId: savedRun, Project: project);
        db.SetAccess(db.Get(p.Id), Access.Read | Access.Capture);
        Assert((await Run(previous)).Code == "NOT_ALLOWED", "캡처 허용만으로 이전 작업 결과 조회 불가");
        db.SetAccess(db.Get(p.Id), Access.Read | Access.Logs);
        Assert((await Run(previous with { Project = "" })).Code == "NOT_ALLOWED" &&
            (await Run(previous with { RunId = Guid.NewGuid().ToString("N") })).Code == "NOT_ALLOWED",
            "프로젝트 미지정과 기록에 없는 작업의 결과 회수 차단");
        a = await Run(previous);
        Assert(a.Ok && a.RunId == savedRun && (await Run(Req("collect"))).Ok, "결과 회수 전용 권한으로 직전 작업 영수증 확인");
        Assert((await Run(Req("renew"))).Ok, "로그 권한으로 영수증 전용 사용권 갱신");
        Assert((await Run(Req("deploy"))).Code == "NOT_ALLOWED" && (await Run(Req("release"))).Ok,
            "결과 전용 권한은 배포 불가 및 일반 반환 허용");
        db.SetAccess(db.Get(p.Id), AllAccess);
        a = await Run(previous);
        Assert(a.Ok && (await Run(Req("screenshot"))).Code == "INVALID_STAGE" &&
            (await Run(Req("launch"))).Code == "INVALID_STAGE" && (await Run(Req("deploy"))).Code == "INVALID_STAGE",
            "다른 권한이 있어도 과거 작업으로 새 캡처 또는 실행 불가");
        db.SetAccess(db.Get(p.Id), Access.Read | Access.Capture);
        Assert((await Run(Req("renew"))).Code == "NOT_ALLOWED" && (await Run(Req("release"))).Ok,
            "로그 권한 철회 시 캡처 권한으로 영수증 전용 사용권 갱신 불가 및 반환 허용");
        db.SetAccess(db.Get(p.Id), AllAccess);
        a = await Run(new("acquire", p.Id, Project: project));
        var external = new InterruptedTransfer();
        var stopped = new Operations(db, external);
        Assert((await stopped.Invoke(Req("deploy"), Caller.Cli)).Code == "BUSY", "전송 중 외부 사용 감지");
        Assert((await stopped.Invoke(Req("launch"), Caller.Cli)).Code == "INVALID_STAGE" &&
            (await stopped.Invoke(Req("deploy"), Caller.Cli)).Code == "INVALID_STAGE" && external.Calls == 1,
            "차단된 전송에서 시작·자동 재시도 금지");
        Assert((await Run(Req("release"))).Ok, "중단한 작업의 소유권 반환");
        a = await Run(new("acquire", p.Id, Project: project));
        var slow = new Operations(db, new Delayed(), TimeSpan.FromMilliseconds(250));
        Assert((await slow.Invoke(Req("launch"), Caller.Cli)).Code == "INVALID_STAGE", "잘못된 단계 차단");
        Assert((await slow.Invoke(Req("deploy"), Caller.Cli)).Code == "TIMEOUT", "배포 시간 제한");
        Assert((await Run(Req("deploy"))).Code == "REVIEW_REQUIRED", "시간 초과 이후 자동 재실행 방지");

        int cli = Array.IndexOf(args, "--cli");
        if (cli >= 0) await CliTest(Path.GetFullPath(args[cli + 1]));
    }

    static bool CheckZip(ZipArchive z)
    {
        using (z)
        using (var input = new StreamReader(z.Entries.Single().Open()))
            return z.Entries[0].FullName == "하위/demo.exe" && input.ReadToEnd() == "test only";
    }

    static async Task CliTest(string cli)
    {
        string id = Guid.NewGuid().ToString("N");
        string root = Path.Combine(Path.GetTempPath(), "dk-vm-demo-" + id);
        if (Directory.Exists(root)) throw new IOException();
        var db = new Catalog(root, true);
        db.Seed(2);
        var p = db.All()[0];
        db.SetAccess(p, AllAccess);
        async Task<(int Exit, Reply Response)> Invoke(params string[] args)
        {
            var start = new ProcessStartInfo(cli) { CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args.Concat(["--demo","--instance",id,"--json"])) start.ArgumentList.Add(arg);
            using var proc = Process.Start(start)!;
            var read = proc.StandardOutput.ReadToEndAsync();
            var err = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            string output = await read;
            if ((await err).Length != 0 || output.Contains("DO_NOT_ECHO") || output.Contains("vmx", StringComparison.OrdinalIgnoreCase) ||
                output.Contains("Credential", StringComparison.OrdinalIgnoreCase)) throw new Exception("unexpected CLI output");
            return (proc.ExitCode, JsonSerializer.Deserialize<Reply>(output, Data.Json)!);
        }
        try
        {
            var list = await Invoke("list");
            Assert(list.Exit == 0 && ((JsonElement)list.Response.Evidence!).GetArrayLength() == 1, "CLI JSON 목록 필터");
            Assert((await Invoke("status","--vm",db.All()[1].Id)).Exit == 3, "CLI 비허용 VM 차단");
            Assert((await Invoke("status","--unknown","DO_NOT_ECHO")).Exit == 2, "CLI 잘못된 인수 비노출");
            Assert((await Invoke("list","--demo","501")).Exit == 2, "CLI 모의 수량 상한");
            Assert((await Invoke("list","--demo","1")).Exit == 2, "서로 다른 모의 환경 옵션 혼용 차단");
            var two = await Task.WhenAll(Invoke("acquire","--vm",p.Id), Invoke("acquire","--vm",p.Id));
            Assert(two.Count(x => x.Exit == 0) == 1 && two.Count(x => x.Exit == 4) == 1, "실제 CLI 두 프로세스 동시 획득 차단");
            var lease = two.Single(x => x.Exit == 0).Response;
            Assert((await Invoke("screenshot","--vm",p.Id,"--lease",lease.LeaseId,"--run",lease.RunId)).Exit == 0, "다른 프로세스에서 사용권 유지");
            db.SetAccess(db.Get(p.Id), Access.Read);
            var denied = await Invoke("renew","--vm",p.Id,"--lease",lease.LeaseId);
            Assert(denied.Exit == 3 && denied.Response.Code == "NOT_ALLOWED", "CLI 조회 전용 갱신 거부");
            Assert((await Invoke("release","--vm",p.Id,"--lease",lease.LeaseId)).Exit == 0, "CLI 반환");
            Assert((await Invoke("acquire","--vm",p.Id)).Exit == 3, "CLI 조회 전용 신규 획득 거부");
            db.SetAccess(db.Get(p.Id), Access.Read | Access.Deploy);
            var project = p.Projects.Single().Name;
            var fresh = (await Invoke("acquire","--vm",p.Id,"--project",project)).Response;
            Assert((await Invoke("renew","--vm",p.Id,"--lease",fresh.LeaseId)).Exit == 0, "CLI 배포 권한으로 갱신");
            Assert(fresh.Ok && (await Invoke("deploy","--vm",p.Id,"--lease",fresh.LeaseId,"--run",fresh.RunId)).Exit == 0 &&
                (await Invoke("release","--vm",p.Id,"--lease",fresh.LeaseId)).Exit == 0, "CLI 모의 배포와 반환");
            db.SetAccess(db.Get(p.Id), Access.Read | Access.Logs);
            var receipt = (await Invoke("acquire","--vm",p.Id,"--project",project,"--run",fresh.RunId)).Response;
            Assert(receipt.Ok && receipt.RunId == fresh.RunId && receipt.LeaseId != fresh.LeaseId &&
                (await Invoke("collect","--vm",p.Id,"--lease",receipt.LeaseId,"--run",receipt.RunId)).Exit == 0 &&
                (await Invoke("release","--vm",p.Id,"--lease",receipt.LeaseId)).Exit == 0, "CLI 결과 전용 기존 작업 조회와 반환");
        }
        finally
        {
            if (Path.GetFileName(root) == "dk-vm-demo-" + id && Data.IsId(id) &&
                Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                Directory.Delete(root, true);
        }
    }
}
