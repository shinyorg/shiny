using System;
using System.Threading;
using Foundation;

namespace Shiny.Power;


/// <summary>
/// <c>NSProcessInfo.thermalState</c>, with <c>NSProcessInfoThermalStateDidChangeNotification</c> observed while
/// something is subscribed to <see cref="Changed"/>.
/// </summary>
public class ThermalMonitorImpl : IThermalMonitor
{
    IDisposable? observer;
    int subscriberCount;


    event EventHandler? changed;
    public event EventHandler? Changed
    {
        add
        {
            this.changed += value;
            if (Interlocked.Increment(ref this.subscriberCount) == 1)
                this.observer = NSProcessInfo.Notifications.ObserveThermalStateDidChange((_, _) => this.changed?.Invoke(this, EventArgs.Empty));
        }
        remove
        {
            this.changed -= value;
            if (Interlocked.Decrement(ref this.subscriberCount) == 0)
            {
                this.observer?.Dispose();
                this.observer = null;
            }
        }
    }


    public ThermalState State => ThermalStateMapper.FromAppleState((long)NSProcessInfo.ProcessInfo.ThermalState);
}
