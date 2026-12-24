using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Shiny.Net.Discovery.Internals;
using Shiny.Net.Discovery.Managed;
using Shiny.Net.Discovery.Managed.Dns;
// .NET 11 added System.Net.PtrRecord/SrvRecord/TxtRecord/AddressRecord - these names mean the mDNS wire records
using AddressRecord = Shiny.Net.Discovery.Managed.Dns.AddressRecord;
using PtrRecord = Shiny.Net.Discovery.Managed.Dns.PtrRecord;
using SrvRecord = Shiny.Net.Discovery.Managed.Dns.SrvRecord;
using TxtRecord = Shiny.Net.Discovery.Managed.Dns.TxtRecord;
using Xunit;

namespace Shiny.Net.Discovery.Tests;


/// <summary>
/// Every responder on the link answers into the same group, so a browse must only keep what belongs
/// to the instances it tracks, and stay bounded however much arrives.
/// </summary>
public class MdnsBrowseSessionCacheTests : IDisposable
{
    static readonly DnsName TypeName = DnsName.ForServiceType("_http", "_tcp", "local");
    static readonly DnsName Host = DnsName.Parse("mybox.local");
    static readonly IPEndPoint From = new(IPAddress.Parse("192.168.1.20"), 5353);

    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
    readonly MdnsMulticastClient client = new(NullLogger.Instance);
    readonly MdnsBrowseSession session;


    public MdnsBrowseSessionCacheTests()
    {
        var config = new MdnsBrowseConfig("_http._tcp");
        this.session = new MdnsBrowseSession(
            this.client,
            ServiceTypeParser.Parse(config.ServiceType, config.Domain),
            config,
            NullLogger.Instance,
            this.clock
        );
    }


    [Fact]
    public void AddressesOfUnrelatedHostsAreNotCached()
    {
        // another device's address announcement, then our instance pointing at a host we never saw
        this.Receive(Address(DnsName.Parse("printer.local"), "192.168.1.50"));
        this.Receive(Ptr("Living Room"), Srv("Living Room", Host), Txt("Living Room"));

        // still asking for the SRV target's address - nothing unrelated filled it in
        var query = this.session.BuildResolveQuery();
        Assert.NotNull(query);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.A && x.Name.Equals(Host));
        Assert.Empty(this.Drain());
    }


    [Fact]
    public void RecordsArriveInAnyOrderWithinAPacket()
    {
        // address first, then TXT, SRV and PTR last - still one resolved service
        this.Receive(Address(Host, "192.168.1.20"), Txt("Living Room"), Srv("Living Room", Host), Ptr("Living Room"));

        var found = Assert.Single(this.Drain());
        Assert.Equal(MdnsBrowseStatus.Found, found.Status);
        Assert.True(found.Service.IsResolved);
        Assert.Equal([IPAddress.Parse("192.168.1.20")], found.Service.Addresses);
    }


    [Fact]
    public void SrvAndTxtOfUntrackedInstancesAreIgnored()
    {
        // an SRV/TXT with no PTR is not something this browse found
        this.Receive(Srv("Stranger", Host), Txt("Stranger"), Address(Host, "192.168.1.20"));
        Assert.Empty(this.Drain());
        Assert.Null(this.session.BuildResolveQuery());
    }


    [Fact]
    public void TheInstanceCountIsBounded()
    {
        var flood = Enumerable.Range(0, MdnsBrowseSession.MaxInstances + 50)
            .Select(i => (DnsResourceRecord)Ptr($"Instance {i}"))
            .ToArray();

        this.Receive(flood);

        // nothing resolved yet - past the deadline everything tracked is reported, and no more
        this.clock.Advance(TimeSpan.FromSeconds(10));
        this.session.Sweep();
        Assert.Equal(MdnsBrowseSession.MaxInstances, this.Drain().Count);
    }


    [Fact]
    public void TheAddressCountPerHostIsBounded()
    {
        this.Receive(Ptr("Living Room"), Srv("Living Room", Host), Txt("Living Room"));
        this.Drain();

        var flood = Enumerable.Range(1, MdnsBrowseSession.MaxAddressesPerHost + 20)
            .Select(i => (DnsResourceRecord)Address(Host, $"10.0.{i / 250}.{i % 250 + 1}"))
            .ToArray();

        this.Receive(flood);
        var update = Assert.Single(this.Drain());
        Assert.Equal(MdnsBrowseSession.MaxAddressesPerHost, update.Service.Addresses.Count);
    }


    [Fact]
    public void AnUnchangedReannouncementReportsNothing()
    {
        this.Receive(Ptr("Living Room"), Srv("Living Room", Host), Txt("Living Room"), Address(Host, "192.168.1.20"));
        Assert.Single(this.Drain());

        this.Receive(Ptr("Living Room"), Srv("Living Room", Host), Txt("Living Room"), Address(Host, "192.168.1.20"));
        Assert.Empty(this.Drain());

        // a new address on the host is a change worth reporting
        this.Receive(Address(Host, "192.168.1.21"));
        Assert.Equal(2, Assert.Single(this.Drain()).Service.Addresses.Count);
    }


    void Receive(params DnsResourceRecord[] records)
    {
        var message = new DnsMessage { Flags = 0x8400 };
        message.Answers.AddRange(records);
        this.session.OnMessageReceived(message, From);
    }


    List<MdnsBrowseResult> Drain()
    {
        var results = new List<MdnsBrowseResult>();
        while (this.session.Results.TryRead(out var result))
            results.Add(result);

        return results;
    }


    static DnsName Instance(string name) => DnsName.ForInstance(name, "_http", "_tcp", "local");

    static PtrRecord Ptr(string name) => new() { Name = TypeName, Target = Instance(name), Ttl = 4500 };

    static SrvRecord Srv(string name, DnsName host) => new() { Name = Instance(name), Target = host, Port = 8080, Ttl = 120, CacheFlush = true };

    static TxtRecord Txt(string name) => new()
    {
        Name = Instance(name),
        Data = TxtRecordCodec.Encode(new Dictionary<string, string> { ["path"] = "/api" }),
        Ttl = 4500,
        CacheFlush = true
    };

    static AddressRecord Address(DnsName host, string address) => new() { Name = host, Address = IPAddress.Parse(address), Ttl = 120, CacheFlush = true };


    public void Dispose() => this.client.Dispose();
}
