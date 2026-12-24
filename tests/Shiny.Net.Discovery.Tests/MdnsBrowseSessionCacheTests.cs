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


    [Fact]
    public void APtrGoodbyeDropsTheInstancesSrvAndTxt()
    {
        this.Receive(Ptr("Living Room"), Srv("Living Room", Host), Txt("Living Room"), Address(Host, "192.168.1.20"));
        Assert.Single(this.Drain());

        this.Receive(Goodbye(Ptr("Living Room")));
        Assert.Equal(MdnsBrowseStatus.Lost, Assert.Single(this.Drain()).Status);

        // back PTR-only within the old SRV's TTL - its old port and TXT are not reported again
        this.Receive(Ptr("Living Room"));
        var query = this.session.BuildResolveQuery();
        Assert.NotNull(query);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.SRV);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.TXT);

        this.clock.Advance(TimeSpan.FromSeconds(10));
        this.session.Sweep();
        var found = Assert.Single(this.Drain());
        Assert.False(found.Service.IsResolved);
        Assert.Equal(0, found.Service.Port);
    }


    [Fact]
    public void AnAddressThatArrivesBeforeTheSrvIsKept()
    {
        this.Receive(Ptr("Living Room"));
        this.Receive(Address(Host, "192.168.1.20"));
        this.Receive(Srv("Living Room", Host), Txt("Living Room"));

        var found = Assert.Single(this.Drain());
        Assert.True(found.Service.IsResolved);
        Assert.Equal([IPAddress.Parse("192.168.1.20")], found.Service.Addresses);
    }


    [Fact]
    public void AddressesNoSrvPointsAtAreBoundedAndShortLived()
    {
        // a flood of address announcements for hosts no SRV targets
        var flood = Enumerable.Range(0, MdnsBrowseSession.MaxPendingHosts + 20)
            .Select(i => (DnsResourceRecord)Address(DnsName.Parse($"host{i}.local"), "192.168.1.50"))
            .ToArray();
        this.Receive(flood);

        // past the cap they were never cached: a late SRV for one of them still has to ask for its address
        var late = DnsName.Parse($"host{MdnsBrowseSession.MaxPendingHosts + 5}.local");
        this.Receive(Ptr("Late"), Srv("Late", late), Txt("Late"));
        var query = this.session.BuildResolveQuery();
        Assert.NotNull(query);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.A && x.Name.Equals(late));

        // and the ones within the cap are dropped once the resolve window passes with no SRV
        this.clock.Advance(TimeSpan.FromSeconds(6));
        this.session.Sweep();
        this.Receive(Ptr("Early"), Srv("Early", DnsName.Parse("host0.local")), Txt("Early"));
        this.Drain();
        query = this.session.BuildResolveQuery();
        Assert.NotNull(query);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.A && x.Name.Equals(DnsName.Parse("host0.local")));
    }


    [Fact]
    public void AGoodbyedInstancesHostAddressesDoNotOutliveTheResolveWindow()
    {
        var other = DnsName.Parse("other.local");
        this.Receive(Ptr("Living Room"), Srv("Living Room", other), Txt("Living Room"), Address(other, "192.168.1.30"));
        this.Drain();

        this.Receive(Goodbye(Ptr("Living Room")));
        this.Drain();

        // the first sweep after the goodbye starts the grace, the one after the resolve window ends it
        this.session.Sweep();
        this.clock.Advance(TimeSpan.FromSeconds(6));
        this.session.Sweep();

        // a new instance on the same host has to ask for the address again - it was not kept
        this.Receive(Ptr("Kitchen"), Srv("Kitchen", other), Txt("Kitchen"));
        var query = this.session.BuildResolveQuery();
        Assert.NotNull(query);
        Assert.Contains(query.Questions, x => x.Type == DnsRecordType.A && x.Name.Equals(other));
    }


    static PtrRecord Goodbye(PtrRecord record) => new() { Name = record.Name, Target = record.Target, Ttl = 0 };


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
