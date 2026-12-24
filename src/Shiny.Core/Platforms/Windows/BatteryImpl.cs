using System;
using System.Threading;
using Shiny.Power;
using Windows.Devices.Power;
using Windows.Foundation;
using Windows.System.Power;

namespace Shiny.Power;


public class BatteryImpl : IBattery
{
    // the same instance for add and remove: AggregateBattery may hand back a new object per read, and an event token
    // only removes the handler from the object it was added to
    Battery? aggregate;
    TypedEventHandler<Battery, object>? handler;
    EventHandler<object>? powerHandler;
    int subscriberCount;


    event EventHandler? changed;
    public event EventHandler? Changed
    {
        add
        {
            this.changed += value;
            if (Interlocked.Increment(ref this.subscriberCount) == 1)
            {
                this.handler = (_, _) => this.changed?.Invoke(this, EventArgs.Empty);
                this.aggregate = Battery.AggregateBattery;
                this.aggregate.ReportUpdated += this.handler;

                this.powerHandler = (_, _) => this.changed?.Invoke(this, EventArgs.Empty);
                PowerManager.PowerSupplyStatusChanged += this.powerHandler;
                PowerManager.EnergySaverStatusChanged += this.powerHandler;
            }
        }
        remove
        {
            this.changed -= value;
            if (Interlocked.Decrement(ref this.subscriberCount) == 0 && this.handler != null)
            {
                if (this.aggregate != null)
                    this.aggregate.ReportUpdated -= this.handler;

                this.aggregate = null;
                this.handler = null;

                PowerManager.PowerSupplyStatusChanged -= this.powerHandler;
                PowerManager.EnergySaverStatusChanged -= this.powerHandler;
                this.powerHandler = null;
            }
        }
    }


    public BatteryState Status
    {
        get
        {
            var report = Battery.AggregateBattery.GetReport();
            return report.Status switch
            {
                BatteryStatus.Charging => BatteryState.Charging,
                BatteryStatus.Discharging => BatteryState.Discharging,

                // on external power and not charging - full, or holding below it (a charge limit)
                BatteryStatus.Idle => GetLevel(report) >= 0.99 ? BatteryState.Full : BatteryState.NotCharging,
                BatteryStatus.NotPresent => BatteryState.None,
                _ => BatteryState.Unknown
            };
        }
    }


    // 0.0 - 1.0 like every other platform; a machine without a battery reports 1.0 (as macOS and Linux do)
    public double Level => GetLevel(Battery.AggregateBattery.GetReport());


    static double GetLevel(BatteryReport report)
    {
        var remain = report.RemainingCapacityInMilliwattHours;
        var full = report.FullChargeCapacityInMilliwattHours;

        if (remain == null || full == null || full.Value <= 0)
            return 1.0;

        return Math.Clamp(remain.Value / (double)full.Value, 0.0, 1.0);
    }


    // Windows does not say whether mains power arrives over AC or USB-C
    public BatteryPowerSource PowerSource => PowerManager.PowerSupplyStatus switch
    {
        PowerSupplyStatus.NotPresent => BatteryPowerSource.Battery,
        PowerSupplyStatus.Adequate or PowerSupplyStatus.Inadequate => BatteryPowerSource.AC,
        _ => BatteryPowerSource.Unknown
    };


    public EnergySaverStatus EnergySaverStatus => PowerManager.EnergySaverStatus switch
    {
        global::Windows.System.Power.EnergySaverStatus.On => EnergySaverStatus.On,
        global::Windows.System.Power.EnergySaverStatus.Off or global::Windows.System.Power.EnergySaverStatus.Disabled => EnergySaverStatus.Off,
        _ => EnergySaverStatus.Unknown
    };
}
