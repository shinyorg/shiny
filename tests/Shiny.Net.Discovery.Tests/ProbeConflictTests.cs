using Shiny.Net.Discovery.Managed;
using Shiny.Net.Discovery.Managed.Dns;
// .NET 11 added System.Net.SrvRecord/TxtRecord - these names mean the mDNS wire records
using SrvRecord = Shiny.Net.Discovery.Managed.Dns.SrvRecord;
using TxtRecord = Shiny.Net.Discovery.Managed.Dns.TxtRecord;
using Xunit;

namespace Shiny.Net.Discovery.Tests;


/// <summary>
/// What a publication hears while probing for its name: its own probe come back (even with the
/// transaction id rewritten) is never a rival, two probers settle by the RFC 6762 tiebreak, and
/// only an answer with other records claims the name.
/// </summary>
public class ProbeConflictTests
{
    static readonly DnsName name = new("Studio", "_notcholink", "_tcp", "local");
    static readonly DnsName host = new("studio-pc", "local");


    static IReadOnlyList<DnsResourceRecord> Records(ushort port, DnsName? target = null) =>
    [
        new SrvRecord { Name = name, Ttl = 120, CacheFlush = true, Port = port, Target = target ?? host },
        new TxtRecord { Name = name, Ttl = 4500, CacheFlush = true, Data = [5, (byte)'i', (byte)'d', (byte)'=', (byte)'a', (byte)'b'] }
    ];


    /// <summary>A message as it arrives: written and parsed again, so names and data are as heard.</summary>
    static DnsMessage Heard(DnsMessage message) => DnsMessage.Parse(message.ToArray());


    static DnsMessage Probe(ushort id, IReadOnlyList<DnsResourceRecord> records)
    {
        var probe = DnsMessage.CreateQuery(id);
        probe.Questions.Add(new DnsQuestion { Name = name, Type = DnsRecordType.ANY, UnicastResponse = true });
        probe.Authorities.AddRange(records);
        return Heard(probe);
    }


    static DnsMessage Response(IEnumerable<DnsResourceRecord> records)
    {
        var response = DnsMessage.CreateResponse();
        response.Answers.AddRange(records);
        return Heard(response);
    }


    [Fact]
    public void OurOwnProbeWithItsIdRewrittenIsNoRival()
    {
        var ours = Records(47952);
        Assert.False(ProbeConflict.ProbeBeats(Probe(0, ours), name, ours));
    }


    [Fact]
    public void OfTwoProbersExactlyOneGivesWay()
    {
        var low = Records(47952);
        var high = Records(47953);

        Assert.True(ProbeConflict.ProbeBeats(Probe(1, high), name, low));
        Assert.False(ProbeConflict.ProbeBeats(Probe(2, low), name, high));
    }


    [Fact]
    public void AProbeForAnotherNameIsNoRival()
    {
        var other = new DnsName("Kitchen", "_notcholink", "_tcp", "local");
        var probe = DnsMessage.CreateQuery(3);
        probe.Authorities.Add(new SrvRecord { Name = other, Ttl = 120, Port = 9999, Target = host });

        Assert.False(ProbeConflict.ProbeBeats(Heard(probe), name, Records(47952)));
    }


    [Fact]
    public void AnAnswerWithOurOwnRecordsIsNoClaim()
    {
        var ours = Records(47952);
        Assert.False(ProbeConflict.ResponseClaims(Response(ours), name, ours));
    }


    [Fact]
    public void AGoodbyeIsNoClaim()
    {
        var goodbye = new SrvRecord { Name = name, Ttl = 0, Port = 1234, Target = new DnsName("other", "local") };
        Assert.False(ProbeConflict.ResponseClaims(Response([goodbye]), name, Records(47952)));
    }


    [Fact]
    public void AnAnswerFromAnotherHostClaimsTheName()
    {
        var theirs = Records(47952, new DnsName("other-pc", "local"));
        Assert.True(ProbeConflict.ResponseClaims(Response(theirs), name, Records(47952)));
    }


    [Fact]
    public void TheTiebreakComparesTheLongerSetAsLater()
    {
        var ours = Records(47952);
        // TXT (16) sorts before SRV (33): the TXT alone runs out first
        Assert.True(ProbeConflict.Compare(ours, ours.Skip(1).ToList()) > 0);
        Assert.Equal(0, ProbeConflict.Compare(ours, Records(47952)));
    }
}
