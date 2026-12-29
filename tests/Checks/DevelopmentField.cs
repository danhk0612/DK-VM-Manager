using DK.Vm;
using System.Diagnostics;
using System.Text.Json;

internal static partial class Checks
{
    // Manually selected steps only. Never change the installed profile or its AI permissions.
    static async Task<int> DevelopmentField(string build, string id, string action)
    {
        if (Process.GetProcessesByName("vmrun").Length > 0) throw new VmException("BUSY");
        if (!build.StartsWith("DK-VM-Manager-0.2.0-win-x64") || build != Path.GetFileName(build) ||
            action is not ("begin" or "observe" or "prepare" or "suspend" or "resume" or "run" or "test" or
                "inspect" or "preview" or "finish" or "reviewed-cleanup" or "renew" or "end")) throw new VmException("BAD_REQUEST");
        var profile = FieldProfile(build);
        string path = FieldFolder(id);
        var db = new Catalog(path, false);
        var dev = new Development(db);
        var global = Catalog.Open(false);
        using var outer = new LeaseGuard(global, profile);
        if (action == "begin")
        {
            if (outer.Current != null || Directory.Exists(path)) throw new VmException("BUSY");
            Directory.CreateDirectory(path);
            db.Save(profile with { Projects = [] }, true);
            dev.Save(db.Get(profile.Id), new(profile.Id, true, AutoStart: false));
            var owner = outer.Acquire(profile, "", Caller.Cli);
            outer.Save(owner with { RunId = id, Stage = "requested" });
            Console.WriteLine("PASS isolated development catalog / shared VM reservation");
            return 0;
        }

        var p = dev.Default ?? throw new VmException("STALE");
        if (outer.Current is not { Active: false, Uncertain: false, Project: "", Stage: "requested" } held ||
            held.RunId != id || held.VmId != p.Id ||
            held.Caller != Caller.Cli || !LocalPath.Equal(p.Vmx, profile.Vmx)) throw new VmException("NOT_ALLOWED");
        if (action != "end") outer.Verify(p.Id, held.Id, Caller.Cli);
        var claim = new History(db).Inspect(p);
        if (action == "renew")
        {
            outer.Save(held with { Expires = DateTimeOffset.UtcNow.AddMinutes(15) });
            Console.WriteLine("PASS field reservation renewed");
            return 0;
        }
        if (action == "end")
        {
            if (claim != null) throw new VmException("REVIEW_REQUIRED");
            dev.Save(p, new(p.Id));
            outer.End();
            Console.WriteLine("PASS permission removed / shared reservation returned");
            return 0;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = timeout.Token;
        if (action == "reviewed-cleanup")
        {
            // Explicit step after checking that our own test manager has exited.
            if (claim != null) throw new VmException("BUSY");
            var last = new History(db).Read(p.Id).First(x => x.Action == "deploy" && x.Code == "OK");
            if (!Data.IsId(last.RunId)) throw new VmException("INVALID_DATA");
            var folder = LocalPath.Below(path, $@"runs\{p.Id}\{last.RunId}");
            var check = held with { RunId = last.RunId, Stage = "cleanup" };
            var backend = new VMwareBackend();
            var receipt = await backend.Run("collect", p, check, null, folder, ct);
            if (receipt.Code != "OK") throw new VmException(receipt.Code);
            var cleaned = await backend.Run("cleanup", p, check, null, folder, ct);
            Console.WriteLine("Reviewed test folder / " + cleaned.Code);
            return cleaned.Code == "OK" ? 0 : 1;
        }
        var ops = new Operations(db);
        Reply result;
        if (action is "run" or "test")
        {
            if (claim != null) throw new VmException("BUSY");
            var project = profile.Projects.Single();
            result = await dev.Execute(new(action, p.Id, project.Folder, project.Application, Expected: p), Caller.Desktop, ct);
            if (result.Picture != null) Assert(result.Picture.Length > 24, "테스트 PNG");
        }
        else if (action == "inspect" || action == "preview")
        {
            result = await ops.Invoke(new(action, p.Id, claim?.Id ?? "", claim?.RunId ?? "", Expected: p), Caller.Desktop, ct);
            if (result.Evidence is UiEvidence ui)
                Assert(ui.Items.Any(x => x.AutomationId == "Search") && !ui.Mock, $"실행한 창의 UI 요소 {ui.Items.Length}개");
            if (action == "preview" && result.Picture != null)
            {
                Assert(result.Picture.Length > 24, "실제 미리보기 PNG");
                await File.WriteAllBytesAsync(LocalPath.Below(path, Guid.NewGuid().ToString("N") + ".png"), result.Picture, ct);
            }
        }
        else if (action == "finish")
        {
            if (claim == null) throw new VmException("INVALID_STAGE");
            result = await dev.Execute(new("finish", p.Id, LeaseId: claim.Id, RunId: claim.RunId), Caller.Desktop, ct);
            if (result.Ok) Console.WriteLine(JsonSerializer.Serialize(result.Evidence, Data.Json));
        }
        else
        {
            if (action is "suspend" or "resume")
            {
                var observed = await VmPower.Observe(p, false, ct);
                if (action == "suspend" && observed.Code != "TOOLS_READY" ||
                    action == "resume" && observed.Power != Power.Suspended) throw new VmException("INVALID_STAGE");
            }
            result = await dev.Execute(new(action == "resume" ? "start" : action, p.Id, Expected: p), Caller.Desktop, ct);
            if (result.Evidence is VmState s) Console.WriteLine($"{s.Power} / {s.Tools} / {s.Session} / {s.Code}");
        }
        Console.WriteLine($"{action} / {result.Code}");
        return result.Ok ? 0 : 1;
    }
}
