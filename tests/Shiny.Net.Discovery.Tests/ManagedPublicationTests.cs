using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Shiny.Net.Discovery.Internals;
using Shiny.Net.Discovery.Managed;
using Shiny.Net.Discovery.Managed.Dns;
using AddressRecord = Shiny.Net.Discovery.Managed.Dns.AddressRecord;
using PtrRecord = Shiny.Net.Discovery.Managed.Dns.PtrRecord;
using SrvRecord = Shiny.Net.Discovery.Managed.Dns.SrvRecord;
using Xunit;

namespace Shiny.Net.Discovery.Tests;


/// <summary>
/// What the managed responder says: goodbyes only for what it owns, legacy unicast answers, and
/// answers carrying only the addresses it is given (the receiving interface's).
/// </summary>
public class ManagedPublicationTests : IDisposable
{
    static readonly DnsName Host = DnsName.Parse("mybox-shiny.local");
    static readonly DnsName TypeName = DnsName.ForServiceType("_http", "_tcp", "local");
    static readonly IPAddress Lan = IPAddress.Parse("192.168.1.20");

    readonly MdnsMulticastClient client = new(NullLogger.Instance);


    ManagedPublication Create(string name = "Living Room") => new(
        this.client,
        NullLogger.Instance,
        new NoopLease(),
        ServiceTypeParser.Parse("_http._tcp", "local"),
        name,
        Host,
        8080,
        TxtRecordCodec.Encode(new Dictionary<string, string>())
    );


    [Fact]
    public void ANameThatWasNeverWonGetsNoGoodbye()
        => Assert.Null(this.Create().BuildGoodbye(true, [Lan]));


    [Fact]
    public void TheHostAddressesAreOnlyWithdrawnByTheLastPublication()
    {
        var first = this.Create("One");
        var second = this.Create("Two");
        first.MarkClaimed();
        second.MarkClaimed();

        // the first one leaves while the second still advertises the host
        var lastHostUser = this.client.ReleaseHostRecordUser();
        Assert.False(lastHostUser);

        var goodbye = first.BuildGoodbye(lastHostUser, [Lan])!;
        Assert.All(goodbye.Answers, x => Assert.True(x.IsGoodbye));
        Assert.Contains(goodbye.Answers, x => x is PtrRecord);
        Assert.Contains(goodbye.Answers, x => x is SrvRecord);
        Assert.DoesNotContain(goodbye.Answers, x => x is AddressRecord);

        // now the second leaves, and it is the last
        lastHostUser = this.client.ReleaseHostRecordUser();
        Assert.True(lastHostUser);
        var last = second.BuildGoodbye(lastHostUser, [Lan])!;
        Assert.Contains(last.Answers, x => x is AddressRecord { IsGoodbye: true });
    }


    [Fact]
    public void AnAnswerCarriesOnlyTheAddressesItIsGiven()
    {
        var response = this.Create().BuildResponse(true, true, [Lan], null);
        var address = Assert.Single(response.Answers.OfType<AddressRecord>());
        Assert.Equal(Lan, address.Address);
    }


    [Fact]
    public void AQueryFromAPortOtherThan5353IsLegacy()
    {
        Assert.True(ManagedPublication.IsLegacyQuery(new IPEndPoint(Lan, 54321)));
        Assert.False(ManagedPublication.IsLegacyQuery(new IPEndPoint(Lan, 5353)));
    }


    [Fact]
    public void ALegacyQueryFromOffLinkIsIgnored()
    {
        static bool OnLink(IPAddress x) => x.Equals(Lan);
        var offLink = IPAddress.Parse("203.0.113.9");

        Assert.True(ManagedPublication.AcceptsQueryFrom(new IPEndPoint(Lan, 54321), OnLink));
        Assert.False(ManagedPublication.AcceptsQueryFrom(new IPEndPoint(offLink, 54321), OnLink));

        // from 5353 the answer is multicast, which never leaves the link
        Assert.True(ManagedPublication.AcceptsQueryFrom(new IPEndPoint(offLink, 5353), OnLink));
    }


    [Fact]
    public void TheHostRecordsAreInUseWhileAnyPublicationHoldsThem()
    {
        var first = this.Create("One");
        Assert.False(this.client.HasHostRecordUsers);
        first.MarkClaimed();
        Assert.True(this.client.HasHostRecordUsers);

        // released, then another publication claims the host before the goodbye is built
        this.client.ReleaseHostRecordUser();
        this.Create("Two").MarkClaimed();

        var goodbye = first.BuildGoodbye(!this.client.HasHostRecordUsers, [Lan])!;
        Assert.DoesNotContain(goodbye.Answers, x => x is AddressRecord);
    }


    [Fact]
    public void ALegacyAnswerIsAConventionalDnsAnswer()
    {
        var query = DnsMessage.CreateQuery(0x1234);
        query.Questions.Add(new DnsQuestion { Name = TypeName, Type = DnsRecordType.PTR });

        var response = this.Create().BuildLegacyResponse(query, true, false, false, [Lan]);

        Assert.True(response.IsResponse);
        Assert.Equal(0x1234, response.Id);
        var question = Assert.Single(response.Questions);
        Assert.Equal(TypeName, question.Name);

        // the PTR answers the question; what it points at is additional data
        Assert.IsType<PtrRecord>(Assert.Single(response.Answers));
        Assert.Contains(response.Additionals, x => x is SrvRecord);
        Assert.Contains(response.Additionals, x => x is AddressRecord);

        var records = response.Answers.Concat(response.Additionals).ToList();
        Assert.All(records, x => Assert.False(x.CacheFlush));
        Assert.All(records, x => Assert.True(x.Ttl <= 10));

        // and it survives the wire
        var parsed = DnsMessage.Parse(response.ToArray());
        Assert.Equal(0x1234, parsed.Id);
        Assert.Single(parsed.Questions);
    }


    sealed class NoopLease : IDisposable
    {
        public void Dispose() { }
    }


    public void Dispose() => this.client.Dispose();
}
