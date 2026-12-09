using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Risk;
using Vessel.Application.Sizing;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Markets;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>trk #190: one Play ledger and completeness rule, built from stored facts, for open risk, sizing and Review.</summary>
public sealed class PlayLedgerBuilderTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-09T10:00:00Z");
    private readonly Account account = new(Guid.NewGuid(), Guid.NewGuid(), "hyperliquid", "Trading", TradingMode.Real);

    private Play Open()
    {
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("hyperliquid", "BTC"), InstrumentSource.Venue,
            PlayDocuments.Serialize(TestPlays.Plan()), At);
        play.MarkPlanned(At);
        play.MarkOpen("Entry.", At.AddMinutes(1));
        return play;
    }

    private ImportedOrder Order(string id, string side, decimal? size = 1m, string status = "filled") => new()
    {
        Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ContractId = "BTC", ExternalOrderId = id, Side = side,
        OrderType = "Limit", OriginalSize = size, RemainingSize = status == "filled" ? 0m : size, Status = status, VenueStatus = status,
        PlacedAtUtc = At, StatusAtUtc = At, ObservedAtUtc = At,
    };

    private ImportedFill Fill(string id, string order, string side, string effect, decimal quantity, decimal price, int minutes) => new()
    {
        Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ContractId = "BTC", SourceFillId = id, Side = side,
        Direction = effect, PositionEffect = effect, Price = price, Quantity = quantity, Fee = 0.01m, FeeToken = "USDC", ClosedPnlUsd = 0m,
        OccurredAtUtc = At.AddMinutes(minutes), ExternalOrderId = order, TransactionHash = "hash",
    };

    private static PlayOrderLink Link(Play play, ImportedOrder order, OrderLinkRole role, OrderLinkState state = OrderLinkState.Linked) =>
        new(play, order, role, role == OrderLinkRole.Exit ? null : "entry-1", role is OrderLinkRole.Stop ? "stop-1" : null, state,
            OrderLinkSource.Owner, At);

    [Fact]
    public void A_complete_ledger_has_every_linked_fill_and_nothing_missing()
    {
        var play = Open();
        var (entry, stop) = (Order("21", "buy"), Order("22", "sell"));
        var fills = new[]
        {
            Fill("e1", "21", "buy", "open", 0.4m, 100m, 1), Fill("e2", "21", "buy", "open", 0.6m, 101m, 2),
            Fill("s1", "22", "sell", "close", 1m, 95m, 5),
        };
        // A Suggested link is no link yet, and another Play's link is not this Play's.
        var other = Open();
        var facts = new PlayLedgerFacts([Link(play, entry, OrderLinkRole.Entry), Link(play, stop, OrderLinkRole.Stop),
            Link(play, Order("23", "sell"), OrderLinkRole.Exit, OrderLinkState.Suggested), Link(other, Order("24", "buy"), OrderLinkRole.Entry)],
            [entry, stop], fills, []);

        var result = PlayLedgerBuilder.Build(play.Id, facts);

        Assert.True(result.Complete);
        Assert.Empty(result.UnallocatedOrders);
        Assert.Equal(["e1", "e2", "s1"], result.Ledger.All.Select(f => f.Fill.SourceFillId));
        Assert.Equal([OrderLinkRole.Entry, OrderLinkRole.Entry, OrderLinkRole.Stop], result.Ledger.All.Select(f => f.Role));
        Assert.False(result.Ledger.Allocated);
        var risk = OpenRiskLedger.Linked(play, result, null);
        Assert.Null(risk.Problem);
        Assert.Equal(3, risk.Executions.Count);
        var stopOrder = Assert.Single(risk.StopOrders!);
        Assert.Equal(("entry-1", "stop-1", "filled", 1m), (stopOrder.EntryId, stopOrder.LevelId, stopOrder.Status, stopOrder.Executed));
        Assert.True(ExecutionIntegrity.Settled(new ClosedPlayFacts(play, [], result.Ledger.All, result.IncompleteOrders)));
        // Every named Play gets a ledger: an unlinked one an empty, complete one; the other Play's order is not in these facts.
        var unlinked = Guid.NewGuid();
        var all = PlayLedgerBuilder.Build([play.Id, other.Id, unlinked], facts);
        Assert.Equal(3, all.Count);
        Assert.True(all[unlinked].Complete);
        Assert.Empty(all[unlinked].Ledger.All);
        Assert.False(all[other.Id].Complete);
    }

    [Fact]
    public void A_filled_order_short_of_its_size_leaves_the_ledger_incomplete_by_its_venue_order_ID()
    {
        var play = Open();
        var entry = Order("21", "buy", 2m);
        var result = PlayLedgerBuilder.Build(play.Id, new([Link(play, entry, OrderLinkRole.Entry)], [entry],
            [Fill("e1", "21", "buy", "open", 1m, 100m, 1)], []));

        Assert.Equal(["21"], result.IncompleteOrders);
        Assert.Single(result.Ledger.All);
        Assert.Equal(OpenRiskCalculator.MissingExecutions, OpenRiskLedger.Linked(play, result, null).Problem);
    }

    [Fact]
    public void A_linked_order_that_is_not_stored_leaves_the_ledger_incomplete_never_an_empty_settled_list()
    {
        // The database keeps a linked order (a restricting foreign key), so this is the guard: open risk and sizing/Review
        // agree that the Play's executions are not all known.
        var play = Open();
        var entry = Order("21", "buy");
        var exit = Order("22", "sell");
        var facts = new PlayLedgerFacts([Link(play, entry, OrderLinkRole.Entry), Link(play, exit, OrderLinkRole.Exit)], [entry],
            [Fill("e1", "21", "buy", "open", 1m, 100m, 1)], []);

        var result = PlayLedgerBuilder.Build(play.Id, facts);

        Assert.False(result.Complete);
        Assert.Equal([exit.Id.ToString("D")], result.IncompleteOrders);
        Assert.Null(result.Orders.Single(o => o.Link.ImportedOrderId == exit.Id).Order);
        Assert.Equal(["e1"], result.Ledger.All.Select(f => f.Fill.SourceFillId));
        Assert.Equal(OpenRiskCalculator.MissingExecutions, OpenRiskLedger.Linked(play, result, null).Problem);
        Assert.False(ExecutionIntegrity.Settled(new ClosedPlayFacts(play, [], result.Ledger.All, result.IncompleteOrders)));
    }

    [Fact]
    public void Allocated_fills_count_through_each_Play_s_own_line_and_an_unallocated_split_order_holds_the_result()
    {
        var (a, b) = (Open(), Open());
        var entry = Order("21", "buy");
        var exit = Order("23", "sell", 3m);
        var entryFill = Fill("e1", "21", "buy", "open", 1m, 100m, 1);
        var shared = Fill("x1", "23", "sell", "close", 3m, 105m, 5);
        var (allocation, _) = FillAllocation.Create(shared, AllocationReason.SharedClose, "Both.",
            [new(a.Id, "long", AllocationRole.Exit, null, 1m), new(b.Id, "long", AllocationRole.Exit, null, 2m)], At);
        var facts = new PlayLedgerFacts([Link(a, entry, OrderLinkRole.Entry), Link(a, exit, OrderLinkRole.Exit)], [entry, exit],
            [entryFill, shared], [new(allocation, shared, exit, false)]);

        var ledgers = PlayLedgerBuilder.Build([a.Id, b.Id], facts);

        Assert.Equal([("e1", 1m, false), ("x1", 1m, true)], ledgers[a.Id].Ledger.Own.Select(f => (f.Fill.SourceFillId, f.Fill.Quantity, f.Allocated)));
        // B has no link to the order: its line reaches it as an unplanned exit.
        var reached = Assert.Single(ledgers[b.Id].Ledger.Own);
        Assert.Equal((OrderLinkRole.Exit, 2m), (reached.Role, reached.Fill.Quantity));
        Assert.True(ledgers[a.Id].Complete && ledgers[b.Id].Complete);

        // Known missing executions on the line's order make each Play on the lines incomplete, linked or not.
        var missing = facts with { Allocations = [new(allocation, shared, exit, true)] };
        Assert.Equal(["23"], PlayLedgerBuilder.Build(b.Id, missing).IncompleteOrders);

        // A flip's entry line splits its order: the order's other executions wait for an allocation, and risk is unknown.
        var flipFill = Fill("f1", "23", "sell", ExecutionFacts.Flip, 3m, 105m, 5);
        var (flip, _) = FillAllocation.Create(flipFill, AllocationReason.Flip, "Reversed.",
            [new(a.Id, "long", AllocationRole.Exit, null, 1m), new(b.Id, "short", AllocationRole.Entry, "entry-1", 2m)], At);
        var split = facts with { Fills = [entryFill, flipFill], Allocations = [new(flip, flipFill, exit, false) { UnallocatedOrderFills = 1 }] };
        var held = PlayLedgerBuilder.Build(b.Id, split);
        Assert.Equal(["23"], held.UnallocatedOrders);
        Assert.Equal(OpenRiskCalculator.UnallocatedExecution, OpenRiskLedger.Linked(b, held, null).Problem);
    }

    [Fact]
    public void A_scratch_and_a_cancelled_order_are_complete()
    {
        var play = Open();
        var (entry, exit, cancelled) = (Order("21", "buy"), Order("22", "sell"), Order("25", "sell", 1m, "canceled"));
        // A scratch: in and out at the same price; a cancelled stop with no execution proves nothing missing.
        var facts = new PlayLedgerFacts([Link(play, entry, OrderLinkRole.Entry), Link(play, exit, OrderLinkRole.Exit),
            Link(play, cancelled, OrderLinkRole.Stop)], [entry, exit, cancelled],
            [Fill("e1", "21", "buy", "open", 1m, 100m, 1), Fill("x1", "22", "sell", "close", 1m, 100m, 2)], []);

        var result = PlayLedgerBuilder.Build(play.Id, facts);

        Assert.True(result.Complete);
        Assert.Equal(2, result.Ledger.All.Count);
        Assert.True(ExecutionIntegrity.Settled(new ClosedPlayFacts(play, [], result.Ledger.All, result.IncompleteOrders)));
        var stop = Assert.Single(OpenRiskLedger.Linked(play, result, null).StopOrders!);
        Assert.Equal(("canceled", 0m), (stop.Status, stop.Executed));
    }
}
