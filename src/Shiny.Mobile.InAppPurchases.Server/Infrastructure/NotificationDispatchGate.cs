namespace Shiny.InAppPurchases.Server.Infrastructure;


/// <summary>
/// Serialises dispatches of the same notification id within this process.
/// </summary>
/// <remarks>
/// The de-duplicator is checked before the handlers run and marked only after they all succeed, so a store
/// redelivery that arrived while the first delivery was still in its handlers passed the check too and ran them a
/// second time. Holding the id for the length of a dispatch makes the second delivery wait, then see the mark.
/// Across instances it is still up to a shared <see cref="IPurchaseEventDeduplicator"/>.
/// </remarks>
sealed class NotificationDispatchGate
{
    readonly Dictionary<string, Entry> held = new(StringComparer.Ordinal);


    public async ValueTask<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        Entry entry;
        lock (this.held)
        {
            if (!this.held.TryGetValue(key, out entry!))
            {
                entry = new Entry();
                this.held[key] = entry;
            }
            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            this.Release(key, entry, signal: false);
            throw;
        }

        return new Lease(this, key, entry);
    }


    internal int HeldCount
    {
        get
        {
            lock (this.held)
                return this.held.Count;
        }
    }


    void Release(string key, Entry entry, bool signal)
    {
        if (signal)
            entry.Semaphore.Release();

        lock (this.held)
        {
            entry.References--;
            if (entry.References == 0)
            {
                this.held.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }


    sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int References;
    }


    sealed class Lease(NotificationDispatchGate gate, string key, Entry entry) : IDisposable
    {
        int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.disposed, 1) == 0)
                gate.Release(key, entry, signal: true);
        }
    }
}
