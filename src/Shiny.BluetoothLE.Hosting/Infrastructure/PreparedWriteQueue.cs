using System;
using System.Collections.Generic;
using System.Linq;

namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>
/// Collects the Prepare Write requests of a long (queued) write until the central executes or cancels them.
/// </summary>
/// <remarks>
/// A central writes a value longer than the MTU allows as a series of Prepare Write requests, each carrying part of
/// the value and its offset, then one Execute Write that applies or discards them all. Compiled on every target
/// framework so it is unit tested on net11.0. One queue is kept per connected central; it is not thread safe, the
/// caller locks.
/// </remarks>
sealed class PreparedWriteQueue<TTarget> where TTarget : class
{
    /// <summary>The longest value an attribute can have (Bluetooth Core spec, Vol 3 Part F, 3.2.9).</summary>
    public const int MaxAttributeLength = 512;

    readonly List<(TTarget Target, int Offset, byte[] Value)> parts = new();


    public bool IsEmpty => this.parts.Count == 0;


    /// <summary>
    /// Queues one part. Returns false - and queues nothing - when it would reach past the longest value an attribute
    /// can have, which the caller answers with an Invalid Offset or Invalid Attribute Value Length error.
    /// </summary>
    public bool Add(TTarget target, int offset, byte[] value)
    {
        if (offset < 0 || offset + value.Length > MaxAttributeLength)
            return false;

        this.parts.Add((target, offset, value));
        return true;
    }


    /// <summary>
    /// Empties the queue and returns one assembled write per target, in the order each target was first written. The
    /// value of each starts at the lowest offset written to that target.
    /// </summary>
    public IReadOnlyList<PreparedWrite<TTarget>> Drain()
    {
        var writes = this.parts
            .GroupBy(x => (object)x.Target, ReferenceEqualityComparer.Instance)
            .Select(group =>
            {
                var start = group.Min(x => x.Offset);
                var end = group.Max(x => x.Offset + x.Value.Length);
                var value = new byte[end - start];
                foreach (var part in group)
                    Buffer.BlockCopy(part.Value, 0, value, part.Offset - start, part.Value.Length);

                return new PreparedWrite<TTarget>((TTarget)group.Key!, start, value);
            })
            .ToList();

        this.parts.Clear();
        return writes;
    }


    public void Clear() => this.parts.Clear();
}


/// <summary>An assembled long write to one attribute.</summary>
sealed record PreparedWrite<TTarget>(TTarget Target, int Offset, byte[] Value);
