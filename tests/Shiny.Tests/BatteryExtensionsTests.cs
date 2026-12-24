using System;
using Shiny.Power;
using Xunit;

namespace Shiny.Tests;


public class BatteryExtensionsTests
{
    [Theory]
    [InlineData(BatteryState.Charging, true)]
    [InlineData(BatteryState.Full, true)]
    [InlineData(BatteryState.None, true)]
    [InlineData(BatteryState.NotCharging, true)] // on external power, holding at a charge limit
    [InlineData(BatteryState.Discharging, false)]
    [InlineData(BatteryState.Unknown, false)]
    public void IsPluggedIn(BatteryState state, bool expected)
        => Assert.Equal(expected, new FakeBattery(state).IsPluggedIn());


    class FakeBattery(BatteryState state) : IBattery
    {
        public event EventHandler? Changed { add { } remove { } }
        public BatteryState Status => state;
        public double Level => 0.5;
        public BatteryPowerSource PowerSource => BatteryPowerSource.Unknown;
        public EnergySaverStatus EnergySaverStatus => EnergySaverStatus.Unknown;
    }
}
