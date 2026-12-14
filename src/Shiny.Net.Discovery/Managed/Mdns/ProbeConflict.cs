using Shiny.Net.Discovery.Managed.Dns;

namespace Shiny.Net.Discovery.Managed;


/// <summary>
/// Decides whether something heard while probing for a name means somebody else has it, by what
/// it says rather than who sent it. A probe can come back with a different transaction id - an
/// mDNS reflector, a Wi-Fi access point's Bonjour gateway or a virtual switch can rebuild the
/// packet, and RFC 6762 wants that id zero anyway - so the id alone can't tell our own probe from
/// a rival's. Taking our own probe for a rival made every name look taken and publishing failed
/// after the last rename.
/// </summary>
static class ProbeConflict
{
    /// <summary>
    /// A response holds the name when it answers for it with records other than ours. A goodbye
    /// (TTL 0) is the name being let go, and records identical to ours are our own, echoed or
    /// cached (a sleep proxy, a reflector, our last run's announcement).
    /// </summary>
    public static bool ResponseClaims(DnsMessage response, DnsName name, IReadOnlyList<DnsResourceRecord> ours)
    {
        var theirs = response.Answers
            .Concat(response.Additionals)
            .Where(x => x.Name.Equals(name) && !x.IsGoodbye)
            .ToList();

        return theirs.Any(x => !ours.Any(o => o.Type == x.Type && o.RData().AsSpan().SequenceEqual(x.RData())));
    }


    /// <summary>
    /// A simultaneous probe for the name, by the tiebreak of RFC 6762 section 8.2: the proposed
    /// records are compared, lexicographically later wins, and identical data is no conflict at
    /// all (it is our own probe come back). So two probers for one name never both give way -
    /// which, renaming in lockstep, made both run out of names.
    /// </summary>
    public static bool ProbeBeats(DnsMessage query, DnsName name, IReadOnlyList<DnsResourceRecord> ours)
    {
        var theirs = query.Authorities.Where(x => x.Name.Equals(name)).ToList();
        if (theirs.Count == 0)
            return false;

        return Compare(theirs, ours) > 0;
    }


    /// <summary>
    /// RFC 6762 section 8.2.1: both sets sorted by class, type and RDATA, compared pairwise; the
    /// first difference decides, and if one set runs out first the longer one is later.
    /// </summary>
    public static int Compare(IReadOnlyList<DnsResourceRecord> a, IReadOnlyList<DnsResourceRecord> b)
    {
        var left = Sorted(a);
        var right = Sorted(b);
        var count = Math.Min(left.Count, right.Count);
        var differing = Enumerable.Range(0, count)
            .Select(i => CompareRecord(left[i], right[i]))
            .FirstOrDefault(x => x != 0);

        return differing != 0 ? differing : left.Count.CompareTo(right.Count);
    }


    static List<(DnsResourceRecord Record, byte[] Data)> Sorted(IReadOnlyList<DnsResourceRecord> records)
        => records
            .Select(x => (Record: x, Data: x.RData()))
            .Order(Comparer<(DnsResourceRecord Record, byte[] Data)>.Create((x, y) => CompareRecord(x, y)))
            .ToList();


    static int CompareRecord((DnsResourceRecord Record, byte[] Data) x, (DnsResourceRecord Record, byte[] Data) y)
    {
        // the cache flush bit is not part of the class here (section 8.2.1)
        var byClass = ((ushort)x.Record.Class).CompareTo((ushort)y.Record.Class);
        if (byClass != 0)
            return byClass;

        var byType = ((ushort)x.Record.Type).CompareTo((ushort)y.Record.Type);
        return byType != 0 ? byType : x.Data.AsSpan().SequenceCompareTo(y.Data);
    }
}
