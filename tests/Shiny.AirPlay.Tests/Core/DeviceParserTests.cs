using System.Net;
using Shiny.AirPlay.Protocol;
using Shiny.Net.Discovery;
using Xunit;

namespace Shiny.AirPlay.Tests.Core;


public class DeviceParserTests
{
    // TXT records captured from real devices
    static MdnsService AppleTvAirPlay() => new()
    {
        InstanceName = "The AppleTV",
        ServiceType = "_airplay._tcp",
        HostName = "The-AppleTV.local.",
        Port = 7000,
        Addresses = [IPAddress.Parse("192.168.1.20")],
        TxtRecords = new Dictionary<string, string>
        {
            ["acl"] = "0", ["deviceid"] = "32:CC:BD:29:8C:40", ["features"] = "0x4A7FDFD5,0x3C175FDE",
            ["flags"] = "0x18644", ["model"] = "AppleTV6,2", ["pk"] = "5327210d073eb1f90fac66c34cc5f07b00c9fef5a5ac67d73128e4ea51a5c0a3",
            ["srcvers"] = "960.13.1"
        }
    };

    static MdnsService AppleTvRaop() => new()
    {
        InstanceName = "32CCBD298C40@The AppleTV",
        ServiceType = "_raop._tcp",
        Port = 7000,
        Addresses = [IPAddress.Parse("192.168.1.20")],
        TxtRecords = new Dictionary<string, string>
        {
            ["cn"] = "0,1,2,3", ["da"] = "true", ["et"] = "0,3,5", ["ft"] = "0x4A7FDFD5,0x3C175FDE", ["sf"] = "0x18644",
            ["md"] = "0,1,2", ["am"] = "AppleTV6,2", ["tp"] = "UDP", ["vn"] = "65537", ["vs"] = "960.13.1"
        }
    };

    static MdnsService ShairportRaop() => new()
    {
        InstanceName = "AABBCCDDEEFF@Kitchen",
        ServiceType = "_raop._tcp",
        Port = 5000,
        Addresses = [IPAddress.Parse("192.168.1.30")],
        TxtRecords = new Dictionary<string, string>
        {
            ["txtvers"] = "1", ["ch"] = "2", ["cn"] = "0,1", ["et"] = "0,1", ["sv"] = "false", ["da"] = "true",
            ["sr"] = "44100", ["ss"] = "16", ["pw"] = "false", ["vn"] = "65537", ["tp"] = "UDP", ["md"] = "0,1,2",
            ["vs"] = "105.1", ["am"] = "ShairportSync", ["sf"] = "0x4"
        }
    };


    [Fact]
    public void AppleTv_IsAirPlay2_Transient()
    {
        var parser = new AirPlayDeviceParser();
        var first = parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Found, AppleTvRaop()));
        Assert.NotNull(first);
        Assert.Equal(AirPlayDeviceChangeType.Appeared, first.Type);

        var second = parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Found, AppleTvAirPlay()));
        Assert.NotNull(second);
        Assert.Equal(AirPlayDeviceChangeType.Updated, second.Type);

        var device = second.Device;
        Assert.Equal("32:CC:BD:29:8C:40", device.Id);
        Assert.Equal("The AppleTV", device.Name);
        Assert.Equal("AppleTV6,2", device.Model);
        Assert.Equal(7000, device.AirPlayPort);
        Assert.Equal(7000, device.RaopPort);
        Assert.True(device.SupportsAudio);
        Assert.Equal(AirPlayPairingRequirement.Transient, device.Pairing);
        Assert.True(device.Features.HasFlag(AirPlayFeatures.SupportsUnifiedMediaControl));
        Assert.Equal(AirPlayProtocol.AirPlay2, AirPlayDeviceParser.PreferredProtocol(device));
    }


    [Fact]
    public void Shairport_IsRaop_NoPairing()
    {
        var parser = new AirPlayDeviceParser();
        var change = parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Found, ShairportRaop()));
        Assert.NotNull(change);
        var device = change.Device;
        Assert.Equal("AA:BB:CC:DD:EE:FF", device.Id);
        Assert.Equal("Kitchen", device.Name);
        Assert.Equal(AirPlayPairingRequirement.None, device.Pairing);
        Assert.False(device.RequiresPassword);
        Assert.True(device.SupportsAudio);
        Assert.Equal(AirPlayProtocol.Raop, AirPlayDeviceParser.PreferredProtocol(device));
    }


    [Fact]
    public void Lost_BothServices_Disappears()
    {
        var parser = new AirPlayDeviceParser();
        parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Found, AppleTvRaop()));
        parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Found, AppleTvAirPlay()));

        // lost results often arrive without TXT records - the instance name has to be enough
        var lostAirPlay = parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Lost, new MdnsService { InstanceName = "The AppleTV", ServiceType = "_airplay._tcp" }));
        Assert.Equal(AirPlayDeviceChangeType.Updated, lostAirPlay!.Type);

        var lostRaop = parser.Apply(new MdnsBrowseResult(MdnsBrowseStatus.Lost, new MdnsService { InstanceName = "32CCBD298C40@The AppleTV", ServiceType = "_raop._tcp" }));
        Assert.Equal(AirPlayDeviceChangeType.Disappeared, lostRaop!.Type);
    }


    [Fact]
    public void PinFlag_RequiresPin()
    {
        var svc = AppleTvAirPlay();
        var txt = new Dictionary<string, string>(svc.TxtRecords) { ["flags"] = "0x8" };
        var device = AirPlayDeviceParser.Build("32:CC:BD:29:8C:40", null, svc with { TxtRecords = txt });
        Assert.Equal(AirPlayPairingRequirement.Pin, device.Pairing);
    }


    [Fact]
    public void FairPlayOnly_Raop_NotSupported()
    {
        var svc = ShairportRaop();
        var txt = new Dictionary<string, string>(svc.TxtRecords) { ["et"] = "3,5" };
        var device = AirPlayDeviceParser.Build("AA:BB:CC:DD:EE:FF", svc with { TxtRecords = txt }, null);
        Assert.False(device.SupportsAudio);
    }


    [Fact]
    public void Features_ParseBothWords()
    {
        var f = AirPlayDeviceParser.ParseFeatures("0x4A7FDFD5,0x3C175FDE");
        Assert.Equal(0x3C175FDE_4A7FDFD5UL, (ulong)f);
    }
}
