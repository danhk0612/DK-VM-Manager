using DK.Vm;
using System.Diagnostics;
using System.Text.Json;

internal static partial class Checks
{
    static int FieldCheck(Func<Task<int>> run)
    {
        try { return run().GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            var code = Messages.Code(ex);
            Console.WriteLine("FAIL field / " + code);
            return code == "BUSY" ? 4 : 1;
        }
    }

    // Only the designated desktop and this build. Never selected by a normal verification run.
    static string FieldFolder(string runId)
    {
        if (!Data.IsId(runId)) throw new VmException("INVALID_PATH");
        return LocalPath.Below(Data.LegacyRoot, @"Output\dk-field-" + runId);
    }

    static Profile FieldProfile(string candidate)
    {
        var p = Legacy.Load();
        if (Environment.GetEnvironmentVariable("DKVM_TEST_VMX") is not { Length: > 0 } testVmx ||
            !LocalPath.Equal(p.Vmx, LocalPath.VmPath(testVmx)) || !p.Encrypted)
            throw new VmException("CONFIG_MISMATCH");
        var package = LocalPath.Below(Path.Combine(Environment.CurrentDirectory, "artifacts"), candidate);
        var project = new Project("DK-VM-Manager", package, "DK-VM-Manager.exe", true);
        if (!File.Exists(LocalPath.Below(package, project.Application)) || !File.Exists(LocalPath.Below(package, "SHA256SUMS.txt")))
            throw new VmException("ARTIFACT_MISSING");
        return p with { Projects = [project] };
    }

    static async Task<int> VerifyGuest(string candidate, string runId)
    {
        if (Process.GetProcessesByName("vmrun").Length > 0) throw new VmException("BUSY");
        var p = FieldProfile(candidate);
        var project = p.Projects.Single();
        string output = FieldFolder(runId);
        if (Directory.Exists(output)) throw new VmException("CONFLICT");
        Directory.CreateDirectory(output);
        var backend = new VMwareBackend();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = cancel.Token;
        var db = new Catalog(output, false);
        db.Save(p, true);
        // Share the normal per-VM lock, without importing a profile into the user's catalog.
        using var guard = new LeaseGuard(Catalog.Open(false), p);
        if (guard.Current != null) throw new VmException("BUSY");
        var local = guard.Acquire(p, project.Name, Caller.Cli);
        var lease = guard.Save(local with { RunId = runId });
        try
        {
            var state = await backend.Inspect(p, false, ct);
            Assert(state.Code == "OK" && state.Session == Link.Ready, "대화형 게스트 / " + state.Code);
            async Task<BridgeResult> Run(string action)
            {
                lease = guard.Save(lease with { Active = true });
                var reply = await backend.Run(action, p, lease, project, output, ct);
                Assert(reply.Code == "OK", action + " / " + reply.Code);
                var stage = action switch { "deploy" => "deployed", "launch" => "requested", _ => lease.Stage };
                lease = guard.Save(lease with { Active = false, Stage = stage });
                return reply;
            }
            var deployed = await Run("deploy");
            using var upload = JsonDocument.Parse(await File.ReadAllTextAsync(deployed.LocalFile!, ct));
            int count = upload.RootElement.GetProperty("count").GetInt32();
            var digest = upload.RootElement.GetProperty("sha256").GetString();
            Assert(upload.RootElement.GetProperty("stage").GetString() == "deployed" &&
                count == Directory.EnumerateFiles(project.Folder, "*", SearchOption.AllDirectories).Count() &&
                digest?.Length == 64, "게스트 실측 " + count + "개 및 전송 ZIP SHA-256 대조");
            await Run("launch");
            var receipt = await Run("collect");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(receipt.LocalFile!, ct));
            Assert(doc.RootElement.GetProperty("stage").GetString() == "requested" &&
                doc.RootElement.GetProperty("sha256").GetString() == digest &&
                doc.RootElement.GetProperty("count").GetInt32() == count &&
                doc.RootElement.GetProperty("pid").GetInt32() > 0,
                "시작 요청 영수증 회수 / 창 준비 별도 확인");
            var image = await Run("screenshot");
            Assert(new FileInfo(LocalPath.Below(output, image.Info)).Length > 1000, "게스트 화면 파일");
            Console.WriteLine("capture=" + image.Info);
            return 0;
        }
        catch
        {
            guard.Save(lease with { Active = false, Uncertain = true });
            throw;
        }
    }

    static async Task<int> VerifyWindow(string candidate, string runId, string step)
    {
        var target = step == "finish-reviewed" ? Legacy.Load() : FieldProfile(candidate);
        if (Environment.GetEnvironmentVariable("DKVM_TEST_VMX") is not { Length: > 0 } testVmx ||
            !LocalPath.Equal(target.Vmx, LocalPath.VmPath(testVmx)) || !target.Encrypted)
            throw new VmException("CONFIG_MISMATCH");
        var db = new Catalog(FieldFolder(runId), false);
        var p = db.All().Single();
        if (step == "finish-reviewed") target = target with { Projects = p.Projects };
        if (!p.SameTarget(target with { Id = p.Id })) throw new VmException("CONFIG_MISMATCH");
        using var guard = new LeaseGuard(Catalog.Open(false), p);
        if (guard.Current is not { } l || l.RunId != runId || l.VmId != p.Id || l.Project != "DK-VM-Manager" ||
            l.Caller != Caller.Cli || Process.GetProcessesByName("vmrun").Length != 0)
            throw new VmException("BUSY");
        if (step == "finish-reviewed")
        {
            // Manual invocation only after independently reviewing this test run and its guest window.
            guard.End();
            Assert(guard.Current == null, "실기 시험용 사용권 반환");
            return 0;
        }
        if (l.Active || l.Uncertain || l.Stage != "requested") throw new VmException("REVIEW_REQUIRED");
        string folder = LocalPath.Below(db.Root, $@"runs\{p.Id}\{runId}");
        Directory.CreateDirectory(folder);
        UiCommand command = step switch
        {
            "inspect" => new(),
            "click" => new("Toolbar_navigation"),
            "type" => new("Search", "검증 DK"),
            "key" => new("Search", Key: "Escape"),
            _ => throw new VmException("UNSUPPORTED")
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        guard.Save(l with { Active = true });
        try
        {
            var result = await GuestWindow.Run(db, p, p.Projects.Single(), l, folder,
                new(step, p.Id, l.Id, l.RunId, Ui: command), cancel.Token);
            Assert(result.Ok, "창 시험 요청 / " + result.Code);
            if (step == "inspect")
            {
                var frame = Disk.Read<UiFrame?>(LocalPath.Below(folder, "ui-frame.json"), null)!;
                Assert(frame.Items.Any(it => it.AutomationId == "Search" && it.ControlType == "ControlType.Edit")
                    && frame.Items.Any(it => it.AutomationId == "Toolbar_navigation" && it.ControlType == "ControlType.Button"),
                    $"실행한 관리 창 확인 / {frame.Width}x{frame.Height} DPI {frame.Dpi} / {frame.Items.Length}개 요소");
            }
            guard.Save(l with { Expires = DateTimeOffset.UtcNow.AddMinutes(15) });
            return 0;
        }
        catch (Exception ex)
        {
            guard.Save(l with { Uncertain = step != "inspect" && !GuestWindow.BlockedBeforeInput(ex) });
            Console.WriteLine("창 시험 실패 / " + Messages.Code(ex));
            return 1;
        }
    }
}
