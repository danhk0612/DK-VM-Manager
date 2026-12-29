using System.Collections.Concurrent;

namespace DK.Vm;

// UI jobs wait locally. The persistent per-VM lease still arbitrates all processes.
public sealed class JobQueue(int capacity = 2)
{
    readonly SemaphoreSlim slots = new(capacity, capacity);
    readonly ConcurrentDictionary<string, SemaphoreSlim> perVm = new();
    int active, waiting;
    public int Active => Volatile.Read(ref active);
    public int Waiting => Volatile.Read(ref waiting);

    public async Task<T> Run<T>(string vmId, Func<CancellationToken, Task<T>> job, CancellationToken ct)
    {
        var lane = perVm.GetOrAdd(vmId, _ => new(1, 1));
        Interlocked.Increment(ref waiting);
        bool taken = false;
        try
        {
            await lane.WaitAsync(ct);
            taken = true;
            await slots.WaitAsync(ct);
        }
        catch
        {
            if (taken) lane.Release();
            throw;
        }
        finally { Interlocked.Decrement(ref waiting); }
        Interlocked.Increment(ref active);
        try { ct.ThrowIfCancellationRequested(); return await job(ct); }
        finally
        {
            Interlocked.Decrement(ref active);
            slots.Release();
            lane.Release();
        }
    }
}
