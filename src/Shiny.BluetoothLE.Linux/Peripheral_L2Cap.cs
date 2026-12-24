using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Threading.Tasks;
using Shiny.BluetoothLE.Bluez;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


public partial class Peripheral : ICanL2Cap
{
    public IObservable<L2CapChannel> OpenL2CapChannel(ushort psm, bool secure) => Observable.Create<L2CapChannel>(ob =>
    {
        // cts only covers the connect: the subscription is disposed as soon as the channel is delivered (OnCompleted),
        // so tying the receive pump to it ended every channel right after its first frame. The channel's own
        // lifetime is channelCts, cancelled by the channel's dispose.
        var cts = new CancellationTokenSource();
        var gate = new object();
        var disposed = false;
        var handedOff = false;
        L2CapSocket.L2CapHandle? handle = null;

        _ = Task.Run(async () =>
        {
            try
            {
                var bdAddr = await this.device.GetAddressAsync(cts.Token).ConfigureAwait(false);
                var addrTypeStr = await this.device.GetAddressTypeAsync(cts.Token).ConfigureAwait(false);
                var addrType = addrTypeStr == "random" ? L2CapSocket.BDADDR_LE_RANDOM : L2CapSocket.BDADDR_LE_PUBLIC;

                // the blocking connect can't be cancelled - if the subscriber left meanwhile, close what it produced
                handle = L2CapSocket.Connect(bdAddr, addrType, psm, secure);
                var local = handle;
                lock (gate)
                {
                    if (!disposed)
                        handedOff = true;
                }
                if (!handedOff)
                {
                    local.Dispose();
                    return;
                }

                var channelCts = new CancellationTokenSource();
                var rxSubj = new Subject<byte[]>();

                // Pump receive on a dedicated thread — kernel read() blocks.
                _ = Task.Run(() =>
                {
                    try
                    {
                        while (!channelCts.IsCancellationRequested)
                        {
                            var frame = local.Receive();
                            if (frame == null) break;
                            rxSubj.OnNext(frame);
                        }
                        rxSubj.OnCompleted();
                    }
                    catch (Exception ex)
                    {
                        // a read cut short by the channel's own dispose is the end of the stream, not a failure
                        if (channelCts.IsCancellationRequested)
                            rxSubj.OnCompleted();
                        else
                            rxSubj.OnError(ex);
                    }
                });

                ob.OnNext(new L2CapChannel(
                    psm,
                    bdAddr,
                    data => ObservableTask.FromAsync(ct => local.SendAsync(data, ct)),
                    rxSubj,
                    () =>
                    {
                        channelCts.Cancel();
                        local.Dispose();
                    }
                ));
                ob.OnCompleted();
            }
            catch (Exception ex)
            {
                if (!handedOff)
                    handle?.Dispose();

                if (!cts.IsCancellationRequested)
                    ob.OnError(ex);
            }
        }, cts.Token);

        return () =>
        {
            // Before delivery this cancels the connect (and the task closes any socket it still gets); after
            // delivery the channel's OnDispose owns the handle and the pump
            bool cancel;
            lock (gate)
            {
                disposed = true;
                cancel = !handedOff;
            }
            if (cancel)
                cts.Cancel();
        };
    });
}
