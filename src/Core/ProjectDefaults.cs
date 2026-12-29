namespace DK.Vm;

// A project's preferred VM is independent of the preferred build within a VM.
// It cannot grant access or create a profile. Replacing a registered target invalidates the association.
public sealed class ProjectDefaults(Catalog db)
{
    sealed record Preference(string Name, string Folder, string VmId, string Vmx);
    string FilePath => LocalPath.Below(db.Root, "project-defaults.json");

    static bool Same(string name, string folder, Project project) =>
        name.Equals(project.Name, StringComparison.OrdinalIgnoreCase) && LocalPath.Equal(folder, project.Folder);
    public static bool Same(Project a, Project b) => Same(a.Name, a.Folder, b);

    public Profile? Resolve(Project project)
    {
        var saved = Disk.Read<Preference[]>(FilePath, []).SingleOrDefault(r => Same(r.Name, r.Folder, project));
        if (saved == null) return null;
        return db.All().SingleOrDefault(p => p.Id == saved.VmId && LocalPath.Equal(p.Vmx, saved.Vmx) &&
            p.Projects.Any(x => Same(x, project)));
    }

    public void Set(Project project, Profile? target)
    {
        using var gate = Disk.Writer(FilePath + ".lock");
        var profiles = db.All();
        if (target != null && !profiles.Any(p => p.SameTarget(target) && p.Projects.Any(x => Same(x, project))))
            throw new VmException("STALE");
        var rows = Disk.Read<Preference[]>(FilePath, []).Where(r => !Same(r.Name, r.Folder, project) &&
            profiles.Any(p => p.Id == r.VmId && LocalPath.Equal(p.Vmx, r.Vmx) && p.Projects.Any(x => Same(r.Name, r.Folder, x)))).ToList();
        if (target != null) rows.Add(new(project.Name, project.Folder, target.Id, target.Vmx));
        Disk.Write(FilePath, rows);
    }
}
