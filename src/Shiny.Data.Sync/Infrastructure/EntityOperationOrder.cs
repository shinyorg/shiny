using System;
using System.Collections.Generic;
using System.Linq;

namespace Shiny.Data.Sync.Infrastructure;


/// <summary>
/// Per-entity ordering of the outbox. Operations for one entity (same endpoint, same entity identifier) must reach
/// the server in the order they were queued, so only the oldest queued operation of an entity - its head - may be
/// sent. The next one goes once the head has left the outbox (sent, failed permanently, canceled, or resolved by a
/// conflict). A head waiting out a retry keeps holding the rest back, so a retried older change can never land on top
/// of a newer one. Same semantics as <see cref="HttpClientDataSyncProcess"/>'s sequential outbox loop.
/// </summary>
internal static class EntityOperationOrder
{
    /// <summary>
    /// Creation order, with the identifier as a tie-break so exactly one op is the head even when two share a
    /// <see cref="SyncOperation.CreatedAt"/>.
    /// </summary>
    public static int Compare(SyncOperation a, SyncOperation b)
    {
        var result = a.CreatedAt.CompareTo(b.CreatedAt);
        if (result == 0)
            result = string.CompareOrdinal(a.Identifier, b.Identifier);
        return result;
    }


    /// <summary>
    /// True when <paramref name="op"/> and <paramref name="other"/> target the same entity on the same endpoint.
    /// </summary>
    public static bool IsSameEntity(SyncOperation op, SyncOperation other)
        => op.EndpointKey == other.EndpointKey && op.EntityIdentifier == other.EntityIdentifier;


    /// <summary>
    /// True when no other queued op for the same entity was queued before <paramref name="op"/>.
    /// </summary>
    public static bool IsHead(IEnumerable<SyncOperation> outbox, SyncOperation op)
        => !outbox.Any(x =>
            !x.Identifier.Equals(op.Identifier, StringComparison.InvariantCultureIgnoreCase) &&
            IsSameEntity(op, x) &&
            Compare(x, op) < 0
        );


    /// <summary>
    /// The head of every entity in the outbox, in creation order.
    /// </summary>
    public static IReadOnlyList<SyncOperation> Heads(IEnumerable<SyncOperation> outbox)
        => outbox
            .GroupBy(x => (x.EndpointKey, x.EntityIdentifier))
            .Select(g => g.Aggregate((min, x) => Compare(x, min) < 0 ? x : min))
            .OrderBy(x => x.CreatedAt)
            .ThenBy(x => x.Identifier, StringComparer.Ordinal)
            .ToList();


    /// <summary>
    /// The op that becomes sendable once <paramref name="removed"/> has left the outbox: the oldest remaining op for
    /// the same entity, or null when none remain.
    /// </summary>
    public static SyncOperation? NextFor(IEnumerable<SyncOperation> outbox, SyncOperation removed)
        => outbox
            .Where(x =>
                !x.Identifier.Equals(removed.Identifier, StringComparison.InvariantCultureIgnoreCase) &&
                IsSameEntity(removed, x)
            )
            .Aggregate((SyncOperation?)null, (min, x) => min == null || Compare(x, min) < 0 ? x : min);
}
