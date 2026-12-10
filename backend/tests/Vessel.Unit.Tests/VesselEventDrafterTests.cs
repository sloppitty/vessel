using Vessel.Application.Common;
using Vessel.Application.Events;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Markets;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>trk #191: the event rules of mutation capture, decided in Application from the changes and the Play ledger.</summary>
public sealed class VesselEventDrafterTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-09T10:00:00Z");
    private static readonly DateTimeOffset Detected = At.AddHours(1);
    private readonly Account account = new(Guid.NewGuid(), Guid.NewGuid(), "hyperliquid", "Trading", TradingMode.Real);
    private readonly VesselEventDraftContext context = new(Guid.NewGuid(), "monitor", Detected,
        (occurred, detected) => detected - occurred > TimeSpan.FromMinutes(20) ? "late" : "timely");

    private Play Planned(InstrumentSource source = InstrumentSource.Venue, TradingMode mode = TradingMode.Real)
    {
        var owner = mode == account.TradingMode ? account : new Account(Guid.NewGuid(), account.OwnerId, "hyperliquid", "Paper", mode);
        var play = new Play(Guid.NewGuid(), owner, new PerpetualInstrument("hyperliquid", "BTC"), source,
            PlayDocuments.Serialize(TestPlays.Plan()), At);
        play.MarkPlanned(At);
        return play;
    }

    private ImportedOrder Order(string id, string side, string status = "filled", decimal size = 1m) => new()
    {
        Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ContractId = "BTC", ExternalOrderId = id, Side = side,
        OrderType = "Limit", OriginalSize = size, RemainingSize = status == "filled" ? 0m : 1m, Status = status, VenueStatus = status,
        PlacedAtUtc = At, StatusAtUtc = At, ObservedAtUtc = At,
    };

    private ImportedFill Fill(string id, string order, string side, string effect, decimal quantity, int minutes, bool backfilled = false) => new()
    {
        Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ContractId = "BTC", SourceFillId = id, Side = side,
        Direction = effect, PositionEffect = effect, Price = 100m, Quantity = quantity, Fee = 0.01m, FeeToken = "USDC", ClosedPnlUsd = 2m,
        OccurredAtUtc = At.AddMinutes(minutes), ExternalOrderId = order, TransactionHash = "hash", Backfilled = backfilled,
    };

    private static PlayOrderLink Link(Play play, ImportedOrder order, OrderLinkRole role) =>
        new(play, order, role, role == OrderLinkRole.Exit ? null : "entry-1", role is OrderLinkRole.Stop ? "stop-1" : null,
            OrderLinkState.Linked, OrderLinkSource.Owner, At);

    private static OrderLinkChange Change(PlayOrderLink link, string? previous, string current, OrderLinkSource source) =>
        new(Guid.NewGuid(), link.Id, link.AccountId, link.PlayId, link.ImportedOrderId, link.Role, link.EntryId, link.LevelId,
            previous, current, source, At);

    [Fact]
    public void A_suggestion_needs_confirmation_and_other_link_changes_are_keyed_by_their_change()
    {
        var play = Planned();
        var order = Order("21", "buy");
        var link = Link(play, order, OrderLinkRole.Entry);

        var suggested = Change(link, null, "suggested", OrderLinkSource.Automatic);
        var draft = VesselEventDrafter.LinkChanged(suggested, order, "hyperliquid", "BTC", OrderLinkState.Linked, context);
        Assert.Equal(("link.needs-confirmation", $"link:{link.Id}:suggested", "warning"), (draft.Type, draft.DedupKey, draft.Severity));
        // The monitor suggested it; the link has since moved on, so the suggestion is superseded.
        Assert.Equal(("monitor", "superseded", "late"), (draft.Source.Trigger, draft.Relevance, draft.Timeliness));
        Assert.Equal(["21"], draft.Source.OrderIds!);
        Assert.Equal(new VesselEventSubject(account.Id, "hyperliquid", "BTC", play.Id, "entry-1"), draft.Subject);

        var confirmed = Change(link, "suggested", "linked", OrderLinkSource.Owner);
        draft = VesselEventDrafter.LinkChanged(confirmed, order, "hyperliquid", "BTC", OrderLinkState.Linked, context);
        Assert.Equal(("execution.link-changed", $"link-change:{confirmed.ChangeId}", "info"), (draft.Type, draft.DedupKey, draft.Severity));
        Assert.Equal(("owner", "current"), (draft.Source.Trigger, draft.Relevance));
        Assert.Equal("suggested", draft.Data.GetProperty("previous").GetString());

        // A deleted link ends unlinked.
        var removed = Change(link, "linked", "unlinked", OrderLinkSource.Owner);
        Assert.Equal("current", VesselEventDrafter.LinkChanged(removed, order, "hyperliquid", "BTC", null, context).Relevance);
    }

    [Fact]
    public void Affected_orders_are_distinct_and_ordered_by_account_external_ID_and_contract()
    {
        var other = Guid.Empty;
        var order = Order("b", "buy");
        var affected = VesselEventDrafter.AffectedOrders(
            [new(account.Id, "ETH", "b"), new(account.Id, "BTC", "c"), new(other, "BTC", "z"), new(account.Id, "BTC", "b")], [order]);
        Assert.Equal([new OrderKey(other, "BTC", "z"), new(account.Id, "BTC", "b"), new(account.Id, "ETH", "b"), new(account.Id, "BTC", "c")],
            affected);
    }

    [Fact]
    public void A_fill_event_announces_only_new_watched_counted_fills_and_keys_the_counted_cumulative_quantity()
    {
        var play = Planned();
        var order = Order("21", "buy", "open");
        var (old, early, late, contradicting, unclaimed) = (Fill("old", "21", "buy", "open", 0.25m, -90),
            Fill("e1", "21", "buy", "open", 0.25m, 1), Fill("e2", "21", "buy", "open", 0.5m, 2),
            Fill("c1", "21", "sell", "close", 1m, 3), Fill("e3", "21", "buy", "open", 0.125m, 4));
        var linked = new LinkedOrderFills(Link(play, order, OrderLinkRole.Entry), order, play, [old, early, late, contradicting, unclaimed]);
        var claimed = new HashSet<ImportedFill>([old, early, late, contradicting], ReferenceEqualityComparer.Instance);

        // Before the baseline is history; the contradicting sell is claimed but never announced; e3 was claimed earlier.
        var announced = VesselEventDrafter.AnnouncedFills(linked, claimed, At);
        Assert.Equal(["e1", "e2"], announced.Select(f => f.SourceFillId));

        var draft = VesselEventDrafter.Filled(linked, announced, "hyperliquid", context);
        Assert.Equal(("execution.filled", $"order:{account.Id}:{order.Id}:filled:1.125", "info"), (draft.Type, draft.DedupKey, draft.Severity));
        Assert.Equal((At.AddMinutes(2), "current"), (draft.OccurredAt, draft.Relevance));
        Assert.Equal(["e1", "e2"], draft.Source.FillIds!);
        Assert.Equal(("0.75", "1.125"), (draft.Data.GetProperty("filledQuantity").GetString(), draft.Data.GetProperty("cumulativeQuantity").GetString()));

        // A retrospective Play links history: nothing is announced.
        var retro = Play.Retrospective(Guid.NewGuid(), account, new("hyperliquid", "BTC"), PlayDocuments.Serialize(TestPlays.Plan()),
            At, At.AddMinutes(5), "Retrospective");
        Assert.Empty(VesselEventDrafter.AnnouncedFills(linked with { Play = retro }, claimed, At));
    }

    [Fact]
    public void A_stop_fill_warns_and_a_fill_on_a_closed_Play_is_superseded()
    {
        var play = Planned();
        var entry = Order("21", "buy");
        play.MarkOpen("Entry.", At.AddMinutes(1));
        play.MarkClosed("Stopped.", At.AddMinutes(3));
        var stop = Order("22", "sell");
        var fill = Fill("s1", "22", "sell", "close", 1m, 3);
        var linked = new LinkedOrderFills(Link(play, stop, OrderLinkRole.Stop), stop, play, [fill]);
        var draft = VesselEventDrafter.Filled(linked, [fill], "hyperliquid", context);
        Assert.Equal(("warning", "superseded"), (draft.Severity, draft.Relevance));
        Assert.Equal(new VesselEventSubject(account.Id, "hyperliquid", "BTC", play.Id, "entry-1", "stop-1"), draft.Subject);
        Assert.NotEqual(entry.Id, stop.Id);
    }

    [Fact]
    public void Status_changes_are_typed_keyed_and_given_severity_by_their_transition()
    {
        var play = Planned();
        var pause = play.Pause(At.AddMinutes(1));
        var paused = VesselEventDrafter.StatusChanged(play, pause, "hyperliquid", null, null, context);
        Assert.Equal(("play.status-changed", $"status-change:{pause.Id}", "info", "current"),
            (paused.Type, paused.DedupKey, paused.Severity, paused.Relevance));
        Assert.Equal(("planned", "paused"), (paused.Data.GetProperty("previous").GetString(), paused.Data.GetProperty("current").GetString()));

        // Opening while paused warns. Without linked entry fills the source time is the change's own.
        var open = play.MarkOpen("Entry.", At.AddMinutes(2));
        var ledger = PlayLedgerBuilder.Build(play.Id, PlayLedgerFacts.Empty);
        var opened = VesselEventDrafter.StatusChanged(play, open, "hyperliquid", ledger, null, context);
        Assert.Equal(("play.opened", $"play:{play.Id}:opened", "warning", "current"), (opened.Type, opened.DedupKey, opened.Severity, opened.Relevance));
        Assert.Equal((At.AddMinutes(2), "monitor"), (opened.OccurredAt, opened.Source.Trigger));
        // Drafted at the end of the unit, the pause the Play has since left is superseded.
        Assert.Equal("superseded", VesselEventDrafter.StatusChanged(play, pause, "hyperliquid", null, null, context).Relevance);

        // Paper status history is kept but never drafted.
        Assert.False(VesselEventDrafter.Drafts(Planned(mode: TradingMode.Paper)));
        Assert.True(VesselEventDrafter.Drafts(play));
    }

    [Fact]
    public void Status_changes_come_in_the_order_they_happened_whatever_order_the_save_reports()
    {
        // Issue #208: A opens and closes in one unit; B's clock reads its close a second before its open.
        var a = Planned();
        var b = Planned();
        var openA = a.MarkOpen("Entry.", At.AddMinutes(1));
        var closeA = a.MarkClosed("Exit.", At.AddMinutes(1));
        var openB = b.MarkOpen("Entry.", At);
        var closeB = b.MarkClosed("Exit.", At.AddSeconds(-1));
        // Each Play follows its versions; across Plays the earlier change comes first.
        PlayStatusChange[] expected = [openB, closeB, openA, closeA];
        foreach (var reported in new[] { new[] { closeA, openA, closeB, openB }, [openA, closeA, openB, closeB], [closeB, closeA, openB, openA] })
            Assert.Equal(expected, VesselEventDrafter.StatusChangeOrder(reported));
        // Changes at one time: a Play's own versions, then the Plays by ID.
        var c = Planned();
        var d = Planned();
        var changes = new[] { c.MarkOpen("Entry.", At), c.MarkClosed("Exit.", At), d.MarkOpen("Entry.", At) };
        var ordered = VesselEventDrafter.StatusChangeOrder(changes.Reverse());
        Assert.Equal(c.Id.CompareTo(d.Id) < 0 ? changes : [changes[2], changes[0], changes[1]], ordered);
    }

    [Fact]
    public void A_venue_open_takes_the_first_entry_fill_time_and_a_backfilled_one_is_history()
    {
        var play = Planned();
        var entry = Order("21", "buy");
        var fills = new[] { Fill("e1", "21", "buy", "open", 0.5m, 1, backfilled: true), Fill("e2", "21", "buy", "open", 0.5m, 2) };
        var facts = new PlayLedgerFacts([Link(play, entry, OrderLinkRole.Entry)], [entry], fills, []);
        var open = play.MarkOpen("Entry.", At.AddMinutes(30));
        Assert.True(VesselEventDrafter.NeedsLedger(play, open));
        Assert.False(VesselEventDrafter.NeedsManualExecutions(play, open));

        var draft = VesselEventDrafter.StatusChanged(play, open, "hyperliquid", PlayLedgerBuilder.Build(play.Id, facts), null, context);
        Assert.Equal((At.AddMinutes(1), VesselEventSources.History), (draft.OccurredAt, draft.Source.Trigger));

        // An entry order known to miss executions cannot establish the first fill: the change keeps its own time.
        var missing = Order("21", "buy", size: 2m);
        var incomplete = facts with { Orders = [missing], Links = [Link(play, missing, OrderLinkRole.Entry)] };
        Assert.Equal((At.AddMinutes(30), false), VesselEventDrafter.SourceTime(play, open, PlayLedgerBuilder.Build(play.Id, incomplete)));

        // A source time after the change is clamped to it; the deciding fill still makes it history.
        var early = Planned();
        var earlyFacts = facts with { Links = [Link(early, entry, OrderLinkRole.Entry)] };
        Assert.Equal((At.AddMinutes(-5), true),
            VesselEventDrafter.SourceTime(early, early.MarkOpen("Entry.", At.AddMinutes(-5)), PlayLedgerBuilder.Build(early.Id, earlyFacts)));
    }

    [Fact]
    public void A_venue_close_takes_the_latest_exit_and_carries_the_counted_closed_result()
    {
        var play = Planned();
        var (entry, exit) = (Order("21", "buy"), Order("22", "sell"));
        var fills = new[]
        {
            Fill("e1", "21", "buy", "open", 1m, 1), Fill("x1", "22", "sell", "close", 0.5m, 4, backfilled: true),
            Fill("x2", "22", "sell", "close", 0.5m, 6, backfilled: true),
        };
        var facts = new PlayLedgerFacts([Link(play, entry, OrderLinkRole.Entry), Link(play, exit, OrderLinkRole.Exit)], [entry, exit], fills, []);
        play.MarkOpen("Entry.", At.AddMinutes(1));
        var close = play.MarkClosed("Exited.", At.AddMinutes(20));
        Assert.Equal("play.closed", VesselEventDrafter.StatusType(close));

        var draft = VesselEventDrafter.StatusChanged(play, close, "hyperliquid", PlayLedgerBuilder.Build(play.Id, facts), null, context);
        Assert.Equal(("play.closed", $"play:{play.Id}:closed", "info"), (draft.Type, draft.DedupKey, draft.Severity));
        Assert.Equal((At.AddMinutes(6), VesselEventSources.History), (draft.OccurredAt, draft.Source.Trigger));
        Assert.Equal(("1", "1", "6"), (draft.Data.GetProperty("enteredQuantity").GetString(), draft.Data.GetProperty("exitedQuantity").GetString(),
            draft.Data.GetProperty("closedPnlUsd").GetString()));
        Assert.True(draft.Data.GetProperty("feesComplete").GetBoolean());

        // A linked entry order that still rests keeps the close at its own time.
        var resting = Order("21", "buy", "open");
        var open = facts with { Orders = [resting, exit], Links = [Link(play, resting, OrderLinkRole.Entry), Link(play, exit, OrderLinkRole.Exit)] };
        Assert.Equal((At.AddMinutes(20), false), VesselEventDrafter.SourceTime(play, close, PlayLedgerBuilder.Build(play.Id, open)));
    }

    [Fact]
    public void A_manual_close_reads_the_manual_executions_and_keeps_the_owner_action_time()
    {
        var play = Planned(InstrumentSource.Manual);
        play.MarkOpen("Entry.", At.AddMinutes(1));
        var close = play.MarkClosed("Exited.", At.AddMinutes(20));
        Assert.False(VesselEventDrafter.NeedsLedger(play, close));
        Assert.True(VesselEventDrafter.NeedsManualExecutions(play, close));
        ManualExecution Row(string role, string side, int minutes) => new()
        {
            Id = Guid.NewGuid(), OwnerId = account.OwnerId, PlayId = play.Id, Role = role, EntryId = role == "entry" ? "entry-1" : null,
            OccurredAtUtc = At.AddMinutes(minutes), Side = side, Quantity = "1", Price = role == "entry" ? "100" : "110",
            Source = "manual", CreatedAtUtc = At, UpdatedAtUtc = At,
        };

        var draft = VesselEventDrafter.StatusChanged(play, close, "hyperliquid", null, [Row("entry", "buy", 1), Row("exit", "sell", 5)], context);
        Assert.Equal((At.AddMinutes(20), "monitor"), (draft.OccurredAt, draft.Source.Trigger));
        Assert.Equal(("1", "1"), (draft.Data.GetProperty("enteredQuantity").GetString(), draft.Data.GetProperty("exitedQuantity").GetString()));
        Assert.False(draft.Data.GetProperty("feesComplete").GetBoolean());
    }
}
