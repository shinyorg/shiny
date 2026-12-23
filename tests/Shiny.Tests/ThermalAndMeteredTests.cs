using System;
using Microsoft.Extensions.DependencyInjection;
using Shiny.Net;
using Shiny.Power;
using Xunit;

namespace Shiny.Tests;


public class ThermalStateTests
{
    [Theory]
    [InlineData(0, ThermalState.Nominal)]   // THERMAL_STATUS_NONE
    [InlineData(1, ThermalState.Fair)]      // LIGHT
    [InlineData(2, ThermalState.Serious)]   // MODERATE
    [InlineData(3, ThermalState.Serious)]   // SEVERE
    [InlineData(4, ThermalState.Critical)]  // CRITICAL
    [InlineData(5, ThermalState.Critical)]  // EMERGENCY
    [InlineData(6, ThermalState.Critical)]  // SHUTDOWN
    [InlineData(-1, ThermalState.Unknown)]
    public void Android_status_maps_to_four_levels(int status, ThermalState expected)
        => Assert.Equal(expected, ThermalStateMapper.FromAndroidStatus(status));


    [Theory]
    [InlineData(0L, ThermalState.Nominal)]
    [InlineData(1L, ThermalState.Fair)]
    [InlineData(2L, ThermalState.Serious)]
    [InlineData(3L, ThermalState.Critical)]
    [InlineData(4L, ThermalState.Unknown)]
    public void Apple_state_maps_one_to_one(long state, ThermalState expected)
        => Assert.Equal(expected, ThermalStateMapper.FromAppleState(state));


    [Theory]
    [InlineData(ThermalState.Unknown, false)]
    [InlineData(ThermalState.Nominal, false)]
    [InlineData(ThermalState.Fair, false)]
    [InlineData(ThermalState.Serious, true)]
    [InlineData(ThermalState.Critical, true)]
    public void Throttled_from_serious_up(ThermalState state, bool expected)
    {
        Assert.Equal(expected, state.IsThrottled());
        Assert.Equal(expected, new FakeThermal(state).IsThrottled());
    }


    [Fact]
    public void AddThermalMonitor_reports_unknown_on_plain_dotnet()
    {
        using var sp = new ServiceCollection().AddThermalMonitor().BuildServiceProvider();
        var monitor = sp.GetRequiredService<IThermalMonitor>();
        Assert.Equal(ThermalState.Unknown, monitor.State);

        // subscribing to a monitor that never fires must still be safe
        EventHandler handler = (_, _) => { };
        monitor.Changed += handler;
        monitor.Changed -= handler;
    }


    [Fact]
    public void AddThermalMonitor_keeps_an_earlier_registration()
    {
        var mine = new FakeThermal(ThermalState.Serious);
        using var sp = new ServiceCollection()
            .AddSingleton<IThermalMonitor>(mine)
            .AddThermalMonitor()
            .BuildServiceProvider();

        Assert.Same(mine, sp.GetRequiredService<IThermalMonitor>());
    }


    sealed class FakeThermal(ThermalState state) : IThermalMonitor
    {
        public event EventHandler? Changed { add { } remove { } }
        public ThermalState State => state;
    }
}


public class MeteredConnectivityTests
{
    // written before IsMetered existed - gets the default interface member
    sealed class LegacyConnectivity(NetworkAccess access, ConnectionTypes types) : IConnectivity
    {
        public event EventHandler? Changed { add { } remove { } }
        public ConnectionTypes ConnectionTypes => types;
        public NetworkAccess Access => access;
    }


    sealed class Connectivity(NetworkAccess access, ConnectionTypes types, bool metered) : IConnectivity
    {
        public event EventHandler? Changed { add { } remove { } }
        public ConnectionTypes ConnectionTypes => types;
        public NetworkAccess Access => access;
        public bool IsMetered => metered;
    }


    [Theory]
    [InlineData(ConnectionTypes.Wifi, false)]
    [InlineData(ConnectionTypes.Wired, false)]
    [InlineData(ConnectionTypes.Cellular, true)]
    [InlineData(ConnectionTypes.Wifi | ConnectionTypes.Cellular, true)]
    [InlineData(ConnectionTypes.None, false)]
    public void Default_member_treats_cellular_as_metered(ConnectionTypes types, bool expected)
    {
        IConnectivity conn = new LegacyConnectivity(NetworkAccess.Internet, types);
        Assert.Equal(expected, conn.IsMetered);
    }


    [Theory]
    // metered Wi-Fi (a hotspot) is not unmetered, unmetered 5G is
    [InlineData(NetworkAccess.Internet, ConnectionTypes.Wifi, true, false)]
    [InlineData(NetworkAccess.Internet, ConnectionTypes.Cellular, false, true)]
    [InlineData(NetworkAccess.Internet, ConnectionTypes.Wired, false, true)]
    // constrained (roaming / Low Data Mode) is never unmetered
    [InlineData(NetworkAccess.ConstrainedInternet, ConnectionTypes.Wifi, false, false)]
    [InlineData(NetworkAccess.Local, ConnectionTypes.Wifi, false, false)]
    [InlineData(NetworkAccess.None, ConnectionTypes.None, false, false)]
    public void Unmetered_needs_unconstrained_and_not_metered(NetworkAccess access, ConnectionTypes types, bool metered, bool expected)
    {
        var conn = new Connectivity(access, types, metered);
        Assert.Equal(expected, conn.IsUnmeteredInternetAvailable());
        Assert.Equal(expected, conn.IsInternetAvailable(InternetAccess.Unmetered));
    }


    [Theory]
    [InlineData(NetworkAccess.Internet, true)]
    [InlineData(NetworkAccess.ConstrainedInternet, true)]
    [InlineData(NetworkAccess.Local, false)]
    [InlineData(NetworkAccess.None, false)]
    public void Any_accepts_metered_and_constrained(NetworkAccess access, bool expected)
    {
        var conn = new Connectivity(access, ConnectionTypes.Cellular, true);
        Assert.Equal(expected, conn.IsInternetAvailable(InternetAccess.Any));
        Assert.True(conn.IsInternetAvailable(InternetAccess.None));
    }
}
