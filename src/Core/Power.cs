using System.Diagnostics;

namespace DK.Vm;

// The caller owns the VM lease. A power command is sent at most once, even on timeout.
public static class VmPower
{
    public static async Task<VmState> Observe(Profile p, bool mock, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (mock)
        {
            // Changing a demo profile can clear its cached state. Query the same simulated
            // backend as the connection check, rather than requiring a separate UI action.
            if (p.State.Power == Power.Unknown && p.State.Code == "NOT_CHECKED")
                p = p with { State = await Bridge.Check(p, true, ct) };
            return p.State.Power switch
            {
                Power.Stopped => Bridge.ToState("STOPPED") with { Os = p.State.Os },
                Power.Suspended => Bridge.ToState("SUSPENDED") with { Os = p.State.Os },
                Power.Running => p.State with { Checked = DateTimeOffset.Now, StartedHere = false,
                    Code = p.State.Tools == Link.Ready ? "TOOLS_READY" : "TOOLS_NOT_READY" },
                _ => p.State with { Checked = DateTimeOffset.Now, StartedHere = false }
            };
        }
        var result = await Bridge.Call(p, "observe", null, ct);
        var state = Bridge.ToState(result.Code) with { Os = p.State.Os };
        return result.Code == "TOOLS_NOT_READY" && result.Info is "running" or "installed"
            ? state with { Power = Power.Running, ToolsInstalled = result.Info == "installed" } : state;
    }

    public static Task<VmState> Change(Profile p, bool mock, string action, bool background, CancellationToken ct)
        => Change(p, mock, action, background, ct, false);

    internal static Task<VmState> StopAfter(Profile p, bool mock, Lease claim, CancellationToken ct)
    {
        if (!claim.StopAfter || claim.BootFrom <= 0 || claim.BootUntil < claim.BootFrom ||
            claim.BootUntil > DateTimeOffset.UtcNow.UtcTicks || claim.Expires <= DateTimeOffset.UtcNow)
            return Task.FromResult(p.State with { Code = "SESSION_UNKNOWN", StartedHere = false });
        return Change(p, mock, "stop", true, ct, false, claim.BootFrom, claim.BootUntil);
    }

    internal static async Task<VmState> Change(Profile p, bool mock, string action, bool background, CancellationToken ct,
        bool existingWorkstation, long autoFrom = 0, long autoUntil = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (action is not ("start" or "stop" or "suspend") || !mock && !p.FromCodex)
            return Bridge.ToState("UNSUPPORTED");
        var target = action switch { "start" => Power.Running, "stop" => Power.Stopped, _ => Power.Suspended };
        if (mock)
        {
            var current = await Observe(p, true, ct);
            if (action != "start" && current.Session == Link.Locked)
                return current with { Code = "SESSION_LOCKED" };
            if (action == "start" ? current.Power is not (Power.Stopped or Power.Suspended)
                                  : current.Power != Power.Running)
                return current with { Code = "INVALID_STAGE" };
            return new(target, target == Power.Running ? Link.Ready : Link.Unknown,
                Checked: DateTimeOffset.Now, Code: "OK", Os: current.Os)
                { StartedHere = action == "start" && current.Power == Power.Stopped };
        }

        // The bridge checks the actual target state again immediately before dispatch.
        var result = await Bridge.Call(p, "power", new { action, background, existingWorkstation, autoFrom, autoUntil }, ct);
        if (result.Code.StartsWith("BRIDGE_FAILED", StringComparison.Ordinal)) return Bridge.ToState("POWER_UNCERTAIN");
        if (result.Code != "OK") return Bridge.ToState(result.Code);
        var elapsed = Stopwatch.StartNew();
        try
        {
            do
            {
                var state = await Observe(p, false, ct);
                if (state.Power == target)
                    return state with { Code = "OK", StartedHere = action == "start" && result.Info == "STOPPED" };
                if (state.Code is "BUSY" or "CONFIG_MISMATCH" or "VMX_MISSING") break;
                await Task.Delay(1500, ct);
            } while (elapsed.Elapsed < TimeSpan.FromSeconds(60));
        }
        catch (Exception ex) when (ex is OperationCanceledException or VmException or IOException)
        {
            // A successful request without a matching observation must never invite an automatic retry.
        }
        return Bridge.ToState("POWER_UNCERTAIN");
    }

    public static Task<VmState> Prepare(Profile p, bool mock, bool autoStart, bool background, CancellationToken ct)
        => Prepare(p, mock, autoStart, background, ct, false);

    static bool WaitForDesktop(bool coldStart, VmState state) => coldStart && state is
        { Power: Power.Running, Tools: Link.Ready, Auth: Link.Unknown, Session: Link.Unknown };

    internal static async Task<VmState> Prepare(Profile p, bool mock, bool autoStart, bool background, CancellationToken ct,
        bool existingWorkstation)
    {
        var state = await Observe(p, mock, ct);
        bool started = false;
        bool coldStart = state.Power == Power.Stopped;
        if (state.Power is Power.Stopped or Power.Suspended)
        {
            if (!autoStart) return state;
            state = await Change(p, mock, "start", background, ct, existingWorkstation);
            if (state.Code != "OK") return state;
            // Resuming a suspended workspace never grants permission to shut it down at finish.
            started = coldStart && state.StartedHere;
        }
        if (state.Power != Power.Running) return state;
        var elapsed = Stopwatch.StartNew();
        while (!mock && state.Tools != Link.Ready && elapsed.Elapsed < TimeSpan.FromSeconds(90))
        {
            // After resume Workstation can keep reporting "installed" until a read-only guest query.
            // Give a cold boot its full grace period and never repeat a credentialed request.
            if (!coldStart && state.ToolsInstalled && elapsed.Elapsed >= TimeSpan.FromSeconds(6)) break;
            await Task.Delay(2000, ct);
            state = await Observe(p, false, ct);
            if (state.Power != Power.Running) return state with { StartedHere = started };
        }
        if (state.Tools != Link.Ready && !state.ToolsInstalled)
            return state with { Code = "TOOLS_NOT_READY", StartedHere = started };
        // Tools can start while Windows is still switching from LogonUI to Explorer.
        if (!mock && WaitForDesktop(coldStart, state))
        {
            await Task.Delay(TimeSpan.FromSeconds(18), ct);
            state = await Observe(p, false, ct);
            if (state.Power != Power.Running || state.Tools != Link.Ready) return state with { StartedHere = started };
        }
        // One authenticated check. Never loop over credentials or try to unlock the guest.
        var check = mock && p.State.Power == Power.Running ? p : p with { State = state };
        var ready = await Bridge.Check(check, mock, ct);
        return ready with { StartedHere = started };
    }
}
