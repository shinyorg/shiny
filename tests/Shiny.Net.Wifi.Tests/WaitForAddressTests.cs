using System.Net;
using Xunit;

namespace Shiny.Net.Wifi.Tests;


/// <summary>
/// The previous network keeps its address while a switch is in flight, so a connect must wait for
/// the requested SSID and not just for an address.
/// </summary>
public class WaitForAddressTests
{
    static WifiNetworkInfo Network(string? ssid, bool hasAddress = true) => new()
    {
        InterfaceName = "wlan0",
        Ssid = ssid,
        IpAddresses = hasAddress ? [IPAddress.Parse("192.168.1.20")] : []
    };


    [Fact]
    public void StillOnTheOldNetworkIsNotJoined()
        => Assert.False(AbstractWifiManager.IsJoinedTo(Network("A"), "B"));

    [Fact]
    public void TheRequestedNetworkWithAnAddressIsJoined()
        => Assert.True(AbstractWifiManager.IsJoinedTo(Network("B"), "B"));

    [Fact]
    public void NoAddressYetIsNotJoined()
        => Assert.False(AbstractWifiManager.IsJoinedTo(Network("B", false), "B"));

    [Fact]
    public void NoNetworkIsNotJoined()
        => Assert.False(AbstractWifiManager.IsJoinedTo(null, "B"));

    [Fact]
    public void AWithheldSsidCannotBeToldApartSoItCounts()
        => Assert.True(AbstractWifiManager.IsJoinedTo(Network(null), "B"));

    [Fact]
    public void NoExpectedSsidOnlyWaitsForAnAddress()
        => Assert.True(AbstractWifiManager.IsJoinedTo(Network("A"), null));

    [Fact]
    public void SsidsAreCaseSensitive()
        => Assert.False(AbstractWifiManager.IsJoinedTo(Network("home"), "Home"));
}
