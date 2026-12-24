using System;
using System.Reactive.Linq;
using System.Text;
using Android.Bluetooth;

namespace Shiny.BluetoothLE;


public partial class Peripheral : ICanPairPeripherals
{
    public IObservable<bool> PairingRequest(string? pin = null) => Observable.Create<bool>(ob =>
    {
        IDisposable? sub = null;

        if (this.PairingStatus == PairingState.Paired)
        {
            ob.Respond(true);
        }
        else
        {
            sub = this.manager
                .PeripheralIntents
                .Where(x => x.Peripheral.Uuid.Equals(this.Uuid, StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Intent)
                .Subscribe(intent =>
                {
                    switch (intent.Action)
                    {
                        case BluetoothDevice.ActionBondStateChanged:
                            var prev = (Bond)intent.GetIntExtra(BluetoothDevice.ExtraPreviousBondState, (int)Bond.None);
                            var current = (Bond)intent.GetIntExtra(BluetoothDevice.ExtraBondState, (int)Bond.None);

                            if (prev == Bond.Bonding || current == Bond.Bonded)
                            {
                                // it is done now
                                var bond = current == Bond.Bonded;
                                ob.Respond(bond);
                            }

                            break;

                        case BluetoothDevice.ActionPairingRequest:
                            if (!pin.IsEmpty())
                            {
                                var bytes = Encoding.UTF8.GetBytes(pin!);
                                if (!this.Native.SetPin(bytes))
                                    ob.OnError(new ArgumentException("Failed to set PIN"));
                            }
                            break;
                    }
                });

            // CreateBond returns false while a bond is already in progress - an encrypted read can make the OS start
            // pairing on its own - so wait for that one's BOND_STATE_CHANGED instead of failing
            var started = this.Native.CreateBond();
            if (!started && this.Native.BondState == Bond.Bonded)
            {
                // finished between the check above and now - no further broadcast is coming
                sub?.Dispose();
                sub = null;
                ob.Respond(true);
            }
            else if (!started && this.Native.BondState != Bond.Bonding)
            {
                // throwing out of Subscribe never returns the disposer below, so the intent subscription leaked
                sub?.Dispose();
                throw new InvalidOperationException("Could not create bond");
            }
        }
        return () => sub?.Dispose();
    });


    public PairingState PairingStatus => this.Native.BondState switch
    {
        Bond.Bonded => PairingState.Paired,
        _ => PairingState.NotPaired
    };
}