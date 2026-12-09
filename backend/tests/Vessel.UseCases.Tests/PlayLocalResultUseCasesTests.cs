using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Sizing;
using Vessel.Domain.Accounts;
using Vessel.Domain.Markets;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Domain.Common;

namespace Vessel.Tests;

/// <summary>Phase 0 item 0.3: Review rows and metrics carry the Play-local result, sign-differs and fee-only-loss counts.</summary>
public sealed class ResultBasisReviewTests
{
    private readonly ReviewFixture f = new();
    private int order;

    /// <summary>A closed venue Play on the fixture's first account whose fills happened before the report time.</summary>
    private ClosedPlayFacts Add(string direction, params (OrderLinkRole Role, string Side, decimal Quantity, decimal Price, decimal Pnl, decimal Fee, string Token, string Basis)[] fills)
    {
        var account = f.Accounts.FirstOrDefault() ?? f.Account();
        var at = ReviewClock.Now.AddHours(-6);
        var plan = TestPlays.Plan("100", direction == "long" ? "95" : "105") with { Direction = direction };
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument(account.VenueId, "BTC"), InstrumentSource.Venue, PlayDocuments.Serialize(plan), at.AddDays(-1));
        var revision = play.MarkPlanned(at.AddDays(-1)).Revision;
        play.MarkOpen("Filled.", at);
        play.MarkClosed("Exited.", ReviewClock.Now);
        var linked = fills.Select((x, i) => new LinkedFill(x.Role, new ImportedFill
        {
            Id = Guid.NewGuid(), OwnerId = f.Owner, AccountId = account.Id, ContractId = "BTC", SourceFillId = "f" + order, ExternalOrderId = "o" + order++,
            Side = x.Side, Direction = "", PositionEffect = x.Role == OrderLinkRole.Entry ? ExecutionFacts.Open : ExecutionFacts.Close,
            Price = x.Price, Quantity = x.Quantity, ClosedPnlUsd = x.Pnl, Fee = x.Fee, FeeToken = x.Token, PnlBasis = x.Basis,
            OccurredAtUtc = at.AddMinutes(i + order), TransactionHash = "",
        })).ToList();
        var facts = new ClosedPlayFacts(play, [revision], linked);
        f.Closed.Add(facts);
        return facts;
    }

    private const string Gross = ExecutionFacts.PnlGross, Net = ExecutionFacts.PnlNetOfFee;

    [Fact]
    public async Task Rows_show_the_play_local_result_beside_the_venue_result_and_metrics_count_the_differences()
    {
        // The R3 pair: both report +3 from the venue's average entry; B's own fills lost 2.
        var a = Add("long", (OrderLinkRole.Entry, "buy", 1, 100, 0, 0, "USDC", Gross), (OrderLinkRole.Target, "sell", 1, 108, 3, 0, "USDC", Gross));
        var b = Add("long", (OrderLinkRole.Entry, "buy", 1, 110, 0, 0, "USDC", Gross), (OrderLinkRole.Stop, "sell", 1, 108, 3, 0, "USDC", Gross));
        // A loss made by fees alone: flat before fees.
        var fees = Add("long", (OrderLinkRole.Entry, "buy", 1, 100, 0, 0.05m, "USDC", Gross), (OrderLinkRole.Exit, "sell", 1, 100, 0, 0.05m, "USDC", Gross));
        // Net-of-fee fills paying an unlisted token: scored, but neither the local result nor the venue figure before fees is known.
        var unknown = Add("long", (OrderLinkRole.Entry, "buy", 1, 100, -0.05m, 0.05m, "HYPE", Net), (OrderLinkRole.Exit, "sell", 1, 99, -1.05m, 0.05m, "HYPE", Net));

        var report = await f.Service.GetAsync(new(), default);
        var rows = report.Plays.ToDictionary(p => p.Id!.Value);
        Assert.Equal(new PlayLocalResultDto("8", PlayLocalResult.Executions, null, false), rows[a.Play.Id].Local);
        Assert.Equal(("3", new PlayLocalResultDto("-2", PlayLocalResult.Executions, null, true)), (rows[b.Play.Id].Net, rows[b.Play.Id].Local));
        Assert.Equal(("-0.1", "-0.1"), (rows[fees.Play.Id].Net, rows[fees.Play.Id].Local!.NetUsd));
        Assert.Equal(("-1.1", null, false), (rows[unknown.Play.Id].Net, rows[unknown.Play.Id].Local!.NetUsd, rows[unknown.Play.Id].Local!.SignDiffers));
        Assert.Contains("fee", rows[unknown.Play.Id].Local!.Reason);

        // Win/loss/scratch stays on the venue basis (decisions 1 and 8): A and B win, the other two lose.
        var m = report.Metrics;
        Assert.Equal((4, 2, 2, 0), (m.Count, m.Wins, m.Losses, m.Scratches));
        Assert.Equal((1, 1, 1, 1), (m.SignDiffers, m.LocalUnknown, m.FeeOnlyLosses, m.UnknownGrossLosses));
        var group = Assert.Single(report.Groups.Accounts).Metrics;
        Assert.Equal((1, 1, 1, 1), (group.SignDiffers, group.LocalUnknown, group.FeeOnlyLosses, group.UnknownGrossLosses));
    }

    [Fact]
    public async Task A_venue_loss_from_an_unjournaled_position_stays_a_loss_with_the_flag()
    {
        // Pre-existing long 1 at 120 outside Vessel: the Play's buy at 100 and sell at 105 report -5 at the average 110.
        var play = Add("long", (OrderLinkRole.Entry, "buy", 1, 100, 0, 0, "USDC", Gross), (OrderLinkRole.Target, "sell", 1, 105, -5, 0, "USDC", Gross));
        var report = await f.Service.GetAsync(new(), default);
        var row = Assert.Single(report.Plays);
        Assert.Equal((play.Play.Id, "-5", new PlayLocalResultDto("5", PlayLocalResult.Executions, null, true)), (row.Id, row.Net, row.Local));
        Assert.Equal((1, 0, 1, 1, 0), (report.Metrics.Count, report.Metrics.Wins, report.Metrics.Losses, report.Metrics.SignDiffers, report.Metrics.FeeOnlyLosses));
    }

    [Fact]
    public async Task Review_and_sizing_count_a_fee_only_loss_beyond_decimal_precision()
    {
        var facts = Add("long", (OrderLinkRole.Entry, "buy", 2, 100, 0, 3, "USDC", Gross),
            (OrderLinkRole.Target, "sell", 1, 104, 4.0000000000000000000000000001m, 3, "USDC", Gross),
            (OrderLinkRole.Target, "sell", 1, 104, 4, 3.0000000000000000000000000001m, "USDC", Gross));
        var metrics = (await f.Service.GetAsync(new(), default)).Metrics;
        Assert.Equal((1, 1, 0), (metrics.Losses, metrics.FeeOnlyLosses, metrics.UnknownGrossLosses));
        var store = new MemorySizingStore();
        store.Closed.Add(facts);
        var record = (await TestCollaborators.Sizing(store, new CoreOwner(f.Owner), TimeProvider.System, TestUnitOfWork.None, null, TestVenues.With())
            .GetAsync(TradingMode.Real, default)).Record;
        Assert.Equal((1, 1, 0), (record.Losses, record.FeeOnlyLosses, record.UnknownGrossLosses));
    }

    [Fact]
    public async Task A_loss_before_fees_is_not_a_fee_only_loss()
    {
        Add("long", (OrderLinkRole.Entry, "buy", 1, 100, 0, 0.05m, "USDC", Gross), (OrderLinkRole.Exit, "sell", 1, 99, -1, 0.05m, "USDC", Gross));
        Add("short", (OrderLinkRole.Entry, "sell", 1, 100, 0, 0.05m, "USDC", Gross), (OrderLinkRole.Exit, "buy", 1, 99.95m, 0.05m, 0.05m, "USDC", Gross));
        var metrics = (await f.Service.GetAsync(new(), default)).Metrics;
        Assert.Equal((2, 1, 0, 0), (metrics.Losses, metrics.FeeOnlyLosses, metrics.SignDiffers, metrics.LocalUnknown));
    }

    [Fact]
    public async Task Without_a_venue_quote_the_local_result_is_unknown_with_its_reason()
    {
        Add("long", (OrderLinkRole.Entry, "buy", 1, 100, 0, 0, "USDC", Gross), (OrderLinkRole.Exit, "sell", 1, 105, 5, 0, "USDC", Gross));
        var report = await TestCollaborators.Review(f, new ReviewClock()).GetAsync(new(), default);
        var local = Assert.Single(report.Plays).Local!;
        Assert.Equal((null, false), (local.NetUsd, local.SignDiffers));
        Assert.Contains("quote", local.Reason);
        Assert.Equal(1, report.Metrics.LocalUnknown);
    }

    [Fact]
    public async Task A_manual_ledger_row_reports_its_ledger_as_the_play_local_result()
    {
        var account = new Account(Guid.NewGuid(), f.Owner, "manual", "Paper", TradingMode.Real);
        f.Accounts.Add(account);
        var at = ReviewClock.Now.AddHours(-6);
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("manual", "BTC"), InstrumentSource.Manual,
            PlayDocuments.Serialize(TestPlays.Plan()), at.AddDays(-1));
        var revision = play.MarkPlanned(at.AddDays(-1)).Revision;
        ManualExecution Row(string role, string price, int minute) => new()
        {
            Id = Guid.NewGuid(), OwnerId = f.Owner, PlayId = play.Id, Role = role, EntryId = role == "entry" ? "entry-1" : null,
            Side = role == "entry" ? "buy" : "sell", Quantity = "2", Price = price, Fee = "0.1", FeeCurrency = "USDC", Source = "Paper",
            OccurredAtUtc = at.AddMinutes(minute),
        };
        var ledger = ManualLedger.Calculate(play, [Row("entry", "100", 0), Row("exit", "103", 5)]);
        play.RecordManualOpen(at);
        play.RecordManualClose(at.AddMinutes(5), at.AddMinutes(6));
        f.Closed.Add(new ClosedPlayFacts(play, [revision], ledger.Projection, [], true, ledger.FeesComplete));

        var row = Assert.Single((await f.Service.GetAsync(new(), default)).Plays);
        Assert.Equal(("5.8", "manual"), (row.Net, row.ExecutionSource));
        Assert.Equal(new PlayLocalResultDto("5.8", PlayLocalResult.ManualLedger, null, false), row.Local);
    }
}

