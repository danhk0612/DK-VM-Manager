using DK.Vm;

internal static partial class Checks
{
    static void Phase4()
    {
        var target = new GuestTarget(42, 7, 1, "fixture", 1920, 1080, 120);
        var frame = new GuestObservation(target, true, false, false, true, true, true);
        Reject(() => GuestSafety.Validate(GuestAction.Key, target, frame with { Locked = true }), "SESSION_LOCKED");
        Reject(() => GuestSafety.Validate(GuestAction.Menu, target, frame with { SecureDesktop = true }), "SESSION_LOCKED");
        Reject(() => GuestSafety.Validate(GuestAction.Key, target, frame with { Interactive = false }), "SESSION_UNKNOWN");
        Reject(() => GuestSafety.Validate(GuestAction.UnicodeText, target, frame with { HasFocus = false }), "TARGET_CHANGED");
        Reject(() => GuestSafety.Validate(GuestAction.Key, target, frame with { Foreground = false }), "TARGET_CHANGED");
        Reject(() => GuestSafety.Validate(GuestAction.KoreanIme, target, frame with { Target = target with { Window = 8 } }), "TARGET_CHANGED");
        Reject(() => GuestSafety.Validate(GuestAction.Click, target, frame with { Target = target with { Dpi = 96 } }, 10, 20), "TARGET_CHANGED");
        Reject(() => GuestSafety.Validate(GuestAction.Click, target, frame, 1920, 3), "INVALID_COORDINATE");
        Reject(() => GuestSafety.Validate(GuestAction.Click, target, frame, 25, 5), "UNSUPPORTED");
        Reject(() => GuestSafety.CheckSession(new(Session: Link.Locked)), "SESSION_LOCKED");
        Assert(new[] { "snapshots", "deploy", "launch", "collect", "screenshot", "inspect", "type", "key", "click" }
            .All(VMwareBackend.Enabled), "지정 게스트 실측 동작만 활성화");
        Assert(new[] { "start", "stop", "suspend", "cleanup" }.All(VMwareBackend.Enabled), "제한된 전원 동작과 시험 자료 정리 지원");
        Assert(new[] { "hard", "reset", "restore", "delete", "snapshot", "ime", "coordinates", "shell", "shortcut", "paste" }
            .All(a => !VMwareBackend.Enabled(a)), "검증하지 않은 실제 VM 동작과 임의 입력 차단");
        CheckGuestEnvelope();
    }

    static void CheckGuestEnvelope()
    {
        var field = typeof(Bridge).GetField("GuestUi", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        string source = ((Lazy<string>)field.GetValue(null)!).Value;
        var match = System.Text.RegularExpressions.Regex.Match(source, "FromBase64String\\('([A-Za-z0-9+/=]+)'\\)");
        using var bytes = new MemoryStream(Convert.FromBase64String(match.Groups[1].Value));
        using var unzip = new System.IO.Compression.GZipStream(bytes, System.IO.Compression.CompressionMode.Decompress);
        using var result = new MemoryStream();
        unzip.CopyTo(result);
        using var script = typeof(Bridge).Assembly.GetManifestResourceStream("GuestUi.ps1")!;
        using var expected = new MemoryStream();
        script.CopyTo(expected);
        Assert(expected.ToArray().AsSpan().SequenceEqual(result.ToArray()), "고정 UI 스크립트 압축 왕복 동일");
        // Typical arguments plus a full 128-character Korean test value, encoded separately from the fixed block.
        var job = new string('a', 320) + new string('한', 128);
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(job));
        int length = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(new string(' ', 130) + payload + source)).Length;
        Assert(length <= 15000, $"대화형 호출 인수 길이 / {length}자");
    }
}
