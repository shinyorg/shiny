using System;
using System.Threading;
using Android.Content;
using Android.OS;

namespace Shiny.Power;


/// <summary>
/// <c>PowerManager.currentThermalStatus</c> and <c>addThermalStatusListener</c> (API 29+). Before API 29 the
/// state is <see cref="ThermalState.Unknown"/> and <see cref="Changed"/> never fires.
/// </summary>
public class ThermalMonitorImpl : IThermalMonitor
{
    readonly AndroidPlatform platform;
    ThermalListener? listener;
    PowerManager? listenerPower;
    int subscriberCount;

    public ThermalMonitorImpl(AndroidPlatform platform) => this.platform = platform;


    event EventHandler? changed;
    public event EventHandler? Changed
    {
        add
        {
            this.changed += value;
            if (Interlocked.Increment(ref this.subscriberCount) == 1)
                this.StartListening();
        }
        remove
        {
            this.changed -= value;
            if (Interlocked.Decrement(ref this.subscriberCount) == 0)
                this.StopListening();
        }
    }


    public ThermalState State
    {
        get
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(29))
                return ThermalState.Unknown;

            // never dispose a system service: Java.Interop hands every caller the same cached peer, so disposing it
            // here breaks the listener's PowerManager (and everyone else's)
            var pm = this.platform.GetSystemService<PowerManager>(Context.PowerService);
            return ThermalStateMapper.FromAndroidStatus((int)pm.CurrentThermalStatus);
        }
    }


    void StartListening()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            this.listener = new ThermalListener(() => this.changed?.Invoke(this, EventArgs.Empty));
            this.listenerPower = this.platform.GetSystemService<PowerManager>(Context.PowerService);
            this.listenerPower.AddThermalStatusListener(this.listener);
        }
    }


    void StopListening()
    {
        if (this.listener != null && this.listenerPower != null && OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            this.listenerPower.RemoveThermalStatusListener(this.listener);
            this.listenerPower = null; // shared system service peer - not ours to dispose
            this.listener.Dispose();
            this.listener = null;
        }
    }


    sealed class ThermalListener(Action onChange) : Java.Lang.Object, PowerManager.IOnThermalStatusChangedListener
    {
        public void OnThermalStatusChanged(ThermalStatus status) => onChange();
    }
}