/// <summary>Phase 0 item 0.3: the sizing record counts window results that change sign under the Play-local basis.</summary>
public sealed class ResultBasisSizingTests
{
    private static readonly DateTimeOffset Planned = DateTimeOffset.Parse("2026-10-01T10:00:00Z");
    private readonly Guid owner = Guid.NewGuid();
    private readonly MemorySizingStore store = new();
    private SizingService Service => TestCollaborators.Sizing(store, new CoreOwner(owner), TimeProvider.System, TestUnitOfWork.None, null, TestVenues.With());

    /// <summary>A long that enters at <paramref name="entry"/> and exits <paramref name="minutes"/> after planning.</summary>
    private ClosedPlayFacts Closed(decimal entry, decimal exit, decimal pnl, int minutes, decimal fee = 0, string token = "USDC")
    {
        var account = new Account(Guid.NewGuid(), owner, "hyperliquid", "Venue", TradingMode.Real);
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("hyperliquid", "BTC"), InstrumentSource.Venue,
            PlayDocuments.Serialize(TestPlays.Plan()), Planned);
        var revision = play.MarkPlanned(Planned).Revision;
        play.MarkOpen("Filled.", Planned.AddMinutes(1));
        play.MarkClosed("Exited.", Planned.AddDays(10));
        ImportedFill Fill(string side, decimal price, decimal closed, int at) => new()
        {
            Id = Guid.NewGuid(), OwnerId = owner, AccountId = account.Id, ContractId = "BTC", Side = side, Price = price, Quantity = 1,
            ClosedPnlUsd = closed, Fee = fee, FeeToken = token, PositionEffect = side == "buy" ? ExecutionFacts.Open : ExecutionFacts.Close,
            OccurredAtUtc = Planned.AddMinutes(at), ExternalOrderId = "o" + at, SourceFillId = "f" + at, Direction = "", TransactionHash = "",
        };
        var facts = new ClosedPlayFacts(play, [revision], [new(OrderLinkRole.Entry, Fill("buy", entry, 0, minutes - 1)),
            new(OrderLinkRole.Exit, Fill("sell", exit, pnl, minutes))]);
        store.Closed.Add(facts);
        return facts;
    }

    [Fact]
    public async Task The_record_counts_sign_changes_unknown_local_results_and_fee_only_losses_in_its_window()
    {
        Closed(100, 108, 3, 10);                           // venue +3, local +8
        Closed(110, 108, 3, 20);                           // venue +3, local -2: changes sign
        Closed(100, 95, -5, 30, fee: 0.01m, token: "HYPE"); // fee token unverified: no local figure
        Closed(100, 100, 0, 40, fee: 0.05m);               // gross 0, net -0.1: a fee-only loss

        var sizing = await Service.GetAsync(TradingMode.Real, default);
        Assert.Equal((SizingService.SourcePlays, 2, 2), (sizing.Record.Source, sizing.Record.Wins, sizing.Record.Losses));
        Assert.Equal((1, 1, 1, 0), (sizing.Record.LocalSignChanges, sizing.Record.LocalUnknown, sizing.Record.FeeOnlyLosses, sizing.Record.UnknownGrossLosses));
        // Exposure, ladder and limits are unchanged by the local basis.
        Assert.Equal("full", sizing.Exposure.Level);
    }

    [Fact]
    public async Task Only_the_latest_twenty_decided_results_are_counted()
    {
        Closed(110, 108, 3, 10); // the sign change, then twenty later ordinary wins push it out of the window
        for (var i = 0; i < 20; i++) Closed(100, 105, 5, 100 + 10 * i);
        var record = (await Service.GetAsync(TradingMode.Real, default)).Record;
        Assert.Equal((21, 20), (record.DecidedPlays, record.Wins));
        Assert.Equal((0, 0), (record.LocalSignChanges, record.LocalUnknown));
    }
}

