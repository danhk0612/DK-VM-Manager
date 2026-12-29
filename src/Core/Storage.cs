using System.Text.Json;

namespace DK.Vm;

public static class LocalPath
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern uint GetLongPathName(string shortName, System.Text.StringBuilder buffer, uint capacity);

    public static string VmPath(string path)
    {
        string plain = Plain(path);
        if (!File.Exists(plain)) return plain;
        var buffer = new System.Text.StringBuilder(32768);
        uint n = GetLongPathName(plain, buffer, (uint)buffer.Capacity);
        if (n == 0 || n >= buffer.Capacity) throw new VmException("INVALID_PATH");
        return Plain(buffer.ToString());
    }
    public static string Check(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) ||
            value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' ||
            value[2] != '\\' || value[2..].IndexOfAny([':', '/', '"', '?', '*', '|', '<', '>']) >= 0 ||
            value.Any(char.IsControl))
            throw new VmException("INVALID_PATH");
        foreach (string part in value[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.EndsWith(' ') || part.EndsWith('.') || stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
                throw new VmException("INVALID_PATH");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    public static string Plain(string path)
    {
        path = Check(path);
        for (string? node = path; node != null; node = Path.GetDirectoryName(node))
        {
            try
            {
                if (File.GetAttributes(node).HasFlag(FileAttributes.ReparsePoint))
                    throw new VmException("LINK_BLOCKED");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    public static string Below(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Split('\\','/').Any(p => p is "" or "." or "..") || relative.Contains(':'))
            throw new VmException("INVALID_PATH");
        root = Plain(root);
        string target = Plain(Path.Combine(root, relative.Replace('/', '\\')));
        if (!target.StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", StringComparison.OrdinalIgnoreCase))
            throw new VmException("INVALID_PATH");
        return target;
    }

    public static bool Equal(string a, string b) => string.Equals(Check(a), Check(b), StringComparison.OrdinalIgnoreCase);
}

public static class Disk
{
    public static T Read<T>(string path, T fallback)
    {
        LocalPath.Plain(path);
        if (!File.Exists(path)) return fallback;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, Data.Json) ?? throw new VmException("INVALID_DATA");
        }
        catch (JsonException) { throw new VmException("INVALID_DATA"); }
    }

    public static void Write<T>(string path, T value)
    {
        LocalPath.Plain(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(f, value, Data.Json);
                f.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Serialize short profile writes independently of the much longer VM ownership interval.
    sealed class CatalogWriter : IDisposable
    {
        readonly Mutex mutex;
        readonly FileStream stream;
        public CatalogWriter(string path)
        {
            string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
            mutex = new Mutex(false, @"Local\DKVM-Catalog-" + key);
            bool entered = false;
            try
            {
                try { entered = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new VmException("BUSY");
                stream = Lock(path);
            }
            catch
            {
                if (entered) mutex.ReleaseMutex();
                mutex.Dispose();
                throw;
            }
        }
        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { mutex.ReleaseMutex(); mutex.Dispose(); }
        }
    }

    public static IDisposable Writer(string path) => new CatalogWriter(path);

    public static FileStream Lock(string path)
    {
        LocalPath.Plain(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new VmException("BUSY"); }
    }
}

public static class Legacy
{
    private sealed record Config(string Vmrun, string Vmx, string GuestRoot, string HostRoot, bool Encrypted, string GuestUser);
    public static Profile Load()
    {
        var root = Data.LegacyRoot;
        var path = LocalPath.Below(root, @"Config\vmware.json");
        var c = Disk.Read<Config?>(path, null) ?? throw new VmException("CONFIG_MISSING");
        if (!LocalPath.Equal(c.Vmrun, Data.Tool) || !LocalPath.Equal(c.HostRoot, root) ||
            !Path.GetExtension(c.Vmx).Equals(".vmx", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(c.GuestUser) || !LocalPath.Check(c.GuestRoot).EndsWith(@"\CodexVM", StringComparison.OrdinalIgnoreCase))
            throw new VmException("CONFIG_MISMATCH");
        return new Profile { Name = Path.GetFileNameWithoutExtension(c.Vmx), Vmx = LocalPath.VmPath(c.Vmx),
            FromCodex = true, Encrypted = c.Encrypted, GuestRoot = c.GuestRoot };
    }
    public static void Verify(Profile p)
    {
        var original = Load();
        if (!LocalPath.Equal(original.Vmx, p.Vmx) || !LocalPath.Equal(original.GuestRoot, p.GuestRoot) ||
            original.Encrypted != p.Encrypted || p.CredentialId != "")
            throw new VmException("CONFIG_MISMATCH");
    }
}

public sealed class Catalog
{
    public string Root { get; }
    public bool Mock { get; }
    private string Index => Path.Combine(Root, "profiles.json");
    public Catalog(string root, bool mock)
    {
        Root = LocalPath.Plain(root);
        Mock = mock;
    }
    public static Catalog Open(bool mock) => new(mock ? Path.Combine(Data.AppRoot,"Demo") : Data.AppRoot, mock);
    public static Catalog Demo(int count) => count is >= 0 and <= 500
        ? new Catalog(LocalPath.Below(Data.AppRoot, "Demo-" + count), true)
        : throw new VmException("BAD_REQUEST");
    public int? SampleSize => Mock && Path.GetFileName(Root) is string name &&
        name.StartsWith("Demo-", StringComparison.Ordinal) && int.TryParse(name.AsSpan(5), out var n)
        && n is >= 0 and <= 500 && name == "Demo-" + n ? n : null;
    public List<Profile> All() => Disk.Read<List<Profile>>(Index, []);
    public Profile Get(string id) => All().SingleOrDefault(p => p.Id == id) ?? throw new VmException("NOT_ALLOWED");
    public void Seed(int count = 12)
    {
        if (!Mock) throw new VmException("NOT_ALLOWED");
        using var gate = Disk.Writer(Index + ".lock");
        if (!File.Exists(Index)) Disk.Write(Index, Samples.Create(count));
    }
    public void Save(Profile p, bool add, Profile? expected = null)
    {
        if (!Data.IsId(p.Id) || string.IsNullOrWhiteSpace(p.Name) || p.Name.Any(char.IsControl) ||
            !string.Equals(Path.GetExtension(p.Vmx), ".vmx", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Length > 200 || p.CredentialId != "" && !Data.IsId(p.CredentialId))
            throw new VmException("INVALID_PROFILE");
        string full = Mock ? LocalPath.Check(p.Vmx) : LocalPath.VmPath(p.Vmx);
        if (!Mock && p.FromCodex) Legacy.Verify(p);
        if (!Mock && add && !File.Exists(full)) throw new VmException("VMX_MISSING");
        if (p.GuestRoot != "" && LocalPath.Check(p.GuestRoot).Length < 4) throw new VmException("INVALID_PATH");
        ValidateProjects(p);
        using var gate = Disk.Writer(Index + ".lock");
        var rows = All();
        int i = rows.FindIndex(x => x.Id == p.Id);
        if (add != (i < 0)) throw new VmException("STALE");
        if (rows.Any(x => x.Id != p.Id && LocalPath.Equal(x.Vmx, full))) throw new VmException("DUPLICATE");
        p = p with { Vmx = full, Name = p.Name.Trim() };
        if (i >= 0)
        {
            var old = rows[i];
            if (expected != null && (!expected.SameTarget(old) || expected.Name != old.Name ||
                expected.Favorite != old.Favorite || expected.Group != old.Group || !expected.Tags.SequenceEqual(old.Tags)))
                throw new VmException("STALE");
            using var lease = new LeaseGuard(this, old);
            if (lease.Current != null) throw new VmException("BUSY");
            bool checkedAgain = p.State.Checked.HasValue && p.State.Checked > (old.State.Checked ?? DateTimeOffset.MinValue);
            p = p with { Ai = old.Ai, Development = old.Development, State = checkedAgain ? p.State : old.State, Recent = old.Recent, CurrentProject = old.CurrentProject };
            if (old.FromCodex != p.FromCodex || old.FromCodex && !LocalPath.Equal(old.Vmx, full))
                throw new VmException("CONFIG_MISMATCH");
            if (!LocalPath.Equal(old.Vmx, full) || p.GuestRoot != old.GuestRoot || p.CredentialId != old.CredentialId ||
                (!p.Projects.SequenceEqual(old.Projects) && old.Development?.Enabled != true) || p.Encrypted != old.Encrypted)
                p = p with { Ai = Access.None, Development = null, State = checkedAgain ? p.State : new(), CurrentProject = "", Recent = "" };
            rows[i] = p;
        }
        else rows.Add(p with { Ai = Access.None, Development = null });
        Disk.Write(Index, rows);
    }

    public void SetAccess(Profile expected, Access access)
    {
        const Access known = Access.Read | Access.Capture | Access.Logs | Access.Deploy | Access.Launch | Access.Inspect | Access.Input;
        if ((access & ~known) != 0 || access != Access.None && !access.HasFlag(Access.Read) ||
            access.HasFlag(Access.Input) && !access.HasFlag(Access.Inspect) ||
            access.HasFlag(Access.Inspect) && !access.HasFlag(Access.Launch) ||
            access.HasFlag(Access.Launch) && !access.HasFlag(Access.Deploy))
            throw new VmException("NOT_ALLOWED");
        using var gate = Disk.Writer(Index + ".lock");
        var rows = All();
        int i = rows.FindIndex(x => x.Id == expected.Id);
        if (i < 0) throw new VmException("STALE");
        var p = rows[i];
        if (p.Ai != expected.Ai || !p.SameTarget(expected)) throw new VmException("STALE");
        using var lease = new LeaseGuard(this, p);
        if (lease.Current != null && (access & ~p.Ai) != 0) throw new VmException("BUSY");
        rows[i] = p with { Ai = access, Development = access != Development.All && p.Development != null
            ? p.Development with { Enabled = false } : p.Development };
        Disk.Write(Index, rows);
    }

    internal void SetDevelopment(Profile expected, DevSettings settings, bool preserveAccess)
    {
        using var gate = Disk.Writer(Index + ".lock");
        var rows = All();
        int i = rows.FindIndex(p => p.Id == expected.Id);
        if (i < 0 || !rows[i].SameTarget(expected) || rows[i].Ai != expected.Ai ||
            rows[i].Development != expected.Development) throw new VmException("STALE");
        var previous = rows.SingleOrDefault(p => p.Development != null && p.Id != expected.Id);
        using var old = previous == null ? null : new LeaseGuard(this, previous);
        using var selected = new LeaseGuard(this, rows[i]);
        if (old?.Current != null || (selected.Current != null && settings.Enabled)) throw new VmException("BUSY");
        if (previous != null) rows[rows.IndexOf(previous)] = previous with { Development = null };
        rows[i] = rows[i] with { Development = settings, Ai = preserveAccess ? expected.Ai : settings.Enabled ? Development.All : Access.None };
        Disk.Write(Index, rows);
    }

    void ValidateProjects(Profile p)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (p.Projects.Count(x => x.Default) > 1) throw new VmException("INVALID_PROJECT");
        foreach (var project in p.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.Name) || project.Name.Any(char.IsControl) ||
                project.Name.Length > 100 || !names.Add(project.Name) || LocalPath.Check(project.Folder).Length <= 3)
                throw new VmException("INVALID_PROJECT");
            if (!Mock && !Directory.Exists(LocalPath.Plain(project.Folder))) throw new VmException("INVALID_PROJECT");
            if (project.Application != "")
            {
                if (!project.Application.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new VmException("INVALID_PROJECT");
                if (!Mock) LocalPath.Below(project.Folder, project.Application);
            }
        }
    }

    public void Remove(string id)
    {
        using var gate = Disk.Writer(Index + ".lock");
        var rows = All();
        var target = rows.SingleOrDefault(p => p.Id == id) ?? throw new VmException("STALE");
        using var lease = new LeaseGuard(this, target);
        if (lease.Current != null) throw new VmException("BUSY");
        rows.Remove(target);
        Disk.Write(Index, rows);
    }

    public void UpdateState(string id, VmState? state, string recent, string project = "")
    {
        using var gate = Disk.Writer(Index + ".lock");
        var rows = All();
        int i = rows.FindIndex(x => x.Id == id);
        if (i < 0) return;
        var old = rows[i];
        rows[i] = old with { State = state ?? old.State, Recent = recent, CurrentProject = project };
        Disk.Write(Index, rows);
    }

    // 실행 목록에 없다는 사실만으로 전원 꺼짐을 추정하지 않는다.
    public static List<Profile> Merge(IEnumerable<Profile> saved, IEnumerable<string> running)
    {
        var active = new HashSet<string>(running.Select(LocalPath.Check), StringComparer.OrdinalIgnoreCase);
        return saved.Select(p => p with { State = p.State with {
            Power = active.Contains(p.Vmx) ? Power.Running : Power.Unknown } }).ToList();
    }
}

public static class Samples
{
    public static Profile[] Create(int count)
    {
        string[] names = ["Windows 11 Pro", "회귀 테스트 (기본)", "Windows Server 2025", "한글 및 공백 #1",
            "이전 버전 호환성 확인용 Windows 11 장기 지원 배포 사전 테스트 가상 머신", "화면 배율 150%", "개발 도구", "문서 검수"];
        return Enumerable.Range(0, count).Select(i => new Profile
        {
            Id = (i + 1).ToString("x32"),
            Name = i < names.Length ? names[i] : $"테스트 {i+1:00}",
            Group = i % 2 == 0 ? "개발" : "검증",
            Favorite = i < 2, Vmx = $@"D:\Demo\한글 #테스트\VM{i+1}.vmx",
            GuestRoot = @"C:\Demo\CodexVM", Encrypted = i == 0,
            State = (i % 5) switch
            {
                0 => new(Power.Running, Link.Ready, Link.Ready, Link.Ready, DateTimeOffset.Now, "OK", "Windows 11"),
                1 => new(Power.Stopped, Checked: DateTimeOffset.Now, Code: "STOPPED", Os: "Windows 11"),
                2 => new(Power.Running, Link.Ready, Link.Failed, Checked: DateTimeOffset.Now, Code: "AUTH_FAILED", Os: "Windows Server"),
                3 => new(Power.Unknown, Link.Missing, Code: "TOOLS_NOT_READY"),
                _ => new()
            },
            Projects = [new("샘플 프로젝트", @"D:\Demo\출력", "Sample.exe", true)],
            Recent = i == 0 ? "연결 확인" : ""
        }).ToArray();
    }
}
