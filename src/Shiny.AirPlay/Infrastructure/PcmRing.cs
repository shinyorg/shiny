namespace Shiny.AirPlay.Infrastructure;


/// <summary>
/// A bounded byte ring for PCM between a writer (app or capture) and the pump thread.
/// </summary>
internal sealed class PcmRing
{
    readonly byte[] buffer;
    readonly object gate = new();
    int head;     // read position
    int count;
    TaskCompletionSource spaceAvailable = NewSignal();


    public PcmRing(int capacity) => this.buffer = new byte[capacity];

    public int Capacity => this.buffer.Length;

    public int Count
    {
        get { lock (this.gate) return this.count; }
    }


    /// <summary>Copies as much as fits. Returns the bytes taken.</summary>
    public int TryWrite(ReadOnlySpan<byte> data)
    {
        lock (this.gate)
        {
            var take = Math.Min(data.Length, this.buffer.Length - this.count);
            this.CopyIn(data[..take]);
            return take;
        }
    }


    /// <summary>Writes everything, discarding the oldest audio when full (live capture must never block).</summary>
    public void WriteOverwrite(ReadOnlySpan<byte> data)
    {
        lock (this.gate)
        {
            if (data.Length > this.buffer.Length)
                data = data[^this.buffer.Length..];

            var overflow = this.count + data.Length - this.buffer.Length;
            if (overflow > 0)
            {
                this.head = (this.head + overflow) % this.buffer.Length;
                this.count -= overflow;
            }
            this.CopyIn(data);
        }
    }


    /// <summary>Reads exactly destination.Length bytes if available. Returns false (reading nothing) otherwise.</summary>
    public bool TryReadExact(Span<byte> destination)
    {
        TaskCompletionSource? signal = null;
        lock (this.gate)
        {
            if (this.count < destination.Length)
                return false;

            var first = Math.Min(destination.Length, this.buffer.Length - this.head);
            this.buffer.AsSpan(this.head, first).CopyTo(destination);
            this.buffer.AsSpan(0, destination.Length - first).CopyTo(destination[first..]);
            this.head = (this.head + destination.Length) % this.buffer.Length;
            this.count -= destination.Length;

            signal = this.spaceAvailable;
            this.spaceAvailable = NewSignal();
        }
        signal.TrySetResult();
        return true;
    }


    /// <summary>Reads whatever is there (up to destination.Length) - used to drain a partial tail.</summary>
    public int ReadAvailable(Span<byte> destination)
    {
        TaskCompletionSource signal;
        int take;
        lock (this.gate)
        {
            take = Math.Min(destination.Length, this.count);
            var first = Math.Min(take, this.buffer.Length - this.head);
            this.buffer.AsSpan(this.head, first).CopyTo(destination);
            this.buffer.AsSpan(0, take - first).CopyTo(destination[first..]);
            this.head = (this.head + take) % this.buffer.Length;
            this.count -= take;
            signal = this.spaceAvailable;
            this.spaceAvailable = NewSignal();
        }
        signal.TrySetResult();
        return take;
    }


    public void Clear()
    {
        TaskCompletionSource signal;
        lock (this.gate)
        {
            this.head = 0;
            this.count = 0;
            signal = this.spaceAvailable;
            this.spaceAvailable = NewSignal();
        }
        signal.TrySetResult();
    }


    /// <summary>Completes when the reader next frees space (or the ring is cleared).</summary>
    public Task WaitForSpace(CancellationToken ct)
    {
        Task task;
        lock (this.gate)
        {
            if (this.count < this.buffer.Length)
                return Task.CompletedTask;

            task = this.spaceAvailable.Task;
        }
        return task.WaitAsync(ct);
    }


    void CopyIn(ReadOnlySpan<byte> data)
    {
        var tail = (this.head + this.count) % this.buffer.Length;
        var first = Math.Min(data.Length, this.buffer.Length - tail);
        data[..first].CopyTo(this.buffer.AsSpan(tail));
        data[first..].CopyTo(this.buffer);
        this.count += data.Length;
    }


    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
