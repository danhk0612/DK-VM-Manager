namespace DK.Vm;

public sealed class History(Catalog db)
{
    static string RequireId(string id) => Data.IsId(id) ? id : throw new VmException("INVALID_PATH");
    string Events(string id) => LocalPath.Below(db.Root, @"history\" + RequireId(id));
    string Runs(string id) => LocalPath.Below(db.Root, @"runs\" + RequireId(id));
    string Folder(string id, string runId) => LocalPath.Below(Runs(id), RequireId(runId));

    public void Record(Profile p, Request r, Reply reply, long elapsed, string project)
    {
        if (r.Action is not ("check" or "acquire" or "renew" or "release" or "deploy" or "launch" or "screenshot" or
            "inspect" or "click" or "type" or "key" or "collect" or "snapshots" or "recover" or "prune" or "cancel" or "start" or "stop" or
            "suspend" or "observe" or "prepare" or "finish" or "cleanup" or "run" or "test" or "verify")) return;
        var time = DateTimeOffset.UtcNow;
        var name = time.Ticks.ToString("D19") + "-" + Guid.NewGuid().ToString("N") + ".json";
        string image = r.Action == "screenshot" && reply.Ok && reply.File != null ? Path.GetFileName(reply.File) : "";
        string run = Data.IsId(reply.RunId) ? reply.RunId : Data.IsId(r.RunId) ? r.RunId : "";
        // Never record client-supplied text or vmrun output. Only store a registered project name.
        string safeProject = p.Projects.Any(x => x.Name == project) ? project : "";
        string detail = reply.Ok ? r.Action switch
        {
            "click" or "type" or "key" => "INPUT_REQUESTED",
            "launch" => "REQUESTED", "deploy" => "DEPLOYED", "collect" => "RESULT_RECEIVED",
            "screenshot" => db.Mock ? "MOCK_PNG" : "PNG", _ => ""
        } : reply.Code;
        var entry = new HistoryEntry(time, p.Id, safeProject, r.Action, reply.Code, elapsed, run, detail, image, p.Name);
        Disk.Write(LocalPath.Below(Events(p.Id), name), entry);
    }

    public IReadOnlyList<HistoryEntry> Read(string vmId, int limit = 500)
    {
        string events = Events(vmId);
        if (!Directory.Exists(events)) return [];
        var result = new List<HistoryEntry>();
        foreach (string file in Directory.EnumerateFiles(events, "*.json").OrderDescending(StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 0, 10000)))
        {
            try
            {
                if (Disk.Read<HistoryEntry?>(file, null) is { } row && row.VmId == vmId) result.Add(row);
            }
            catch (Exception ex) when (ex is IOException or VmException) { }
        }
        return result;
    }

    public string? Image(HistoryEntry entry)
    {
        if (entry.Action != "screenshot" || entry.Code != "OK" || !Data.IsId(entry.RunId) ||
            !Data.IsId(Path.GetFileNameWithoutExtension(entry.ImageName)) ||
            Path.GetFileName(entry.ImageName) != entry.ImageName || !entry.ImageName.EndsWith(".png")) return null;
        string path = LocalPath.Below(Folder(entry.VmId, entry.RunId), entry.ImageName);
        return File.Exists(path) ? path : null;
    }

    public Lease? Inspect(Profile p)
    {
        using var guard = new LeaseGuard(db, p);
        return guard.Current;
    }

    public void Recover(Profile p, string expectedRunId, bool reviewed)
    {
        using var guard = new LeaseGuard(db, p);
        if (!reviewed || guard.Current is not { } lease || lease.RunId != expectedRunId || lease.VmId != p.Id)
            throw new VmException("NOT_ALLOWED");
        guard.Recover(reviewed);
        db.UpdateState(p.Id, null, "사용권 회수");
        Record(p, new("recover", p.Id, RunId: lease.RunId), new(true, "OK"), 0, lease.Project);
    }

    // A receipt in the local database identifies each output owned by this program.
    sealed record Owned(string Name, long Size, long LastWrite);
    sealed record Manifest(string VmId, string RunId, DateTimeOffset Updated, Owned[] Files, bool Successful = false);
    internal void Complete(Profile p, string runId)
    {
        string receipt = LocalPath.Below(Folder(p.Id, runId), ".dk-results.json");
        if (Disk.Read<Manifest?>(receipt, null) is { } m && m.VmId == p.Id && m.RunId == runId)
            Disk.Write(receipt, m with { Successful = true });
    }
    internal void Track(Profile p, string runId, string path)
    {
        string dir = Folder(p.Id, runId);
        var info = new FileInfo(LocalPath.Plain(path));
        if (info.DirectoryName != dir || !info.Exists) throw new VmException("INVALID_PATH");
        string receipt = LocalPath.Below(dir, ".dk-results.json");
        var old = Disk.Read<Manifest?>(receipt, null);
        var files = (old?.Files ?? []).Where(x => x.Name != info.Name).ToList();
        files.Add(new(info.Name, info.Length, info.LastWriteTimeUtc.Ticks));
        Disk.Write(receipt, new Manifest(p.Id, runId, DateTimeOffset.UtcNow, files.ToArray()));
    }

    public long Prune(Profile p, long bytes) => Prune(p, bytes, 7, false);

    internal long Prune(Profile p, long bytes, int days, bool automatic)
    {
        if (bytes < 0) throw new VmException("INVALID_DATA");
        using var guard = new LeaseGuard(db, p);
        if (guard.Current != null) throw new VmException("BUSY");
        var root = Runs(p.Id);
        if (!Directory.Exists(root)) return 0;
        var groups = new List<Manifest>();
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            string run = Path.GetFileName(folder);
            if (!Data.IsId(run)) continue;
            var m = Disk.Read<Manifest?>(LocalPath.Below(folder, ".dk-results.json"), null);
            if (m?.RunId == run && m.VmId == p.Id) groups.Add(m);
        }
        long total = groups.Sum(g => g.Files.Sum(f => f.Size));
        long removed = 0;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
        foreach (var g in groups.OrderBy(g => g.Updated))
        {
            if (automatic)
            {
                if (g.Updated >= cutoff && total - removed <= bytes) break;
                if (!g.Successful) continue;
            }
            else if (g.Updated >= cutoff || total - removed <= bytes) break;
            string dir = Folder(p.Id, g.RunId);
            var keep = new List<Owned>();
            foreach (var f in g.Files)
            {
                if (f.Name is not ("package.zip" or "ui-frame.json") && (!Data.IsId(Path.GetFileNameWithoutExtension(f.Name)) ||
                    Path.GetExtension(f.Name) is not (".json" or ".png") || f.Name != Path.GetFileName(f.Name)))
                    throw new VmException("INVALID_DATA");
                string path = LocalPath.Below(dir, f.Name);
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                if (info.Length != f.Size || info.LastWriteTimeUtc.Ticks != f.LastWrite)
                {
                    keep.Add(f);
                    continue;
                }
                File.Delete(path);
                removed += f.Size;
            }
            string manifest = LocalPath.Below(dir, ".dk-results.json");
            if (keep.Count == 0) File.Delete(manifest);
            else Disk.Write(manifest, g with { Files = keep.ToArray() });
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        Record(p, new("prune", p.Id), new(true, "OK"), 0, "");
        return removed;
    }
}
