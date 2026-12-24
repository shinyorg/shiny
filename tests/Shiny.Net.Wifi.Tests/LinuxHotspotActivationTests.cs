using Shiny.Net.Wifi;
using Xunit;

namespace Shiny.Net.Wifi.Tests;


/// <summary>
/// NetworkManager accepts an access point before it is up - only the active connection's state says
/// whether it came up, and a removed active connection means it went down.
/// </summary>
public class LinuxHotspotActivationTests
{
    [Theory]
    [InlineData(0u, "Pending")]   // unknown
    [InlineData(1u, "Pending")]   // activating
    [InlineData(2u, "Up")]        // activated
    [InlineData(3u, "Down")]      // deactivating
    [InlineData(4u, "Down")]      // deactivated
    public void TheActiveConnectionStateDecidesTheOutcome(uint state, string expected)
        => Assert.Equal(expected, LinuxWifiHotspot.Classify(state).ToString());


    [Fact]
    public void ARemovedActiveConnectionIsDown()
        => Assert.Equal(ActivationOutcome.Down, LinuxWifiHotspot.Classify(null));
}
