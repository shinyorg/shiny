using System;
using System.Collections.Generic;

namespace Shiny.BluetoothLE.Hosting.Infrastructure;


/// <summary>
/// Splits one CoreBluetooth batch of write requests into the writes the handlers see.
/// </summary>
/// <remarks>
/// CoreBluetooth hands a batch to one <c>didReceiveWriteRequests</c>: the parts of a long (queued) write, writes to
/// several characteristics, or several write-without-response packets to the same characteristic, all at offset 0.
/// Only a request that carries on exactly where the previous write to that characteristic ended is a further part of
/// the same long write and is joined to it; anything else - a repeat at offset 0, a gap, an overlap - is a write of
/// its own, delivered in the order it arrived. Merging every request for a characteristic by offset overlaid
/// write-without-response packets on each other and lost all but the last. Compiled on every target framework so it
/// is unit tested on net11.0.
/// </remarks>
static class WriteBatch
{
    /// <summary>
    /// Returns the writes in arrival order, or null - when a request reaches past the longest value an attribute can
    /// have - for the caller to refuse the whole batch.
    /// </summary>
    public static IReadOnlyList<PreparedWrite<TTarget>>? Assemble<TTarget>(IEnumerable<(TTarget Target, int Offset, byte[] Value)> requests)
        where TTarget : class
    {
        var writes = new List<Builder<TTarget>>();
        var lastByTarget = new Dictionary<object, Builder<TTarget>>(ReferenceEqualityComparer.Instance);

        foreach (var (target, offset, value) in requests)
        {
            if (offset < 0)
                return null;

            var joins = offset > 0
                && lastByTarget.TryGetValue(target, out var last)
                && last.End == offset;

            if (joins)
            {
                var current = lastByTarget[target];
                if (current.End + value.Length > PreparedWriteQueue<TTarget>.MaxAttributeLength)
                    return null;

                current.Append(value);
            }
            else
            {
                if (offset + value.Length > PreparedWriteQueue<TTarget>.MaxAttributeLength)
                    return null;

                var write = new Builder<TTarget>(target, offset);
                write.Append(value);
                writes.Add(write);
                lastByTarget[target] = write;
            }
        }

        return writes.ConvertAll(x => x.Build());
    }


    sealed class Builder<TTarget>(TTarget target, int offset) where TTarget : class
    {
        readonly List<byte[]> parts = new();
        int length;

        public int End => offset + this.length;


        public void Append(byte[] value)
        {
            this.parts.Add(value);
            this.length += value.Length;
        }


        public PreparedWrite<TTarget> Build()
        {
            var value = new byte[this.length];
            var position = 0;
            foreach (var part in this.parts)
            {
                Buffer.BlockCopy(part, 0, value, position, part.Length);
                position += part.Length;
            }
            return new PreparedWrite<TTarget>(target, offset, value);
        }
    }
}