/// <summary>Phase 0 item 0.3: the Execution panel totals carry the venue net and the Play-local result.</summary>
public sealed class ResultBasisExecutionTests
{
    private static readonly DateTimeOffset Created = DateTimeOffset.Parse("2026-10-10T10:00:00Z");
    private readonly MemoryPlayStore plays;
    private readonly MemoryExecutionStore store;
    private readonly Account account;

    public ResultBasisExecutionTests()
    {
        var owner = Guid.NewGuid();
        plays = new MemoryPlayStore(owner);
        account = new Account(Guid.NewGuid(), owner, "hyperliquid", "Trading", TradingMode.Real);
        plays.Accounts.Add(account);
        store = new MemoryExecutionStore(plays);
    }

    private PlayExecutionService Service => new(plays, store, TestVenues.With(), TimeProvider.System, TestUnitOfWork.None, TestCollaborators.NoCredentials, new Vessel.Application.Plays.Execution.PlayExecutionOptions(), TestCollaborators.NoActivity(TimeProvider.System), TestCollaborators.NoDiary);

    private Play Planned(string entry)
    {
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("hyperliquid", "BTC"), InstrumentSource.Venue,
            PlayDocuments.Serialize(TestPlays.Plan(entry, "90")), Created);
        plays.Add(play);
        plays.Add(play.MarkPlanned(Created).Revision);
        return play;
    }

    private void Order(string id, string side, decimal price, int minute, decimal pnl = 0, decimal fee = 0, string token = "USDC")
    {
        store.Orders.Add(new()
        {
            Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ExternalOrderId = id, ContractId = "BTC", Side = side,
            OrderType = "Limit", LimitPrice = price, OriginalSize = 1, RemainingSize = 0, PlacedAtUtc = Created.AddMinutes(minute),
            Status = "filled", VenueStatus = "filled", StatusAtUtc = Created.AddMinutes(minute), ObservedAtUtc = Created.AddMinutes(minute),
        });
        store.Fills.Add(new()
        {
            Id = Guid.NewGuid(), OwnerId = account.OwnerId, AccountId = account.Id, ContractId = "BTC", SourceFillId = id, ExternalOrderId = id,
            Side = side, Direction = "", PositionEffect = side == "buy" ? ExecutionFacts.Open : ExecutionFacts.Close, Price = price, Quantity = 1,
            Fee = fee, FeeToken = token, ClosedPnlUsd = pnl, OccurredAtUtc = Created.AddMinutes(minute + 1), TransactionHash = "",
        });
    }

    [Fact]
    public async Task Closed_play_totals_show_both_bases_and_flag_a_sign_difference()
    {
        var play = Planned("110");
        Order("in", "buy", 110, 5, fee: 0.05m);
        Order("out", "sell", 108, 15, pnl: 3, fee: 0.05m);
        await Service.LinkAsync(play.Id, new("in", "entry", "entry-1"), default);
        var open = await Service.GetAsync(play.Id, default);
        Assert.Equal(("open", "-0.05"), (open.Status, open.Totals.VenueNetUsd));
        Assert.Equal((null, false), (open.Totals.Local!.NetUsd, open.Totals.Local.SignDiffers));
        Assert.Contains("not closed", open.Totals.Local.Reason);

        var closed = await Service.LinkAsync(play.Id, new("out", "exit"), default);
        Assert.Equal(("closed", "3", "2.9"), (closed.Status, closed.Totals.ClosedPnlUsd, closed.Totals.VenueNetUsd));
        Assert.Equal(new PlayLocalResultDto("-2.1", PlayLocalResult.Executions, null, true), closed.Totals.Local);
    }

    [Fact]
    public async Task An_unlisted_gross_fee_leaves_the_venue_net_unknown()
    {
        var play = Planned("100");
        Order("in", "buy", 100, 5);
        Order("out", "sell", 105, 15, pnl: 5, fee: 0.01m, token: "HYPE");
        await Service.LinkAsync(play.Id, new("in", "entry", "entry-1"), default);
        var closed = await Service.LinkAsync(play.Id, new("out", "exit"), default);
        Assert.Equal(("closed", null), (closed.Status, closed.Totals.VenueNetUsd));
        Assert.Null(closed.Totals.Local!.NetUsd);
    }
}

