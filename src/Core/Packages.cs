using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace DK.Vm;

public sealed record Package(string File, int Count, string Sha256);

public static class Packages
{
    const long Limit = 2L * 1024 * 1024 * 1024;
    const int FileLimit = 10000;
    static readonly HashSet<string> Private = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".ssh", ".env", ".codex", "vmware.json", "profiles.json", "config.toml", "credentials", "CodexBackups",
        "guest-credential.xml", "vm-credential.xml", "vmrun.exe", "vmware.exe"
    };

    static void CheckName(string name)
    {
        if (Private.Contains(name) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
            IsConfigStagingFile(name) ||
            Path.GetExtension(name).ToLowerInvariant() is ".pfx" or ".pem" or ".key" or ".p12" or ".vmx" or ".vmdk" or ".dpapi")
            throw new VmException("PRIVATE_FILE");
    }

    internal static string FromInbox(string inbox, string relative)
    {
        var path = LocalPath.Below(inbox, relative);
        foreach (var component in relative.Split('/', '\\')) CheckName(component);
        return path;
    }

    static IEnumerable<string> Walk(string root, CancellationToken ct, int depth = 0)
    {
        if (depth > 64) throw new VmException("LIMIT");
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            ct.ThrowIfCancellationRequested();
            string path = LocalPath.Plain(entry);
            string name = Path.GetFileName(path);
            CheckName(name);
            if (Directory.Exists(path))
                foreach (var child in Walk(path, ct, depth + 1)) yield return child;
            else yield return path;
        }
    }

    static bool IsConfigStagingFile(string name)
    {
        // Conflict recovery can leave a concurrent editor's original file next to config.toml.
        const string prefix = "config.toml.";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            name.Length > prefix.Length + 32 && Data.IsId(name.Substring(prefix.Length, 32)) &&
            name[(prefix.Length + 32)..].ToLowerInvariant() is ".tmp" or ".tmp.recovered" or ".tmp.recovered.new";
    }

    public static async Task<Package> Build(Project project, string runFolder, CancellationToken ct)
    {
        var root = LocalPath.Plain(project.Folder);
        if ((!Directory.Exists(root) && !File.Exists(root)) || root.Length < 4 ||
            (runFolder + "\\").StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new VmException("INVALID_PROJECT");
        string output = LocalPath.Below(runFolder, "package.zip");
        Directory.CreateDirectory(runFolder);
        string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var packed = await WriteZip(project, root, temp, ct);
            ValidateArchive(temp, Path.Combine(runFolder, "validation"));
            File.Move(temp, output);
            return packed with { File = output };
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    static async Task<Package> WriteZip(Project project, string root, string output, CancellationToken ct)
    {
        int count = 0;
        long total = 0;
        bool found = string.IsNullOrEmpty(project.Application);
        using (var f = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(f, ZipArchiveMode.Create, true, Encoding.UTF8))
        {
            using var source = File.Exists(root) && IsZip(root) ? ZipFile.OpenRead(root) : null;
            if (source != null) ValidateEntries(source, Path.Combine(Path.GetDirectoryName(output)!, "validation"), true);
            var files = source != null ? source.Entries.Where(e => e.Name.Length != 0).Select(e => e.FullName.Replace('/', '\\'))
                : Directory.Exists(root) ? Walk(root, ct).Select(item => Path.GetRelativePath(root, item))
                : SingleExe(root);
            var entries = source?.Entries.Where(e => e.Name.Length != 0).ToDictionary(e => e.FullName.Replace('/', '\\'));
            foreach (var name in files)
            {
                ct.ThrowIfCancellationRequested();
                var entry = entries?[name];
                using var input = entry != null ? entry.Open() :
                    File.OpenRead(File.Exists(root) ? root : LocalPath.Below(root, name));
                long size = entry?.Length ?? input.Length;
                if (++count > FileLimit || size > Limit - total) throw new VmException("LIMIT");
                total += size;
                using var target = zip.CreateEntry(name.Replace('\\','/'), CompressionLevel.Fastest).Open();
                if (entry == null) await input.CopyToAsync(target, ct);
                else
                {
                    var buffer = new byte[65536];
                    int read;
                    while ((read = await input.ReadAsync(buffer, ct)) != 0)
                    {
                        if ((size -= read) < 0) throw new VmException("INVALID_ARCHIVE");
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (size != 0) throw new VmException("INVALID_ARCHIVE");
                }
                if (string.Equals(name, project.Application.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase)) found = true;
            }
        }
        if (count == 0 || !found) throw new VmException("ARTIFACT_MISSING");
        using var bytes = File.OpenRead(output);
        return new(output, count, Convert.ToHexString(await SHA256.HashDataAsync(bytes, ct)));
    }

    static bool IsZip(string path) => path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    static string[] SingleExe(string path)
    {
        CheckName(Path.GetFileName(path));
        if (!File.Exists(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new VmException("ARTIFACT_MISSING");
        return [Path.GetFileName(path)];
    }

    internal static string[] Applications(string source, CancellationToken ct)
    {
        string root = LocalPath.Plain(source);
        if (root.Length < 4) throw new VmException("INVALID_PATH");
        CheckName(Path.GetFileName(root));
        string[] files;
        if (Directory.Exists(root))
            files = Walk(root, ct).Take(FileLimit + 1).Select(f => Path.GetRelativePath(root, f)).ToArray();
        else if (File.Exists(root) && IsZip(root))
        {
            using var zip = ZipFile.OpenRead(root);
            ValidateEntries(zip, Path.Combine(Path.GetDirectoryName(root)!, "dk-check-" + Guid.NewGuid().ToString("N")), true);
            files = zip.Entries.Where(e => e.Name.Length > 0).Select(e => e.FullName.Replace('/', '\\')).ToArray();
        }
        else return SingleExe(root);
        if (files.Length > FileLimit) throw new VmException("LIMIT");
        return files.Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static void ValidateArchive(string archive, string destination)
    {
        using var zip = ZipFile.OpenRead(LocalPath.Plain(archive));
        ValidateEntries(zip, destination, false);
    }

    static void ValidateEntries(ZipArchive zip, string destination, bool allowDirectories)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        if (zip.Entries.Count is 0 or > FileLimit) throw new VmException("LIMIT");
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName;
            if (allowDirectories && entry.Name.Length == 0 && entry.Length == 0) name = name.TrimEnd('/', '\\');
            var path = LocalPath.Below(destination, name);
            foreach (var component in name.Split('/', '\\')) CheckName(component);
            if (!names.Add(path) || (entry.ExternalAttributes >> 16 & 0xF000) == 0xA000 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                entry.Length > Limit - total) throw new VmException("INVALID_ARCHIVE");
            total += entry.Length;
        }
    }
}
