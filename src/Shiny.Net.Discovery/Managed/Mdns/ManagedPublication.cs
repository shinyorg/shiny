using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Shiny.Net.Discovery.Internals;
using Shiny.Net.Discovery.Managed.Dns;
using Shiny.Net.Discovery.Managed.Multicast;
// .NET 11 added System.Net.PtrRecord/SrvRecord/TxtRecord/AddressRecord - these names mean the mDNS wire records
using AddressRecord = Shiny.Net.Discovery.Managed.Dns.AddressRecord;
using PtrRecord = Shiny.Net.Discovery.Managed.Dns.PtrRecord;
using SrvRecord = Shiny.Net.Discovery.Managed.Dns.SrvRecord;
using TxtRecord = Shiny.Net.Discovery.Managed.Dns.TxtRecord;

namespace Shiny.Net.Discovery.Managed;


/// <summary>
/// A live advertisement: probes for a free name, announces, then answers queries for the
/// service type, the instance and the host until it is disposed.
/// </summary>
sealed class ManagedPublication : IMdnsPublication
{
    /// <summary>RFC 6762 section 10 - address and SRV records get a short TTL so moves heal fast.</summary>
    const uint HostTtl = 120;

    /// <summary>PTR and TXT rarely change, so they get the long TTL.</summary>
    const uint SharedTtl = 4500;

    /// <summary>RFC 6762 section 6.7 - a legacy unicast answer should not be cached for longer than this.</summary>
    const uint LegacyTtl = 10;

    /// <summary>RFC 6762 section 8.1 - three probes, 250ms apart.</summary>
    const int ProbeCount = 3;

    const int MaxRenameAttempts = 10;

    static readonly TimeSpan probeInterval = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan announceInterval = TimeSpan.FromSeconds(1);

    readonly MdnsMulticastClient client;
    readonly ILogger logger;
    readonly IDisposable lease;
    readonly DnsName typeName;
    readonly DnsName hostName;
    readonly byte[] txtData;

    DnsName fullName;
    int disposed;

    // set once probing won the name - before that nothing is ours to say goodbye to, and a goodbye
    // for a name we lost would knock its real owner out of every cache on the link
    volatile bool claimed;


    internal ManagedPublication(
        MdnsMulticastClient client,
        ILogger logger,
        IDisposable lease,
        ServiceTypeInfo serviceType,
        string instanceName,
        DnsName hostName,
        int port,
        byte[] txtData
    )
    {
        this.client = client;
        this.logger = logger;
        this.lease = lease;
        this.hostName = hostName;
        this.txtData = txtData;

        this.InstanceName = instanceName;
        this.ServiceType = serviceType.ServiceType;
        this.Domain = serviceType.Domain;
        this.Port = port;

        this.typeName = DnsName.ForServiceType(serviceType.Application, serviceType.Protocol, serviceType.Domain);
        this.fullName = DnsName.ForInstance(instanceName, serviceType.Application, serviceType.Protocol, serviceType.Domain);
    }


    public string InstanceName { get; private set; }

    public string ServiceType { get; }

    public string Domain { get; }

    public int Port { get; }


    public static async Task<ManagedPublication> Create(
        MdnsMulticastClient client,
        ILogger logger,
        DnsName hostName,
        MdnsServiceRegistration registration,
        ServiceTypeInfo serviceType,
        CancellationToken ct
    )
    {
        var lease = client.Acquire();
        var publication = new ManagedPublication(
            client,
            logger,
            lease,
            serviceType,
            registration.InstanceName,
            hostName,
            registration.Port,
            TxtRecordCodec.Encode(registration.TxtRecords)
        );

        try
        {
            await publication.ClaimName(registration.InstanceName, serviceType, ct).ConfigureAwait(false);
            publication.MarkClaimed();
            client.MessageReceived += publication.OnMessageReceived;
            await publication.Announce(ct).ConfigureAwait(false);
            return publication;
        }
        catch
        {
            await publication.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }


    /// <summary>
    /// Probes for the requested name, renaming "Name" -> "Name (2)" -> "Name (3)" until the
    /// link goes quiet, exactly like the platform responders do.
    /// </summary>
    async Task ClaimName(string requestedName, ServiceTypeInfo serviceType, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= MaxRenameAttempts; attempt++)
        {
            var candidate = attempt == 1 ? requestedName : $"{requestedName} ({attempt})";
            this.InstanceName = candidate;
            this.fullName = DnsName.ForInstance(candidate, serviceType.Application, serviceType.Protocol, serviceType.Domain);

            if (await this.Probe(ct).ConfigureAwait(false))
            {
                if (attempt > 1)
                    this.logger.LogInformation("'{Requested}' was taken - publishing as '{Actual}' instead", requestedName, candidate);

                return;
            }
        }
        throw new MdnsException($"Could not find a free instance name for '{requestedName}.{serviceType.QualifiedName}' after {MaxRenameAttempts} attempts.");
    }


