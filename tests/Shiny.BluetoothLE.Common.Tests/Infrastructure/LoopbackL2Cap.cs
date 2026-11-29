using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Shiny.BluetoothLE;

namespace Shiny.BluetoothLE.Common.Tests.Infrastructure;


/// <summary>
/// A pair of <see cref="L2CapChannel"/> objects wired back to back in memory, so the transfer
/// protocol can be exercised end to end without a radio.
/// </summary>
public sealed class LoopbackL2Cap : IDisposable
{
    readonly ReplaySubject<byte[]> toInitiator = new();
    readonly ReplaySubject<byte[]> toResponder = new();
    readonly int? fragmentSize;
    readonly int? bytesPerSecond;
    readonly CancellationTokenSource pumps = new();
    // one queue per direction - L2CAP is full duplex, so the receiver's frames never wait behind the sender's body
    readonly Channel<byte[]> queuedToInitiator = Channel.CreateUnbounded<byte[]>();
    readonly Channel<byte[]> queuedToResponder = Channel.CreateUnbounded<byte[]>();


    /// <param name="fragmentSize">
    /// When set, every write is delivered to the peer in chunks of this size - the real link
    /// fragments at the MTU, so the reader has to reassemble across chunk boundaries.
    /// </param>
    /// <param name="bytesPerSecond">
    /// When set, a write completes at once but its bytes reach the peer at this rate - the way CoreBluetooth's
    /// NSOutputStream accepts a write into its buffer long before the radio has sent it.
    /// </param>
    public LoopbackL2Cap(int? fragmentSize = null, int? bytesPerSecond = null)
    {
        this.fragmentSize = fragmentSize;
        this.bytesPerSecond = bytesPerSecond;
        if (bytesPerSecond != null)
        {
            _ = this.Pump(this.queuedToInitiator, this.toInitiator, this.pumps.Token);
            _ = this.Pump(this.queuedToResponder, this.toResponder, this.pumps.Token);
        }

        this.Initiator = new L2CapChannel(
            0x0080,
            "responder-peer",
            data => this.Send(this.toResponder, data),
            this.toInitiator
        );

        this.Responder = new L2CapChannel(
            0x0080,
            "initiator-peer",
            data => this.Send(this.toInitiator, data),
            this.toResponder
        );
    }


    /// <summary>The side that drives transfers (the central, in BLE terms).</summary>
    public L2CapChannel Initiator { get; }

    /// <summary>The side that serves transfers (the peripheral, in BLE terms).</summary>
    public L2CapChannel Responder { get; }

    /// <summary>Total bytes pushed across the link in both directions.</summary>
    public long BytesOnTheWire { get; private set; }


    /// <summary>Simulates the peer dropping the connection.</summary>
    public void CloseResponder() => this.toInitiator.OnCompleted();

    /// <summary>Simulates the initiator dropping the connection.</summary>
    public void CloseInitiator() => this.toResponder.OnCompleted();


    IObservable<Unit> Send(ISubject<byte[]> target, byte[] data) => Observable.Defer(() =>
    {
        this.BytesOnTheWire += data.Length;

        if (this.bytesPerSecond != null)
        {
            (target == this.toInitiator ? this.queuedToInitiator : this.queuedToResponder).Writer.TryWrite(data);
            return Observable.Return(Unit.Default);   // "written" - it is only queued
        }

        if (this.fragmentSize == null || data.Length <= this.fragmentSize.Value)
        {
            target.OnNext(data);
        }
        else
        {
            for (var i = 0; i < data.Length; i += this.fragmentSize.Value)
            {
                var len = Math.Min(this.fragmentSize.Value, data.Length - i);
                target.OnNext(data.AsSpan(i, len).ToArray());
            }
        }
        return Observable.Return(Unit.Default);
    });


    // delivers one direction's queued writes in order, one slice at a time, at bytesPerSecond
    async Task Pump(Channel<byte[]> queue, ISubject<byte[]> target, CancellationToken ct)
    {
        const int slice = 256;
        var delay = TimeSpan.FromSeconds((double)slice / this.bytesPerSecond!.Value);
        try
        {
            await foreach (var data in queue.Reader.ReadAllAsync(ct))
            {
                for (var i = 0; i < data.Length; i += slice)
                {
                    await Task.Delay(delay, ct);
                    target.OnNext(data.AsSpan(i, Math.Min(slice, data.Length - i)).ToArray());
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }


    public void Dispose()
    {
        this.pumps.Cancel();
        this.toInitiator.Dispose();
        this.toResponder.Dispose();
    }
}
