using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DK.Vm;

public enum ConfigAction { Register, Remove, Restore }

// 원문, 다른 서버의 설정, 백업 데이터는 UI에 전달하지 않는다.
public sealed class ConfigPreview
{
    internal CodexConfig Owner { get; }
    internal string[] Tools { get; }
    internal string Revision { get; }
    public string Target => Owner.Target;
    public ConfigAction Action { get; }
    public bool Registered { get; }
    public bool CanApply { get; }
    public string Reason { get; }
    public string Diff { get; }

    internal ConfigPreview(CodexConfig owner, ConfigAction action, string[] tools, string revision,
        bool registered, bool canApply, string reason, string diff) =>
        (Owner, Action, Tools, Revision, Registered, CanApply, Reason, Diff) =
        (owner, action, tools, revision, registered, canApply, reason, diff);
}

public sealed class CodexConfig
{
    const int Limit = 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    public static IReadOnlyList<string> QuickTools { get; } = Array.AsReadOnly<string>(
        ["vm_prepare", "vm_run", "vm_test", "vm_finish", "vm_power", "vm_session"]);
    public static IReadOnlyList<string> DevelopmentTools { get; } = Array.AsReadOnly<string>(
        ["vm_list", "vm_status", "vm_acquire", "vm_renew", "vm_release", "vm_screenshot", "vm_collect_logs",
         "vm_deploy", "vm_launch", "vm_inspect_ui", "vm_click", "vm_type", "vm_key", .. QuickTools]);
    readonly string exe, backup;
    readonly bool demo;
    readonly int? sampleSize;
    public string Target { get; }

    // Base는 앱 소유 블록을 제외한 원래 파일이다. null은 파일 자체가 없었음을 뜻한다.
    sealed record History(string File, string Command, bool Demo, byte[]? Base, string[]? Before, string[]? After);
    sealed record Edit(ConfigPreview View, History? Change = null, byte[]? OldBackup = null);

    CodexConfig(string command, string home, string? dataRoot, bool demo)
    {
        this.demo = demo;
        exe = Executable(command);
        if (demo && dataRoot == null) throw new VmException("NOT_ALLOWED");
        if (demo) sampleSize = new Catalog(dataRoot!, true).SampleSize;
        Target = LocalPath.Below(home, "config.toml");
        var id = Hash(Utf8.GetBytes(Target.ToUpperInvariant()));
        backup = LocalPath.Below(dataRoot ?? Data.AppRoot, $@"CodexBackups\{id}.dpapi");
    }

    public static CodexConfig User(string exe, string? dataRoot = null, string? home = null, bool demo = false)
    {
        if (demo && string.IsNullOrWhiteSpace(home)) throw new VmException("NOT_ALLOWED");
        home ??= Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        return new(exe, home, dataRoot, demo);
    }

    // 사용자가 신뢰한다고 확인한 폴더만 받는다. Codex 자체의 신뢰 정책은 바꾸지 않는다.
    public static CodexConfig Project(string exe, string folder, bool trusted, string? dataRoot = null, bool demo = false)
    {
        if (!trusted) throw new VmException("NOT_ALLOWED");
        folder = LocalPath.Plain(folder);
        if (!Directory.Exists(folder) || folder.Length <= 3) throw new VmException("INVALID_PROJECT");
        return new(exe, LocalPath.Below(folder, ".codex"), dataRoot, demo);
    }

    static string Executable(string path)
    {
        path = LocalPath.Plain(path);
        if (!Path.GetFileName(path).Equals("dkvm.exe", StringComparison.OrdinalIgnoreCase))
            throw new VmException("INVALID_PATH");
        return path;
    }

    static string[] Selection(IEnumerable<string>? tools)
    {
        var names = new HashSet<string>(tools ?? [], StringComparer.Ordinal) { "vm_list", "vm_status" };
        if (!names.IsSubsetOf(DevelopmentTools)) throw new VmException("NOT_ALLOWED");
        return DevelopmentTools.Where(names.Contains).ToArray();
    }

