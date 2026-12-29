namespace DK.Vm;

public enum GuestAction { Inspect, Menu, Click, Key, UnicodeText, KoreanIme }

// All coordinates and identifiers below are guest observations. No host input API is used.
public sealed record GuestTarget(int ProcessId, long Window, int SessionId, string Document,
    int Width, int Height, int Dpi);
public sealed record GuestObservation(GuestTarget Target, bool Interactive, bool Locked,
    bool SecureDesktop, bool Foreground, bool HasFocus, bool ElementMatches);

public static class GuestSafety
{
    public static void CheckSession(VmState state)
    {
        if (state.Session == Link.Locked) throw new VmException("SESSION_LOCKED");
        if (state.Power != Power.Running || state.Tools != Link.Ready ||
            state.Auth != Link.Ready || state.Session != Link.Ready)
            throw new VmException("SESSION_UNKNOWN");
    }

    public static void Validate(GuestAction action, GuestTarget expected, GuestObservation observed,
        int? x = null, int? y = null)
    {
        if (observed.Locked || observed.SecureDesktop) throw new VmException("SESSION_LOCKED");
        if (!observed.Interactive || expected.SessionId <= 0 || expected.SessionId != observed.Target.SessionId)
            throw new VmException("SESSION_UNKNOWN");
        if (expected.ProcessId <= 0 || expected.Window == 0 || string.IsNullOrWhiteSpace(expected.Document) ||
            expected != observed.Target || !observed.Foreground || !observed.HasFocus || !observed.ElementMatches)
            throw new VmException("TARGET_CHANGED");
        if (action == GuestAction.Click && (x is null or < 0 || y is null or < 0 ||
            x >= expected.Width || y >= expected.Height || expected.Dpi <= 0))
            throw new VmException("INVALID_COORDINATE");

        // A raw coordinate click, menu key sequence, or IME driver is not exposed as a product tool.
        // vm_click uses a verified button's InvokePattern, never these coordinates.
        string? operation = action switch
        {
            GuestAction.Inspect => "inspect", GuestAction.Key => "key", GuestAction.UnicodeText => "type",
            _ => null
        };
        if (operation == null || !VMwareBackend.Enabled(operation)) throw new VmException("UNSUPPORTED");
    }
}
