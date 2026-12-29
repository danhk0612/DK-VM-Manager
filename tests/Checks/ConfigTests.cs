using System.Reflection;
using System.Text;
using System.Text.Json;
using DK.Vm;

internal static partial class Checks
{
    static void ConfigTests(string temp)
    {
        string root = Directory.CreateDirectory(Path.Combine(temp, "설정 검증 #1")).FullName;
        string exe = Path.Combine(root, "dkvm.exe");
        File.WriteAllText(exe, "fixture only");
        string data = Path.Combine(root, "앱 데이터");
        string home = Path.Combine(root, "모의 홈");
        var config = CodexConfig.User(exe, data, home);
        var project = CodexConfig.Project(exe, root, true, data);
        Assert(config.Target == Path.Combine(home, "config.toml") &&
            project.Target == Path.Combine(root, ".codex", "config.toml"), "사용자와 프로젝트 설정 위치 분리");
        Reject(() => CodexConfig.Project(exe, root, false, data), "NOT_ALLOWED");
        Reject(() => CodexConfig.User(exe, data, demo: true), "NOT_ALLOWED");
        Reject(() => CodexConfig.Snippet(Path.Combine(root, "other.exe")), "INVALID_PATH");
        Reject(() => CodexConfig.Snippet(exe, ["vm_unknown"]), "NOT_ALLOWED");
        string block = CodexConfig.Snippet(exe);
        Assert(block.Contains("[mcp_servers.dk_vm_manager]") && block.Contains("args = [\"--mcp\"]") &&
            block.Contains("enabled_tools = [\"vm_list\", \"vm_status\"]") && !block.Contains("--demo") &&
            CodexConfig.Snippet(exe, demo: true).Contains("[\"--mcp\", \"--demo\"]"), "도구 최소 허용과 모의 인수 구분");
        var add = config.Preview(ConfigAction.Register);
        Assert(add.CanApply && !add.Registered && !Directory.Exists(home) && !Directory.Exists(data), "미리보기는 파일을 만들지 않음");
        Reject(() => config.Apply(add, false), "CANCELLED");
        Reject(() => project.Apply(add, true), "NOT_ALLOWED");
        Assert(!Directory.Exists(home) && !Directory.Exists(data), "취소 시 원본과 백업 불변");
        config.Apply(add, true);
        Assert(File.ReadAllText(config.Target) == block + "\r\n" && !File.Exists(project.Target), "선택한 범위에만 새로 등록");
        Reject(() => config.Apply(add, true), "STALE");
        Assert(config.Preview(ConfigAction.Register) is { Registered: true, CanApply: false }, "같은 내용의 중복 등록 차단");
        config.Apply(config.Preview(ConfigAction.Restore), true);
        Assert(!File.Exists(config.Target), "파일 생성 전 상태로 복원");

        var all = CodexConfig.DevelopmentTools;
        string quick = CodexConfig.Snippet(exe, all);
        Assert(all.Distinct().Count() == 19 && CodexConfig.QuickTools.Count == 6 &&
            all.All(name => quick.Contains($"\"{name}\"")) && quick.Contains("tool_timeout_sec = 300") &&
            !block.Contains("tool_timeout_sec") && !CodexConfig.QuickTools.Any(name => block.Contains(name)),
            "개발 도구 19종과 부팅 대기 시간은 명시적인 개발 등록에만 포함");
        config.Apply(config.Preview(ConfigAction.Register), true);
        config.Apply(config.Preview(ConfigAction.Register, all), true);
        Assert(File.ReadAllText(config.Target) == quick + "\r\n", "사용자 설정에 간편 실행과 전원 도구 등록");
        config.Apply(config.Preview(ConfigAction.Restore), true);
        Assert(File.ReadAllText(config.Target) == block + "\r\n", "개발 등록 해제 시 기존 도구와 시간 설정 복원");
        config.Apply(config.Preview(ConfigAction.Remove), true);

        const string marker = "PRIVATE_FIXTURE_731";
        string original = "# 한글 주석\n[projects.'D:\\test #1']\ntrust_level = \"trusted\"\n" +
            "[mcp_servers.other]\ncommand = 'node'\nargs = [\"--x\", \"#1\"] # 그대로\n" +
            "[mcp_servers.other.env]\nSAMPLE = \"" + marker + "\"";
        Directory.CreateDirectory(Path.GetDirectoryName(project.Target)!);
        File.WriteAllText(project.Target, original, new UTF8Encoding(true));
        var bytes = File.ReadAllBytes(project.Target);
        var p = project.Preview(ConfigAction.Register);
        Assert(p.CanApply && !JsonSerializer.Serialize(p).Contains(marker), "미리보기에서 기존 다른 항목의 원문 미노출");
        File.AppendAllText(project.Target, "\n# 외부 변경");
        Reject(() => project.Apply(p, true), "STALE");
        Assert(File.ReadAllText(project.Target).EndsWith("# 외부 변경"), "검토 후 다른 편집 보존");
        File.WriteAllBytes(project.Target, bytes);
        project.Apply(project.Preview(ConfigAction.Register), true);
        var first = File.ReadAllBytes(project.Target);
        Assert(first.AsSpan().StartsWith(bytes) && File.ReadAllText(project.Target) == original + "\n" + block.ReplaceLineEndings("\n") + "\n",
            "기존 UTF-8 BOM, 주석, LF, 다른 서버와 값 유지");
        string[] tools = ["vm_acquire", "vm_renew", "vm_release", "vm_screenshot", "vm_screenshot"];
        var expanded = project.Preview(ConfigAction.Register, tools);
        Assert(expanded.CanApply && expanded.Registered && expanded.Diff.Contains("+ enabled_tools") &&
            expanded.Diff.Contains("- enabled_tools") && !expanded.Diff.Contains(marker), "허용 도구 변경 전후만 표시");
        project.Apply(expanded, true);
        Assert(File.ReadAllText(project.Target).EndsWith(CodexConfig.Snippet(exe, tools).ReplaceLineEndings("\n") + "\n"),
            "선택 도구 등록과 중복 제거");
        var reopened = CodexConfig.Project(exe, root, true, data);
        reopened.Apply(reopened.Preview(ConfigAction.Restore), true);
        Assert(first.SequenceEqual(File.ReadAllBytes(project.Target)), "재시작 뒤 직전 허용 도구 복원");
        var files = Directory.GetFiles(Path.Combine(data, "CodexBackups"), "*.dpapi");
        Assert(files.Length == 2 && files.All(f => File.ReadAllBytes(f).AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) < 0),
            "사용자와 프로젝트 백업 분리 및 원문 미노출");

