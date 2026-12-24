using System;
using System.Linq;
using Shiny.Data.Sync.Infrastructure;
using Xunit;

namespace Shiny.Data.Sync.Tests;


public class EntityOperationOrderTests
{
    static readonly DateTimeOffset BaseTime = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);


    static SyncOperation Op(string id, string entity, int order, SyncVerb verb = SyncVerb.Update, string endpoint = "Endpoint", DateTimeOffset? nextAttemptAt = null)
        => new(id, endpoint, entity, verb, "{}", SyncOperationState.Pending, BaseTime.AddSeconds(order), 0, null, nextAttemptAt);


    [Fact]
    public void OldestOpForEntity_IsHead()
    {
        var create = Op("create", "a", 1, SyncVerb.Create);
        var update = Op("update", "a", 2);
        var outbox = new[] { update, create };

        Assert.True(EntityOperationOrder.IsHead(outbox, create));
        Assert.False(EntityOperationOrder.IsHead(outbox, update));
    }


    [Fact]
    public void LaterOp_IsHeldBack_WhileEarlierOpWaitsOutRetry()
    {
        // the earlier op stays queued during its backoff - the newer change must not overtake it
        var retrying = Op("old", "a", 1, nextAttemptAt: BaseTime.AddMinutes(5));
        var newer = Op("new", "a", 2);

        Assert.False(EntityOperationOrder.IsHead(new[] { retrying, newer }, newer));
    }


    [Fact]
    public void OtherEntities_AreNotHeldBack()
    {
        var a = Op("a1", "a", 1);
        var b = Op("b1", "b", 2);

        Assert.True(EntityOperationOrder.IsHead(new[] { a, b }, b));
    }


    [Fact]
    public void SameEntityIdOnOtherEndpoint_IsNotHeldBack()
    {
        var first = Op("op1", "1", 1, endpoint: "Customers");
        var second = Op("op2", "1", 2, endpoint: "Orders");

        Assert.True(EntityOperationOrder.IsHead(new[] { first, second }, second));
    }


    [Fact]
    public void OpNotInOutbox_IsHead_WhenNothingEarlierQueued()
    {
        var op = Op("op1", "a", 1);

        Assert.True(EntityOperationOrder.IsHead(Array.Empty<SyncOperation>(), op));
    }


    [Fact]
    public void SameCreatedAt_ExactlyOneIsHead()
    {
        var x = Op("x", "a", 1);
        var y = Op("y", "a", 1);
        var outbox = new[] { x, y };

        var heads = outbox.Count(op => EntityOperationOrder.IsHead(outbox, op));
        Assert.Equal(1, heads);
    }


    [Fact]
    public void Heads_ReturnsOldestPerEntity_InCreationOrder()
    {
        var outbox = new[]
        {
            Op("b2", "b", 4),
            Op("a2", "a", 3),
            Op("b1", "b", 2),
            Op("a1", "a", 1),
            Op("c1", "c", 5)
        };

        var heads = EntityOperationOrder.Heads(outbox).Select(x => x.Identifier).ToArray();

        Assert.Equal(new[] { "a1", "b1", "c1" }, heads);
    }


    [Fact]
    public void NextFor_ReturnsOldestRemainingOpForEntity()
    {
        var removed = Op("op1", "a", 1);
        var outbox = new[]
        {
            Op("op3", "a", 3),
            Op("op2", "a", 2),
            Op("other", "b", 0)
        };

        var next = EntityOperationOrder.NextFor(outbox, removed);

        Assert.Equal("op2", next?.Identifier);
    }


    [Fact]
    public void NextFor_IgnoresTheRemovedOpIfStillListed()
    {
        var removed = Op("op1", "a", 1);
        var outbox = new[] { removed, Op("op2", "a", 2) };

        Assert.Equal("op2", EntityOperationOrder.NextFor(outbox, removed)?.Identifier);
    }


    [Fact]
    public void NextFor_NoneLeft_ReturnsNull()
    {
        var removed = Op("op1", "a", 1);

        Assert.Null(EntityOperationOrder.NextFor(new[] { Op("other", "b", 2) }, removed));
    }
}