    public static string Snippet(string exe, IEnumerable<string>? tools = null, bool demo = false, int? sampleSize = null)
    {
        string path = Executable(exe).Replace(@"\", @"\\");
        if (sampleSize != null && (!demo || sampleSize is < 0 or > 500)) throw new VmException("BAD_REQUEST");
        string args = sampleSize != null ? $"[\"--mcp\", \"--demo\", \"{sampleSize}\"]"
            : demo ? "[\"--mcp\", \"--demo\"]" : "[\"--mcp\"]";
        var selected = Selection(tools);
        string block = string.Join(Environment.NewLine, "[mcp_servers.dk_vm_manager]", $"command = \"{path}\"",
            $"args = {args}", "enabled_tools = [\"" + string.Join("\", \"", selected) + "\"]");
        // Allow VM startup and Tools readiness to finish. Preserve older registrations byte for byte.
        return selected.Any(QuickTools.Contains) ? block + Environment.NewLine + "tool_timeout_sec = 300" : block;
    }

    static string Hash(byte[]? bytes) => bytes == null ? "-" : Convert.ToHexString(SHA256.HashData(bytes));

    static FileStream? Open(string path)
    {
        try { return new FileStream(LocalPath.Plain(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static byte[]? Read(string path, int max)
    {
        using var file = Open(path);
        if (file == null) return null;
        if (file.Length > max) throw new VmException("INVALID_DATA");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    static string Decode(byte[]? bytes) =>
        bytes == null ? "" : Utf8.GetString(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(3) : bytes);

    byte[]? Compose(byte[]? original, string[]? selection)
    {
        if (selection == null) return original;
        string text = Decode(original);
        string eol = text.Contains('\n') && !text.Contains("\r\n") ? "\n" : "\r\n";
        string separator = text.Length == 0 || text.EndsWith('\n') ? "" : eol;
        string block = Snippet(exe, selection, demo, sampleSize).ReplaceLineEndings(eol);
        return [.. original ?? [], .. Utf8.GetBytes(separator + block + eol)];
    }

    // 단일 행 표, 스칼라, 단순 배열에만 추가한다. 해석이 불명확한 문서는 직접 등록으로 남긴다.
    static bool CanAppend(string text, out bool named)
    {
        named = false;
        if (text.Contains('\uFEFF') || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) return false;
        string lines = text.Replace("\r\n", "\n");
        if (lines.Contains('\r') || text.Contains("\r\n") && lines.Count(c => c == '\n') != text.Count(c => c == '\r'))
            return false;
        bool safe = true;
        foreach (string line in lines.Split('\n'))
        {
            var shape = new StringBuilder();
            for (int i = 0; i < line.Length && line[i] != '#'; i++)
            {
                char quote = line[i];
                if (quote is not ('\'' or '"')) { shape.Append(quote); continue; }
                if (i + 2 < line.Length && line[i+1] == quote && line[i+2] == quote) return false;
                int start = ++i;
                while (i < line.Length && line[i] != quote)
                {
                    if (quote == '"' && line[i] == '\\' &&
                        (++i >= line.Length || !"btnfr\"\\".Contains(line[i]))) return false;
                    i++;
                }
                if (i == line.Length) return false;
                string value = line[start..i];
                if (value.Contains("dkvm.exe", StringComparison.OrdinalIgnoreCase)) safe = false;
                shape.Append(value is "mcp_servers" or "dk_vm_manager" ? value : "_");
            }

            string key = shape.ToString().Trim(' ', '\t');
            if (key.Length == 0) continue;
            if (key.StartsWith('[') && key.EndsWith(']'))
            {
                var parts = key[1..^1].Split('.', StringSplitOptions.TrimEntries);
                if (parts.Any(p => p.Length == 0 || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
                    return false;
                if (parts[0] != "mcp_servers") continue;
                if (parts.Length < 2) safe = false;
                else if (parts[1] == "dk_vm_manager") { named = true; safe = false; }
            }
            else if (key.StartsWith("mcp_servers", StringComparison.Ordinal) ||
                !Regex.IsMatch(key, @"^[\w.-]+[ \t]*=[ \t]*(?:[\w.+:-]+|\[[\w.,+:\- \t]*\])$", RegexOptions.NonBacktracking))
                safe = false;
        }
        return safe;
    }

    public ConfigPreview Preview(ConfigAction action, IEnumerable<string>? tools = null) =>
        Prepare(action, Selection(tools)).View;

    Edit Prepare(ConfigAction action, string[] tools)
    {
        bool registered = false;
        string sample = action == ConfigAction.Register ? Snippet(exe, tools, demo, sampleSize) : "";
        Edit Blocked(string reason) => new(new(this, action, tools, "", registered, false, reason, sample));
        try
        {
            byte[]? current = Read(Target, Limit);
            byte[]? saved = Read(backup, 2 * Limit);
            History? prior = null;
            if (saved != null)
            {
                var clear = Protect(saved, false);
                try { prior = JsonSerializer.Deserialize<History>(clear) ?? throw new VmException("INVALID_DATA"); }
                finally { CryptographicOperations.ZeroMemory(clear); }
                if (!LocalPath.Equal(prior.File, Target) || !LocalPath.Equal(prior.Command, exe) || prior.Demo != demo)
                    return Blocked("기존 백업과 대상 경로 또는 실행 모드가 다릅니다. 설정을 직접 확인하세요.");
                if (Hash(current) != Hash(Compose(prior.Base, prior.After))) prior = null;
            }
            byte[]? original = prior == null ? current : prior.Base;
            var before = prior?.After;
            registered = before != null;
            if (prior == null)
            {
                string text = Decode(current);
                if (!CanAppend(text, out bool named))
                {
                    // 이름만 같은 다른 서버를 이 앱의 정상 등록으로 표시하지 않는다.
                    string identity = string.Join("\n", Snippet(exe, null, demo, sampleSize).Split(Environment.NewLine).Take(3));
                    registered = named && ("\n" + text.ReplaceLineEndings("\n") + "\n").Contains("\n" + identity + "\n");
                    return Blocked(registered ? "등록된 서버를 확인했지만 앱의 직전 기록과 다릅니다. 직접 설정을 검토하세요." :
                        "기존 서버와 충돌하거나 자동 보존할 수 없는 형식입니다. 수동 설정 예시와 기존 항목을 대조하세요.");
                }
            }

            string[]? after;
            switch (action)
            {
                case ConfigAction.Register:
                    if (!File.Exists(exe)) return Blocked("dkvm.exe를 확인한 뒤 등록하세요.");
                    if (before != null && tools.SequenceEqual(before)) return Blocked("선택한 도구로 이미 등록되어 있습니다.");
                    after = tools;
                    break;
                case ConfigAction.Remove:
                    if (before == null) return Blocked("변경 없이 보존된 앱 등록 항목이 없습니다.");
                    after = null;
                    break;
                case ConfigAction.Restore:
                    if (prior == null) return Blocked("현재 파일과 일치하는 직전 백업이 없습니다.");
                    after = prior.Before;
                    if (after != null && !File.Exists(exe)) return Blocked("dkvm.exe를 확인한 뒤 복원하세요.");
                    break;
                default: throw new VmException("NOT_ALLOWED");
            }
            if (Compose(original, after)?.Length > Limit) return Blocked("설정이 커서 자동 적용할 수 없습니다.");
            string Changes(string sign, string[]? list) => list == null ? "" :
                string.Join(Environment.NewLine, Snippet(exe, list, demo, sampleSize).Split(Environment.NewLine).Select(x => sign + " " + x)) + Environment.NewLine;
            string diff = Changes("-", before) + Changes("+", after);
            string reason = after == null && original == null ? "앱이 새로 만든 설정 파일을 제거합니다." :
                "원본을 현재 Windows 사용자용으로 보호해 백업한 뒤 표시된 항목만 변경합니다.";
            var view = new ConfigPreview(this, action, tools, Hash(current) + Hash(saved), registered, true, reason, diff);
            return new(view, new(Target, exe, demo, original, before, after), saved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException
            or VmException { Code: "INVALID_DATA" })
        {
            return Blocked("설정이나 백업을 안전하게 읽을 수 없습니다. 파일 형식과 접근 권한을 확인하세요.");
        }
    }

    public void Apply(ConfigPreview preview, bool confirmed)
    {
        if (!confirmed) throw new VmException("CANCELLED");
        if (preview.Owner != this || !preview.CanApply) throw new VmException("NOT_ALLOWED");
        using var gate = Disk.Lock(backup + ".lock");
        var edit = Prepare(preview.Action, preview.Tools);
        if (edit.Change is not { } change || edit.View.Revision != preview.Revision) throw new VmException("STALE");
        var original = Compose(change.Base, change.Before);
        var modified = Compose(change.Base, change.After);
        var saved = Protect(JsonSerializer.SerializeToUtf8Bytes(change), true);
        Replace(backup, edit.OldBackup, saved);
        try { Replace(Target, original, modified); }
        catch
        {
            Replace(backup, saved, edit.OldBackup);
            throw;
        }
    }

    static void Replace(string path, byte[]? expected, byte[]? replacement)
    {
        LocalPath.Plain(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        bool created = false;
        try
        {
            if (replacement != null)
            {
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                output.Write(replacement);
                output.Flush(true);
            }
            using var current = Open(path);
            if (!Matches(current, expected)) throw new VmException("STALE");
            Commit(path, temp, expected, replacement);
            created = false;
        }
        finally { if (created) File.Delete(temp); }
    }

    static bool Matches(FileStream? file, byte[]? expected) => file == null ? expected == null :
        expected != null && file.Length == expected.Length &&
        SHA256.HashData(file).AsSpan().SequenceEqual(SHA256.HashData(expected));

    // 열린 핸들을 검사한 직후에도 다른 편집기가 같은 경로에 새 파일을 놓을 수 있다.
    // 실제로 밀려난 파일이 미리 본 원본과 일치할 때만 폐기한다.
    static void Commit(string path, string temp, byte[]? expected, byte[]? replacement)
    {
        if (expected == null)
        {
            if (replacement == null) return;
            try { File.Move(temp, path); }
            catch (IOException) when (File.Exists(path)) { throw new VmException("STALE"); }
            return;
        }

        string displaced = temp + ".recovered";
        try
        {
            if (replacement == null) File.Move(path, displaced);
            else File.Replace(temp, path, displaced);
        }
        catch
        {
            if (File.Exists(displaced)) ReturnIfMissing(displaced, path);
            throw;
        }
        try
        {
            using var actual = Open(displaced);
            if (!Matches(actual, expected)) throw new VmException("STALE");
            File.Delete(displaced);
        }
        catch
        {
            UndoCommit(path, displaced, replacement);
            throw;
        }
    }

    static void UndoCommit(string path, string displaced, byte[]? replacement)
    {
        if (replacement == null) { ReturnIfMissing(displaced, path); return; }
        using var current = Open(path);
        if (!Matches(current, replacement)) return;

        // 복구 중에도 다른 저장이 끼어들 수 있으므로 이름을 옮긴 뒤 다시 확인한다.
        string candidate = displaced + ".new";
        File.Move(path, candidate);
        string restore = candidate;
        try
        {
            using var actual = Open(candidate);
            if (!Matches(actual, replacement)) return;
            File.Delete(candidate);
            restore = displaced;
        }
        finally { ReturnIfMissing(restore, path); }
    }

    static void ReturnIfMissing(string source, string path)
    {
        // 더 최근에 저장된 파일이 있으면 덮어쓰지 않고 앞선 편집본도 그 옆에 남긴다.
        try { File.Move(source, path); }
        catch (IOException) when (File.Exists(path)) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Length; public nint Data; }

    [DllImport("crypt32.dll")]
    static extern bool CryptProtectData(ref Blob data, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out Blob result);

    [DllImport("crypt32.dll")]
    static extern bool CryptUnprotectData(ref Blob data, nint description, nint entropy, nint reserved,
        nint prompt, int flags, out Blob result);

    [DllImport("kernel32.dll")]
    static extern nint LocalFree(nint data);

    static byte[] Protect(byte[] input, bool encrypt)
    {
        const int NoUi = 1;
        var pin = GCHandle.Alloc(input, GCHandleType.Pinned);
        Blob result = default;
        try
        {
            Blob data = new() { Length = input.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = encrypt ? CryptProtectData(ref data, 0, 0, 0, 0, NoUi, out result)
                : CryptUnprotectData(ref data, 0, 0, 0, 0, NoUi, out result);
            if (!ok) throw new VmException("INVALID_DATA");
            byte[] output = new byte[result.Length];
            Marshal.Copy(result.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            pin.Free();
            if (encrypt) CryptographicOperations.ZeroMemory(input);
            if (result.Data != 0)
            {
                if (!encrypt) Marshal.Copy(new byte[result.Length], 0, result.Data, result.Length);
                LocalFree(result.Data);
            }
        }
    }
}
