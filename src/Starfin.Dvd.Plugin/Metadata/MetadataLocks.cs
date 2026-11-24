namespace Starfin.Dvd.Plugin.Metadata;

/// <summary>Serializes one title's matching while allowing unrelated titles to proceed.</summary>
internal sealed class MetadataLocks
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    public async Task<IDisposable> AcquireAsync(Guid id, CancellationToken token)
    {
        Entry entry;
        lock (gate)
        {
            if (!entries.TryGetValue(id, out entry!)) entries[id] = entry = new();
            entry.Users++;
        }
        try { await entry.Semaphore.WaitAsync(token).ConfigureAwait(false); }
        catch { Release(id, entry, acquired: false); throw; }
        return new Lease(this, id, entry);
    }
    private void Release(Guid id, Entry entry, bool acquired)
    {
        lock (gate)
        {
            if (acquired) entry.Semaphore.Release();
            if (--entry.Users == 0) { entries.Remove(id); entry.Semaphore.Dispose(); }
        }
    }
    private sealed class Entry { public readonly SemaphoreSlim Semaphore = new(1); public int Users; }
    private sealed class Lease(MetadataLocks owner, Guid id, Entry entry) : IDisposable
    {
        private int disposed;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(id, entry, true); }
    }
}
