using DK.Vm;
using System.IO.Compression;

internal static partial class Checks
{
    // Produce test-only history for the first sample VM. No profile, lease or settings are exported.
    static async Task<int> MakeHistory(string id)
    {
        if (!Data.IsId(id) || !File.Exists("DK-VM-Manager.slnx")) return 2;
        string root = LocalPath.Below(Environment.CurrentDirectory, @".work\history-" + id);
        if (Directory.Exists(root) || File.Exists(root + ".zip")) return 3;
        var db = new Catalog(root, true);
        db.Seed(100);
        var vm = db.All().First();
        var project = vm.Projects.Single();
        var operations = new Operations(db);
        for (int i = 0; i < 130; i++)
        {
            var lease = await operations.Invoke(new("acquire", vm.Id, Project: project.Name), Caller.Desktop);
            if (!lease.Ok) throw new VmException(lease.Code);
            async Task Act(string action)
            {
                var response = await operations.Invoke(new(action, vm.Id, lease.LeaseId, lease.RunId, project.Name), Caller.Desktop);
                if (!response.Ok || response.HistoryWarning) throw new VmException(response.Code);
            }
            try
            {
                if (i % 4 == 0)
                {
                    var r = new Request("check", vm.Id, RunId: lease.RunId);
                    new History(db).Record(vm, r, Reply.Failure(i % 8 == 0 ? "AUTH_FAILED" : "TOOLS_NOT_READY"), 370, project.Name);
                }
                else await Act("renew");
                await Act("screenshot");
            }
            finally { await Act("release"); }
        }

        var history = new History(db);
        var rows = history.Read(vm.Id, 1000);
        Assert(rows.Count == 520 && history.Read(vm.Id).Count == 500, "모의 이력 520건과 최근 500건 제한");
        Assert(rows.Count(e => history.Image(e) != null) == 130, "모의 캡처 130장 조회");
        using var archive = ZipFile.Open(root + ".zip", ZipArchiveMode.Create);
        foreach (var name in new[] { "history", "runs" })
        {
            var folder = LocalPath.Below(root, name);
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                if (Path.GetExtension(path) is not (".png" or ".json")) throw new VmException("INVALID_DATA");
                archive.CreateEntryFromFile(LocalPath.Plain(path), Path.GetRelativePath(root, path).Replace('\\', '/'));
            }
        }
        return 0;
    }
}