        var remove = project.Preview(ConfigAction.Remove);
        bool busy = false;
        using (File.Open(project.Target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { project.Apply(remove, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { busy = true; }
        }
        Assert(busy && first.SequenceEqual(File.ReadAllBytes(project.Target)), "교체 실패 시 원본 보존");
        project.Apply(remove, true);
        Assert(bytes.SequenceEqual(File.ReadAllBytes(project.Target)), "등록 해제 후 원문 바이트 일치");
        project.Apply(project.Preview(ConfigAction.Restore), true);
        Assert(first.SequenceEqual(File.ReadAllBytes(project.Target)), "등록 해제 직전 상태 복원");
        File.AppendAllText(project.Target, "# 추가 기록");
        Assert(!project.Preview(ConfigAction.Restore).CanApply && !project.Preview(ConfigAction.Remove).CanApply &&
            !project.Preview(ConfigAction.Register, tools).CanApply, "등록 후 외부 변경을 자동 해제·복원·갱신으로 덮어쓰지 않음");

        foreach (string foreign in new[]
        {
            "[mcp_servers.dk_vm_manager]\ncommand = 'other'",
            "[ \"mcp_servers\" . 'dk_vm_manager' . env ]\nA = 'value'",
            "mcp_servers.dk_vm_manager.command = 'other'",
            "mcp_servers = { other = { command = 'other' } }",
            "[mcp_servers.other]\ncommand = 'D:\\dkvm.exe'",
            "[mcp_servers.\"dk_vm_\\u006danager\"]\ncommand = 'other'",
            "instructions = \"\"\"multi\nline\"\"\"",
            "a = 1\r\nb = 2\n"
        })
        {
            File.WriteAllText(config.Target, foreign);
            var manual = config.Preview(ConfigAction.Register);
            Assert(!manual.CanApply && !manual.Registered && manual.Diff == block && File.ReadAllText(config.Target) == foreign,
                "충돌·복잡한 TOML·혼합 줄바꿈은 안전한 예시만 제공");
        }
        File.WriteAllText(config.Target, block);
        Assert(config.Preview(ConfigAction.Remove) is { Registered: true, CanApply: false },
            "직접 등록한 서버는 인식하되 앱이 임의로 해제하지 않음");
        File.WriteAllBytes(config.Target, [0xff, 0xfe, 0x23, 0]);
        Assert(!config.Preview(ConfigAction.Register).CanApply, "지원하지 않는 인코딩 보존");
        File.WriteAllBytes(project.Target, first);
        foreach (string file in files) File.WriteAllText(file, "damaged fixture");
        Assert(!project.Preview(ConfigAction.Restore).CanApply && first.SequenceEqual(File.ReadAllBytes(project.Target)),
            "손상된 백업 자동 복원 차단");
        ConfigConcurrentSaves(root);
    }

    static void ConfigConcurrentSaves(string root)
    {
        // 스레드 타이밍에 의존하지 않고 최종 확인 직후와 복구 직전의 상태를 각각 만든다.
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var commit = typeof(CodexConfig).GetMethod("Commit", flags)!
            .CreateDelegate<Action<string, string, byte[]?, byte[]?>>();
        var undo = typeof(CodexConfig).GetMethod("UndoCommit", flags)!
            .CreateDelegate<Action<string, string, byte[]?>>();
        string dir = Directory.CreateDirectory(Path.Combine(root, "동시 저장")).FullName;
        string target = Path.Combine(dir, "config.toml");
        string staged = Path.Combine(dir, "dkvm.tmp");
        string editor = Path.Combine(dir, "editor.tmp");
        byte[] expected = "# 설정 1\r\n"u8.ToArray();
        byte[] external = "# 설정 2\r\n"u8.ToArray();
        byte[] latest = "# 설정 3\r\n"u8.ToArray();
        byte[] proposed = "# 앱 등록\r\n"u8.ToArray();
        foreach (byte[]? replacement in new byte[]?[] { proposed, null })
        {
            File.WriteAllBytes(target, expected);
            if (replacement != null) File.WriteAllBytes(staged, replacement);
            using var prior = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            File.WriteAllBytes(editor, external);
            File.Replace(editor, target, null);
            Reject(() => commit(target, staged, expected, replacement), "STALE");
            Assert(File.ReadAllBytes(target).SequenceEqual(external) && Directory.GetFiles(dir).Length == 1,
                replacement == null ? "삭제 직전 외부 저장본 복구" : "교체 직전 같은 길이의 외부 저장본 복구");
        }

        File.WriteAllBytes(staged, proposed);
        Reject(() => commit(target, staged, null, proposed), "STALE");
        Assert(File.ReadAllBytes(target).SequenceEqual(external), "신규 등록 직전 다른 편집기가 만든 설정 보존");

        File.WriteAllBytes(editor, latest);
        string displaced = Path.Combine(dir, "original.recovered");
        File.Replace(editor, target, displaced);
        undo(target, displaced, proposed);
        undo(target, displaced, null);
        Assert(File.ReadAllBytes(target).SequenceEqual(latest) && File.ReadAllBytes(displaced).SequenceEqual(external),
            "교체 또는 삭제 복구 중 재저장되면 두 편집본을 모두 보존");
    }
}
