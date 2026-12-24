using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// Hands items to an async handler one at a time, in the order they were enqueued, without blocking the caller.
/// At most <see cref="Capacity"/> items wait behind the one being handled: when a handler is slower than items
/// arrive, the oldest waiting item is dropped (and reported to <c>onDropped</c>) so the backlog - and the age of
/// what is delivered - stays bounded.
/// </summary>
sealed class BoundedSerialQueue<T>
{
    readonly object sync = new();
    readonly Queue<T> pending = new();
    readonly Func<T, Task> handler;
    readonly Action<Exception>? onError;
    readonly Action<T>? onDropped;
    bool running;


    public BoundedSerialQueue(Func<T, Task> handler, int capacity, Action<Exception>? onError = null, Action<T>? onDropped = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        this.handler = handler;
        this.Capacity = capacity;
        this.onError = onError;
        this.onDropped = onDropped;
    }


    public int Capacity { get; }


    /// <summary>Items waiting behind the one being handled</summary>
    public int PendingCount
    {
        get { lock (this.sync) return this.pending.Count; }
    }


    public void Enqueue(T item)
    {
        var start = false;
        var hasDropped = false;
        T dropped = default!;

        lock (this.sync)
        {
            if (this.pending.Count >= this.Capacity)
            {
                dropped = this.pending.Dequeue();
                hasDropped = true;
            }
            this.pending.Enqueue(item);

            if (!this.running)
            {
                this.running = true;
                start = true;
            }
        }

        if (hasDropped)
            Report(() => this.onDropped?.Invoke(dropped));

        if (start)
            _ = Task.Run(this.Drain);
    }


    async Task Drain()
    {
        while (true)
        {
            T item;
            lock (this.sync)
            {
                if (this.pending.Count == 0)
                {
                    this.running = false;
                    return;
                }
                item = this.pending.Dequeue();
            }

            try
            {
                await this.handler(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Report(() => this.onError?.Invoke(ex));
            }
        }
    }


    static void Report(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // a failing logger must not stop the queue
        }
    }
}
