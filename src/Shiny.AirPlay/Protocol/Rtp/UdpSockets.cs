using System.Net;
using System.Net.Sockets;

namespace Shiny.AirPlay.Protocol.Rtp;


/// <summary>The RTP data / control / timing sockets the sender and the receiver bind.</summary>
internal static class UdpSockets
{
    // SIO_UDP_CONNRESET = _WSAIOW(IOC_VENDOR, 12)
    const int SioUdpConnReset = unchecked((int)0x9800000C);


    /// <summary>
    /// Binds a UDP socket to an ephemeral port. On Windows it also turns off connection-reset reporting: otherwise an
    /// ICMP port-unreachable for an earlier SendTo (a peer with no control listener) makes the next receive throw
    /// 10054 and ends the receive loop for the rest of the session.
    /// </summary>
    public static UdpClient Bind(AddressFamily family)
    {
        var client = new UdpClient(family);
        try
        {
            if (OperatingSystem.IsWindows())
                client.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);

            client.Client.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        }
        catch
        {
            client.Dispose();
            throw;
        }
        return client;
    }
}