/// <summary>
/// Phase 0 item 0.3: unknown position effects pass <see cref="ExecutionIntegrity.Settled"/>, so sizing scores the Play and
/// knows its Play-local result, while Review's stricter explicit open/close rule leaves it out as an incomplete execution.
/// </summary>
public sealed class ResultBasisUnknownEffectTests
{
    private readonly ReviewFixture review = new();
    private readonly MemorySizingStore sizing = new();

    [Fact]
    public async Task Sizing_scores_and_compares_a_play_review_leaves_out_for_unknown_effects()
    {
        var account = review.Account();
        var at = ReviewClock.Now.AddHours(-6);
        var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("hyperliquid", "BTC"), InstrumentSource.Venue,
            PlayDocuments.Serialize(TestPlays.Plan("110", "100")), at.AddDays(-1));
        var revision = play.MarkPlanned(at.AddDays(-1)).Revision;
        play.MarkOpen("Filled.", at);
        play.MarkClosed("Exited.", ReviewClock.Now);
        ImportedFill Fill(string side, decimal price, decimal pnl, int minute) => new()
        {
            Id = Guid.NewGuid(), OwnerId = review.Owner, AccountId = account.Id, ContractId = "BTC", SourceFillId = "f" + minute,
            ExternalOrderId = "o" + minute, Side = side, Direction = "Liquidation or settlement", PositionEffect = ExecutionFacts.Unknown,
            Price = price, Quantity = 1, ClosedPnlUsd = pnl, Fee = 0, FeeToken = "USDC", OccurredAtUtc = at.AddMinutes(minute), TransactionHash = "",
        };
        // The R3 Play B: entered at 110, exited at 108, reported +3 at the venue's average entry.
        var facts = new ClosedPlayFacts(play, [revision], [new(OrderLinkRole.Entry, Fill("buy", 110, 0, 1)), new(OrderLinkRole.Stop, Fill("sell", 108, 3, 2))]);
        Assert.True(ExecutionIntegrity.Settled(facts));
        review.Closed.Add(facts);
        sizing.Closed.Add(facts);

        // Sizing: a venue win whose own fills lost 2.
        var record = (await TestCollaborators.Sizing(sizing, new CoreOwner(review.Owner), TimeProvider.System, TestUnitOfWork.None, null, TestVenues.With())
            .GetAsync(TradingMode.Real, default)).Record;
        Assert.Equal((SizingService.SourcePlays, 1, 0), (record.Source, record.Wins, record.Losses));
        Assert.Equal((1, 0), (record.LocalSignChanges, record.LocalUnknown));
        Assert.Equal("-2", PlayLocalResult.From(facts, "USDC").Net.ToString());

        // Review: not scored, counted as an incomplete execution, and so neither flagged nor counted.
        var report = await review.Service.GetAsync(new(), default);
        Assert.Empty(report.Plays);
        Assert.Equal((0, 0, 0), (report.Metrics.Count, report.Metrics.SignDiffers, report.Metrics.LocalUnknown));
        Assert.Equal((1, 1), (report.Coverage.ClosedCandidates, report.Coverage.IncompleteExecutions));
    }
}
