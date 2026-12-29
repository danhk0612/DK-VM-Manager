using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace DK.Vm;

public enum Caller { Desktop, Cli, Mcp }
public sealed record Lease(string Id, string VmId, string Project, Caller Caller, DateTimeOffset Expires,
    string RunId, int ProcessId, long ProcessStart, bool Uncertain = false, string Stage = "diagnostic",
    bool Active = false)
{
    public Project? QuickProject { get; init; }
    public string? QuickSource { get; init; }
    public bool StopAfter { get; init; }
    public long BootFrom { get; init; }
    public long BootUntil { get; init; }
    public bool Failed { get; init; }
    public bool VerificationPending { get; init; }
}

public sealed class LeaseGuard : IDisposable
{
    readonly string path;
    readonly FileStream gate;
    public Lease? Current { get; private set; }

    static string LeasePath(Catalog db, Profile p)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LocalPath.Check(p.Vmx).ToUpperInvariant())));
        return Path.Combine(db.Root, "leases", key + ".json");
    }

    // Display only. Mutating operations must verify ownership under the exclusive lock.
    public static Lease? Peek(Catalog db, Profile p) => Disk.Read<Lease?>(LeasePath(db, p), null);

    public LeaseGuard(Catalog db, Profile p)
    {
        path = LeasePath(db, p);
        gate = Disk.Lock(path + ".lock");
        try { Current = Disk.Read<Lease?>(path, null); }
        catch { gate.Dispose(); throw; }
    }

    public static bool Alive(Lease lease)
    {
        try
        {
            using var owner = Process.GetProcessById(lease.ProcessId);
            return !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == lease.ProcessStart;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch { return true; }
    }

    public Lease Acquire(Profile p, string project, Caller caller)
    {
        if (Current is { } old)
        {
            if (old.Uncertain || old.Active) throw new VmException("REVIEW_REQUIRED");
            if (old.Expires > DateTimeOffset.UtcNow || Alive(old)) throw new VmException("BUSY");
            // The CLI exits between commands. A guest process it started may still be running.
            if (old.Stage == "requested") throw new VmException("REVIEW_REQUIRED");
        }
        using var process = Process.GetCurrentProcess();
        return Save(new Lease(Guid.NewGuid().ToString("N"), p.Id, project, caller,
            DateTimeOffset.UtcNow.AddMinutes(15), Guid.NewGuid().ToString("N"),
            process.Id, process.StartTime.ToUniversalTime().Ticks));
    }

    public Lease Verify(string vmId, string leaseId, Caller caller, bool ending = false)
    {
        if (Current is not { } l || l.VmId != vmId || l.Id != leaseId || l.Caller != caller)
            throw new VmException("NOT_ALLOWED");
        if (l.Active || l.Uncertain) throw new VmException("REVIEW_REQUIRED");
        if (!ending && l.Expires <= DateTimeOffset.UtcNow) throw new VmException("LEASE_EXPIRED");
        return l;
    }

    public Lease Save(Lease next)
    {
        Disk.Write(path, next);
        return Current = next;
    }

    public void End()
    {
        File.Delete(LocalPath.Plain(path));
        Current = null;
    }

    public void Recover(bool reviewed)
    {
        if (Current is not { } l) throw new VmException("NOT_FOUND");
        // A short-lived CLI process normally exits between commands. Its lease still belongs to the job.
        bool idleHere = l.Caller == Caller.Desktop && l.ProcessId == Environment.ProcessId && !l.Active && l.Uncertain;
        if (!reviewed || !idleHere && Alive(l) || l.Caller == Caller.Cli && l.Expires > DateTimeOffset.UtcNow)
            throw new VmException("BUSY");
        End();
    }

    public void Dispose() => gate.Dispose();
}
