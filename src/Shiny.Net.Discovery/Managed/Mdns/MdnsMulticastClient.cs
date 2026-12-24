using System.Net;
using Microsoft.Extensions.Logging;
using Shiny.Net.Discovery.Managed.Dns;
using Shiny.Net.Discovery.Managed.Multicast;

namespace Shiny.Net.Discovery.Managed;


/// <summary>
/// Binds the shared multicast socket layer to the mDNS group and speaks DNS messages over it.
/// </summary>
/// <remarks>
/// This is the whole of what used to be MulticastClient that was actually mDNS specific - the
/// sockets, joins and interface fan-out now live in <see cref="MulticastSocketSet"/> so SSDP and
/// WS-Discovery can share them. The surface here is unchanged so the browse session and the
/// publication did not have to move with it.
/// </remarks>
sealed class MdnsMulticastClient : IDisposable
{
    /// <summary>RFC 6762 section 17 - an mDNS message may be up to 9000 bytes.</summary>
    const int MaxPacketSize = 9000;

    static readonly MulticastEndpoint mdnsEndpoint = new(
        Name: "mDNS",
        GroupV4: IPAddress.Parse(MdnsConstants.IPv4MulticastAddress),
        GroupV6: IPAddress.Parse(MdnsConstants.IPv6MulticastAddress),
        Port: MdnsConstants.Port,
        // RFC 6762 section 11 requires 255 so a hop count of one can be verified by the receiver
        Ttl: 255,
        MaxPacketSize: MaxPacketSize,
        // DNS-SD advertises addresses others can connect to, so link-local IPv6 is not useful here
        IncludeIPv6LinkLocal: false,
        // mDNS responses come back to the group, so there is nothing for an ephemeral socket to catch
        UseSearchSocket: false
    );

    readonly MulticastSocketSet sockets;
    readonly ILogger logger;


    public MdnsMulticastClient(ILogger logger)
    {
        this.logger = logger;
        this.sockets = new MulticastSocketSet(mdnsEndpoint, logger);
        this.sockets.DatagramReceived += this.OnDatagramReceived;
    }


    readonly Lock hostLock = new();
    int hostRecordUsers;


    /// <summary>
    /// Raised for every well-formed packet received, with the index of the interface it arrived on
    /// (0 when the platform did not say). Handlers must not throw.
    /// </summary>
    public event Action<DnsMessage, IPEndPoint, int>? MessageReceived;


    /// <inheritdoc cref="MulticastSocketSet.LocalAddresses"/>
    public IReadOnlyList<IPAddress> LocalAddresses => this.sockets.LocalAddresses;


    /// <inheritdoc cref="MulticastSocketSet.GetInterfaceAddresses"/>
    public IReadOnlyList<IPAddress> GetInterfaceAddresses(int interfaceIndex) => this.sockets.GetInterfaceAddresses(interfaceIndex);


    /// <summary>
    /// Counts a publication in as a user of the host name's address records. Every publication on
    /// this client shares them, so only the last one out may send their goodbye.
    /// </summary>
    public void AddHostRecordUser()
    {
        lock (this.hostLock)
            this.hostRecordUsers++;
    }


    /// <summary>
    /// Counts a publication out of the host name's address records. True when it was the last user,
    /// so the addresses are no longer advertised by anyone and may be said goodbye to.
    /// </summary>
    public bool ReleaseHostRecordUser()
    {
        lock (this.hostLock)
        {
            if (this.hostRecordUsers > 0)
                this.hostRecordUsers--;

            return this.hostRecordUsers == 0;
        }
    }


    /// <summary>True while any publication still advertises the host name's address records.</summary>
    public bool HasHostRecordUsers
    {
        get
        {
            lock (this.hostLock)
                return this.hostRecordUsers > 0;
        }
    }


    /// <inheritdoc cref="MulticastSocketSet.Acquire"/>
    public IDisposable Acquire() => this.sockets.Acquire();


    /// <summary>
    /// Multicasts a message out of every joined interface.
    /// </summary>
    public Task Send(DnsMessage message, CancellationToken ct = default)
        => this.Send(message, null, ct);


    /// <summary>
    /// Sends a message, either to the multicast group (<paramref name="destination"/> null) or
    /// unicast back to a specific peer that asked for a unicast response.
    /// </summary>
    public Task Send(DnsMessage message, IPEndPoint? destination, CancellationToken ct = default)
    {
        var payload = message.ToArray();

        return destination == null
            ? this.sockets.SendMulticast(payload, ct)
            : this.sockets.SendTo(payload, destination, ct);
    }


    /// <summary>
    /// Multicasts a message built per interface - each carries that interface's own addresses
    /// (RFC 6762 section 15). With <paramref name="interfaceIndex"/> set, only that interface is
    /// sent on; null means every joined interface.
    /// </summary>
    public Task SendPerInterface(Func<int, DnsMessage> build, int? interfaceIndex, CancellationToken ct = default)
    {
        var built = new Dictionary<int, byte[]>();
        return this.sockets.SendMulticastPerInterface(
            (index, _) =>
            {
                if (!built.TryGetValue(index, out var payload))
                {
                    payload = build(index).ToArray();
                    built[index] = payload;
                }
                return payload;
            },
            interfaceIndex,
            ct
        );
    }


    void OnDatagramReceived(MulticastDatagram datagram)
    {
        DnsMessage message;
        try
        {
            message = DnsMessage.Parse(datagram.Payload.ToArray());
        }
        catch (DnsFormatException ex)
        {
            this.logger.LogTrace(ex, "Dropped a malformed mDNS packet from {From}", datagram.Source);
            return;
        }

        try
        {
            this.MessageReceived?.Invoke(message, datagram.Source, datagram.InterfaceIndex);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "An mDNS message handler threw");
        }
    }


    public void Dispose()
    {
        this.sockets.DatagramReceived -= this.OnDatagramReceived;
        this.sockets.Dispose();
    }
}