    /// <summary>
    /// Returns true when nobody on the link claims our proposed name.
    /// </summary>
    async Task<bool> Probe(CancellationToken ct)
    {
        var conflict = false;
        var probeName = this.fullName;
        IReadOnlyList<DnsResourceRecord> proposed = [this.BuildSrv(HostTtl), this.BuildTxt(SharedTtl)];

        // multicast loopback hands our own probe straight back to us, and its authority section
        // carries the very records we are claiming - without a marker we would always lose to
        // ourselves. mDNS ignores the transaction id, so it is free to use as one.
        var probeId = (ushort)Random.Shared.Next(1, ushort.MaxValue);

        void OnProbeReply(DnsMessage message, IPEndPoint from, int interfaceIndex)
        {
            if (message.Id == probeId)
                return;

            // somebody answering for the name with other records owns it, and somebody probing
            // for it at the same time as us is settled by the RFC 6762 tiebreak - never by the
            // transaction id alone, which a reflector or gateway may have rewritten
            var claimed = message.IsResponse
                ? ProbeConflict.ResponseClaims(message, probeName, proposed)
                : ProbeConflict.ProbeBeats(message, probeName, proposed);

            if (claimed)
                Volatile.Write(ref conflict, true);
        }

        this.client.MessageReceived += OnProbeReply;
        try
        {
            for (var i = 0; i < ProbeCount; i++)
            {
                if (Volatile.Read(ref conflict))
                    return false;

                var probe = DnsMessage.CreateQuery(probeId);
                probe.Questions.Add(new DnsQuestion
                {
                    Name = probeName,
                    Type = DnsRecordType.ANY,
                    UnicastResponse = true
                });

                // RFC 6762 section 8.2 - the proposed records go in the authority section so a
                // simultaneous prober can break the tie without another round trip
                foreach (var record in proposed)
                    probe.Authorities.Add(record);

                await this.client.Send(probe, ct).ConfigureAwait(false);
                await Task.Delay(probeInterval, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            this.client.MessageReceived -= OnProbeReply;
        }
        return !Volatile.Read(ref conflict);
    }


    /// <summary>The name is won: it is ours to answer for and to say goodbye to, and so are the host's address records.</summary>
    internal void MarkClaimed()
    {
        this.claimed = true;
        this.client.AddHostRecordUser();
    }


    async Task Announce(CancellationToken ct)
    {
        // RFC 6762 section 8.3 - announce at least twice, a second apart
        for (var i = 0; i < 2; i++)
        {
            await this.client
                .SendPerInterface(index => this.BuildResponse(true, true, this.client.GetInterfaceAddresses(index), null), null, ct)
                .ConfigureAwait(false);

            if (i == 0)
                await Task.Delay(announceInterval, ct).ConfigureAwait(false);
        }
    }


    void OnMessageReceived(DnsMessage message, IPEndPoint from, int interfaceIndex)
    {
        if (message.IsResponse || Volatile.Read(ref this.disposed) == 1)
            return;

        var wantsType = message.Questions.Any(x =>
            (x.Type == DnsRecordType.PTR || x.Type == DnsRecordType.ANY) && x.Name.Equals(this.typeName));

        var wantsInstance = message.Questions.Any(x =>
            (x.Type == DnsRecordType.SRV || x.Type == DnsRecordType.TXT || x.Type == DnsRecordType.ANY) && x.Name.Equals(this.fullName));

        var wantsHost = message.Questions.Any(x =>
            (x.Type == DnsRecordType.A || x.Type == DnsRecordType.AAAA || x.Type == DnsRecordType.ANY) && x.Name.Equals(this.hostName));

        if (!wantsType && !wantsInstance && !wantsHost)
            return;

        // RFC 6762 section 11 - a legacy query is answered unicast, so answering one from off-link
        // (the socket takes plain unicast on 5353 from anywhere, with any source it claims) would make
        // this responder a reflector and leak its names and addresses off the link
        if (!AcceptsQueryFrom(from, LocalNetworkGuard.IsOnLocalNetwork))
        {
            this.logger.LogDebug("Ignoring a legacy mDNS query from {From}, which is not on a local network", from);
            return;
        }

        // The QU (unicast response) bit is deliberately ignored. Probes set it, but every mDNS
        // socket on the machine binds 5353 with SO_REUSEPORT, and the kernel hands a unicast
        // datagram for a reused port to exactly one of those sockets - which may not be the
        // prober's. Defending a name by multicast reaches every prober, which is also what
        // RFC 6762 section 8.2 wants when a unique record is contested.
        _ = this.Respond(message, from, interfaceIndex, wantsType, wantsInstance, wantsHost);
    }


    async Task Respond(DnsMessage query, IPEndPoint from, int interfaceIndex, bool includePtr, bool includeInstance, bool includeHost)
    {
        try
        {
            // RFC 6762 section 6 - answers to a shared record (PTR) are delayed 20-120ms so a
            // link full of responders does not answer in lockstep. A contested unique record is
            // defended immediately.
            if (includePtr && !includeInstance)
                await Task.Delay(Random.Shared.Next(20, 120)).ConfigureAwait(false);

            // Re-check after the delay. Answering is fire-and-forget, so without this a reply
            // queued just before Dispose can be sent after the goodbye and resurrect the service
            // in every browser's cache until its TTL runs out.
            if (Volatile.Read(ref this.disposed) == 1)
                return;

            if (IsLegacyQuery(from))
            {
                // RFC 6762 section 6.7 - a query from a port other than 5353 is a plain DNS resolver
                // (dig, nslookup, an embedded stack) that only listens on its own socket, so the
                // multicast answer never reaches it
                var legacy = this.BuildLegacyResponse(query, includePtr, includeInstance, includeHost, this.client.GetInterfaceAddresses(interfaceIndex));
                await this.client.Send(legacy, from).ConfigureAwait(false);
                return;
            }

            // RFC 6762 sections 6 and 15 - answer on the link the query came from, with that link's
            // addresses; with the interface unknown, every link gets its own
            await this.client
                .SendPerInterface(
                    index => this.BuildResponse(includePtr, includeInstance, this.client.GetInterfaceAddresses(index), null),
                    interfaceIndex == 0 ? null : interfaceIndex
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Failed to answer an mDNS query for {FullName}", this.fullName);
        }
    }


    /// <summary>A querier on a port other than 5353 is a legacy resolver that needs a unicast answer.</summary>
    internal static bool IsLegacyQuery(IPEndPoint from) => from.Port != MdnsConstants.Port;


    /// <summary>
    /// False for a legacy (unicast-answered) query from a source that is not on one of our links -
    /// the same check SSDP and WS-Discovery make before answering unicast. A query from 5353 is
    /// answered by multicast, which never leaves the link, so it is always accepted.
    /// </summary>
    internal static bool AcceptsQueryFrom(IPEndPoint from, Func<IPAddress, bool> isOnLocalNetwork)
        => !IsLegacyQuery(from) || isOnLocalNetwork(from.Address);


    /// <summary>
    /// The answer for the records asked about. Any question at all (type, instance or host) carries
    /// the host's addresses, so the querier can connect without another round trip.
    /// </summary>
    internal DnsMessage BuildResponse(bool includePtr, bool includeInstance, IReadOnlyList<IPAddress> addresses, uint? ttlOverride)
    {
        var response = DnsMessage.CreateResponse();
        foreach (var record in this.BuildRecords(includePtr, includeInstance, addresses, ttlOverride, false))
            response.Answers.Add(record);

        return response;
    }


    /// <summary>
    /// RFC 6762 section 6.7 - a conventional unicast DNS answer: the query id and question repeated,
    /// no cache flush bit, and a TTL of at most ten seconds.
    /// </summary>
    internal DnsMessage BuildLegacyResponse(DnsMessage query, bool includePtr, bool includeInstance, bool includeHost, IReadOnlyList<IPAddress> addresses)
    {
        var response = new DnsMessage { Id = query.Id, Flags = DnsMessage.CreateResponse().Flags };
        foreach (var question in query.Questions)
        {
            response.Questions.Add(new DnsQuestion
            {
                Name = question.Name,
                Type = question.Type,
                Class = question.Class
            });
        }

        var records = includePtr || includeInstance || includeHost
            ? this.BuildRecords(includePtr, includeInstance, addresses, null, true)
            : [];

        // a conventional resolver expects the answer section to answer the question - the rest
        // (the SRV, TXT and addresses behind a PTR) is additional data
        foreach (var record in records)
        {
            var answers = query.Questions.Any(q => q.Name.Equals(record.Name) && (q.Type == record.Type || q.Type == DnsRecordType.ANY));
            (answers ? response.Answers : response.Additionals).Add(record);
        }
        return response;
    }


    /// <summary>
    /// The goodbye - the same records with a zero TTL (RFC 6762 section 10.1). Null when probing never
    /// won the name, so there is nothing of ours to withdraw. The host's address records are shared by
    /// every publication on this client and only withdrawn by the last one.
    /// </summary>
    internal DnsMessage? BuildGoodbye(bool lastHostUser, IReadOnlyList<IPAddress> addresses)
        => this.claimed
            ? this.BuildResponse(true, true, lastHostUser ? addresses : [], 0)
            : null;


    List<DnsResourceRecord> BuildRecords(bool includePtr, bool includeInstance, IReadOnlyList<IPAddress> addresses, uint? ttlOverride, bool legacy)
    {
        uint Ttl(uint normal)
        {
            var ttl = ttlOverride ?? normal;
            return legacy ? Math.Min(ttl, LegacyTtl) : ttl;
        }

        // legacy resolvers do not know the cache flush bit and would read it as part of the class
        var unique = !legacy;
        var records = new List<DnsResourceRecord>();

        if (includePtr)
            records.Add(this.BuildPtr(Ttl(SharedTtl)));

        if (includePtr || includeInstance)
        {
            records.Add(this.BuildSrv(Ttl(HostTtl), unique));
            records.Add(this.BuildTxt(Ttl(SharedTtl), unique));
        }

        records.AddRange(this.BuildAddresses(addresses, Ttl(HostTtl), unique));
        return records;
    }


    // PTR is a shared record - several devices legitimately answer for the same service type,
    // so it must never carry the cache flush bit
    PtrRecord BuildPtr(uint ttl) => new()
    {
        Name = this.typeName,
        Ttl = ttl,
        Target = this.fullName
    };


    SrvRecord BuildSrv(uint ttl, bool cacheFlush = true) => new()
    {
        Name = this.fullName,
        Ttl = ttl,
        CacheFlush = cacheFlush,
        Port = (ushort)this.Port,
        Target = this.hostName
    };


    TxtRecord BuildTxt(uint ttl, bool cacheFlush = true) => new()
    {
        Name = this.fullName,
        Ttl = ttl,
        CacheFlush = cacheFlush,
        Data = this.txtData
    };


    IEnumerable<AddressRecord> BuildAddresses(IReadOnlyList<IPAddress> addresses, uint ttl, bool cacheFlush)
        => addresses
            .Where(x => x.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Select(x => new AddressRecord
            {
                Name = this.hostName,
                Ttl = ttl,
                CacheFlush = cacheFlush,
                Address = x
            });


    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) == 1)
            return;

        this.client.MessageReceived -= this.OnMessageReceived;
        try
        {
            if (this.claimed)
            {
                this.client.ReleaseHostRecordUser();

                // asked again as each goodbye is built (under the send lock): a publication that claimed
                // the host's records after we let go announces them, and our goodbye must not withdraw
                // them after that announcement went out
                DnsMessage Goodbye(int index) => this.BuildGoodbye(!this.client.HasHostRecordUsers, this.client.GetInterfaceAddresses(index))!;

                // RFC 6762 section 10.1 - a goodbye is sent twice
                await this.client.SendPerInterface(Goodbye, null, CancellationToken.None).ConfigureAwait(false);
                await Task.Delay(probeInterval).ConfigureAwait(false);
                await this.client.SendPerInterface(Goodbye, null, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            this.logger.LogDebug(ex, "Failed to send the mDNS goodbye for {FullName}", this.fullName);
        }
        finally
        {
            this.lease.Dispose();
        }
    }
}
