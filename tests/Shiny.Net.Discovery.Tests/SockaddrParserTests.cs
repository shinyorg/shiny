using System.Net;
using Shiny.Net.Discovery.Internals;
using Xunit;

namespace Shiny.Net.Discovery.Tests;


public class SockaddrParserTests
{
    [Fact]
    public void ReadsAnIPv4Sockaddr()
    {
        byte[] raw = [16, 2, 0x1F, 0x90, 192, 168, 1, 20, 0, 0, 0, 0, 0, 0, 0, 0];
        Assert.Equal(IPAddress.Parse("192.168.1.20"), SockaddrParser.Parse(raw));
    }


    [Fact]
    public void KeepsTheScopeIdOfALinkLocalIPv6Address()
    {
        var raw = new byte[28];
        raw[0] = 28;
        raw[1] = 30;
        IPAddress.Parse("fe80::1c2b:3cff:fe4d:5e6f").GetAddressBytes().CopyTo(raw, 8);
        raw[24] = 4; // en0, little endian

        var address = SockaddrParser.Parse(raw);
        Assert.NotNull(address);
        Assert.Equal(4, address.ScopeId);
        Assert.Equal("fe80::1c2b:3cff:fe4d:5e6f%4", address.ToString());
    }


    [Fact]
    public void ATruncatedSockaddrIsNotAnAddress()
        => Assert.Null(SockaddrParser.Parse([16]));


    [Fact]
    public void AnotherFamilyIsNotAnAddress()
        => Assert.Null(SockaddrParser.Parse([16, 1, 0, 0, 0, 0, 0, 0]));
}
