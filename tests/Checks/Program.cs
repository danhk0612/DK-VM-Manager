using DK.Vm;

internal static partial class Checks
{
    static int count;
    static void Assert(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {++count}: {message}");
    }

    static void Reject(Action action, string expected)
    {
        try { action(); }
        catch (VmException ex) when (ex.Code == expected) { Assert(true, expected); return; }
        throw new Exception($"Expected {expected}");
    }

    static int Main(string[] args)
    {
        if (args is ["--make-history", string historyId]) return MakeHistory(historyId).GetAwaiter().GetResult();
        if (args is ["--verified-guest", string candidate, string run])
            return FieldCheck(() => VerifyGuest(candidate, run));
        if (args is ["--verified-window", string artifact, string id, string step])
            return FieldCheck(() => VerifyWindow(artifact, id, step));
        if (args is ["--verified-development", string build, string session, string action])
            return FieldCheck(() => DevelopmentField(build, session, action));
        string temp = Path.Combine(Path.GetTempPath(), "dk-vm-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Phase1(temp);
            Placement();
            Phase2(temp, args).GetAwaiter().GetResult();
            ConfigTests(temp);
            Phase4();
            UiPermissions(temp).GetAwaiter().GetResult();
            Phase5(temp).GetAwaiter().GetResult();
            CheckDevelopment(temp).GetAwaiter().GetResult();
            if (args.Contains("--legacy"))
            {
                if (Environment.GetEnvironmentVariable("DKVM_TEST_VMX") is not { Length: > 0 } testVmx)
                    throw new VmException("CONFIG_MISMATCH");
                string path = Path.Combine(Data.LegacyRoot, "Config", "vmware.json");
                var before = File.ReadAllBytes(path);
                var imported = Legacy.Load();
                if (!LocalPath.Equal(imported.Vmx, LocalPath.VmPath(testVmx)))
                    throw new VmException("CONFIG_MISMATCH");
                Legacy.Verify(imported);
                if (args.Contains("--tools"))
                {
                    var running = Bridge.Running(CancellationToken.None).GetAwaiter().GetResult();
                    var merged = Catalog.Merge([imported], running).Single();
                    Assert(merged.State.Power is Power.Unknown or Power.Running, "등록 VM 실행 목록 대조 / " + merged.State.Power);
                    var actual = Bridge.Check(imported, false, CancellationToken.None, true).GetAwaiter().GetResult();
                    Assert(actual.Code is "TOOLS_READY" or "TOOLS_NOT_READY", $"지정 VM Tools 조회 / {actual.Code}");
                }
                var catalog = new Catalog(Path.Combine(temp, "import"), false);
                catalog.Save(imported, true);
                Assert(catalog.All().Single().FromCodex && File.Exists(imported.Vmx), "등록된 기존 VM 설정 읽기");
                if (args.Contains("--snapshots"))
                {
                    var result = new Operations(catalog);
                    Reply Invoke(Request request) => result.Invoke(request, Caller.Desktop).GetAwaiter().GetResult();
                    var lease = Invoke(new("acquire", imported.Id));
                    Assert(lease.Ok, "조회용 등록 VM 사용권");
                    try
                    {
                        var info = Invoke(new("snapshots", imported.Id, lease.LeaseId, lease.RunId));
                        var data = System.Text.Json.JsonSerializer.SerializeToElement(info.Evidence, Data.Json);
                        Assert(info.Ok && data.GetProperty("detail").GetString() is { Length: > 0 },
                            "지정 VM 스냅샷 읽기 전용 조회 / " + info.Code);
                    }
                    finally { Assert(Invoke(new("release", imported.Id, lease.LeaseId)).Ok, "조회 후 사용권 반환"); }
                }
                Assert(before.SequenceEqual(File.ReadAllBytes(path)), "기존 설정 바이트 불변");
            }
            Console.WriteLine($"{count} passed");
            return 0;
        }
        finally
        {
            if (Path.GetDirectoryName(temp) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
                Path.GetFileName(temp).StartsWith("dk-vm-checks-")) Directory.Delete(temp, true);
        }
    }

    static void Phase1(string root)
    {
        var db = new Catalog(root, false);
        Assert(db.All().Count == 0, "빈 목록");
        var path = Path.Combine(root, "한글 & # 1.vmx");
        File.WriteAllText(path, "fixture");
        Profile p = new() { Name = "한글", Vmx = path, Ai = Access.Read };
        db.Save(p, true);
        Assert(new Catalog(root, false).Get(p.Id).Ai == Access.None, "재시작 및 AI 기본 차단");
        Reject(() => db.Save(p with { Id = Guid.NewGuid().ToString("N"), Vmx = path.ToUpperInvariant() }, true), "DUPLICATE");
        Reject(() => db.Save(p, true), "STALE");
        db.Save(p with { Name = "테스트" }, false);
        Assert(db.Get(p.Id).Name == "테스트", "이름과 ID 유지");
        Reject(() => db.Save(p with { Favorite = true }, false, p), "STALE");
        var other = Path.Combine(root, "다른.vmx");
        File.WriteAllText(other, "fixture2");
        db.Save(p with { Vmx = other }, false);
        Assert(db.Get(p.Id).Ai == Access.None, "대상 변경 시 AI 허용 해제");
        Assert(Catalog.Merge(db.All(), [other]).Single().State.Power == Power.Running, "저장 목록과 실행 목록 병합");
        Assert(Catalog.Merge(db.All(), []).Single().State.Power == Power.Unknown, "목록 부재는 미확인");
        Assert(Samples.Create(12).Select(x => x.State.Power).Distinct().Count() == 3, "종료와 실행 및 미확인 구분");
        Assert(new Operations(db).Invoke(new("start", p.Id), Caller.Desktop).GetAwaiter().GetResult().Code == "UNSUPPORTED" &&
            new Operations(db).Invoke(new("stop", p.Id), Caller.Desktop).GetAwaiter().GetResult().Code == "UNSUPPORTED",
            "실제 전원 조작 경로 없음");
        db.Remove(p.Id);
        Assert(File.ReadAllText(other) == "fixture2" && db.All().Count == 0, "등록 해제 후 VMX 보존");
        var demo = new Catalog(Path.Combine(root, "Demo"), true);
        Assert(Catalog.Demo(0).SampleSize == 0 && Catalog.Demo(100).SampleSize == 100 && demo.SampleSize == null,
            "GUI·CLI 수량별 모의 저장소 구분");
        Reject(() => Catalog.Demo(501), "BAD_REQUEST");
        var snippet = CodexConfig.Snippet(Path.Combine(root, "dkvm.exe"), demo: true, sampleSize: 100);
        Assert(snippet.Contains("\"--demo\", \"100\""), "MCP 미리보기와 UI 모의 목록 수량 일치");
        demo.Seed();
        demo.Seed();
        Assert(demo.All().Count == 12 && db.All().Count == 0, "모의 데이터 격리와 재기동");
        using var fileLock = Disk.Lock(Path.Combine(root, "profiles.json.lock"));
        Reject(() => db.Save(p, true), "BUSY");
    }
}
