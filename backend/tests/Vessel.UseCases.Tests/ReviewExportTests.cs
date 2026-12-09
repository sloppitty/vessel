using static Vessel.Tests.CsvTestRows;
using Vessel.Application.Common;
using Vessel.Application.Review;
using Vessel.Application.Sizing;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>
/// Phase 2 item 5a (G-07): Review's own rows as CSV. Exact decimal strings, unknown as an empty cell, text neutralized
/// against spreadsheet formulas, and the scored rows and exclusions of the report in one snapshot. Not a tax report.
/// </summary>
public sealed class ReviewExportTests
{
    private readonly ReviewFixture f = new();

    private static Dictionary<string, string> Named(string[] header, string[] row) =>
        header.Select((name, i) => (name, i)).ToDictionary(x => x.name, x => row[x.i]);

    [Fact]
    public async Task The_export_holds_the_reports_scored_rows_then_its_exclusions()
    {
        // An owner-written name a spreadsheet would run as a formula.
        var account = f.Account("=cmd|' /C calc'!A0");
        f.Add(20, ReviewClock.Now.AddDays(-2), account);
        var loss = f.Add(-5.25m, ReviewClock.Now.AddDays(-1), account, risk: false);
        var report = await f.Service.GetAsync(new(), default);
        var export = await f.Service.ExportAsync(new(), default);
        Assert.Equal("vessel-review-month-20261009.csv", export.FileName);
        var rows = Rows(export.Content);
        Assert.Equal(ReviewService.ExportColumns, rows[0]);
        Assert.Equal("notice", rows[1][0]);
        Assert.Contains("Not a tax report.", rows[1][3]);
        var scored = rows.Skip(2).Select(r => Named(rows[0], r)).ToList();
        // The report's rows, newest first, with the same exact strings.
        Assert.Equal(report.Plays.Select(p => p.Id!.Value.ToString()), scored.Select(r => r["play_id"]));
        Assert.Equal(report.Plays.Select(p => p.Net), scored.Select(r => r["net_usd"]));
        Assert.Equal("-5.25", scored[0]["net_usd"]);
        Assert.Equal(("scored", "closed", "planned", "imported", "USDC=0"), (scored[0]["kind"], scored[0]["status"], scored[0]["origin"],
            scored[0]["execution_source"], scored[0]["fees"]));
        // R is unknown without a stop: an empty cell with its reason, never zero.
        Assert.Equal("", scored[0]["estimated_r"]);
        Assert.NotEqual("", scored[0]["estimated_r_reason"]);
        Assert.Equal("4", scored[1]["estimated_r"]);
        Assert.Equal("'=cmd|' /C calc'!A0", scored[1]["account"]);
        Assert.Equal(loss.Play.Id.ToString(), scored[0]["play_id"]);
    }

    private sealed class Positions(params ReviewPosition[] items) : IReviewPositionSource
    {
        public Task<IReadOnlyList<ReviewPosition>> ReadAsync(IReadOnlySet<Guid> accountIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewPosition>>(items.Where(p => accountIds.Contains(p.AccountId)).ToList());
    }

    [Fact]
    public async Task Imported_positions_keep_their_fees_and_unscorable_ones_are_listed_with_their_reason()
    {
        // Sol round 1 on #38: a scored position's fees were empty, and an unscorable one was missing altogether.
        var account = f.Account();
        var at = ReviewClock.Now.AddHours(-2);
        var scored = new ReviewPosition($"{Guid.NewGuid()}:long", account.Id, "BTC", "long", at,
            new Vessel.Domain.Sizing.PlayOutcome(Guid.NewGuid(), at, 9.7m, 100, null, true)) { Fees = "stablecoins (nominal USD)=0.3" };
        var omitted = new ReviewPosition($"{Guid.NewGuid()}:short", account.Id, "ETH", "short", at.AddMinutes(-5), null)
            { Omission = "Its execution history is incomplete." };
        var service = TestCollaborators.Review(f, new ReviewClock(), TestVenues.With(), new Positions(scored, omitted));
        var report = await service.GetAsync(new(Positions: "include"), default);
        Assert.Equal(1, report.Positions!.Omitted);
        var rows = Rows((await service.ExportAsync(new(Positions: "include"), default)).Content);
        var named = rows.Skip(2).Select(r => Named(rows[0], r)).ToList();
        Assert.Equal(["position", "excluded"], named.Select(r => r["kind"]));
        Assert.Equal(("9.7", "stablecoins (nominal USD)=0.3"), (named[0]["net_usd"], named[0]["fees"]));
        Assert.Equal((omitted.OperationId, "ETH Short", "", "", "Its execution history is incomplete."),
            (named[1]["operation_id"], named[1]["title"], named[1]["net_usd"], named[1]["fees"], named[1]["exclusion_reasons"]));
    }

    [Fact]
    public async Task Exclusions_follow_with_their_reasons_and_no_amounts()
    {
        var account = f.Account();
        var scored = f.Add(10, ReviewClock.Now.AddDays(-1), account);
        var unscored = f.Add(10, ReviewClock.Now.AddDays(-1), account);
        // A missing entry fill: Review excludes it and the export says why, with no amount.
        f.Closed.Remove(unscored);
        f.Closed.Add(unscored with { Fills = unscored.Fills.Where(x => x.Role != OrderLinkRole.Entry).ToList() });
        var exclusions = await f.Service.ExclusionsAsync(new(), default);
        var rows = Rows((await f.Service.ExportAsync(new(), default)).Content);
        var named = rows.Skip(2).Select(r => Named(rows[0], r)).ToList();
        Assert.Equal(["scored", "excluded"], named.Select(r => r["kind"]));
        Assert.Equal(scored.Play.Id.ToString(), named[0]["play_id"]);
        var excluded = named[1];
        Assert.Equal((unscored.Play.Id.ToString(), "", "", "closed"), (excluded["play_id"], excluded["net_usd"], excluded["return_percent"], excluded["status"]));
        Assert.Equal(string.Join("; ", exclusions.Items.Single().Reasons), excluded["exclusion_reasons"]);
    }
    [Fact]
    public async Task Fill_reasons_follow_fill_time_whatever_order_the_store_returns_the_fills_in()
    {
        // Issue #109: the scoped read can return a Play's fills in another order. 120 fills without a fee token give one reason
        // each, more than the 100 a list keeps, so the order decides which reasons stay visible as well as how they read.
        var account = f.Account();
        var facts = f.Add(0, ReviewClock.Now.AddDays(-1), account);
        var start = ReviewClock.Now.AddDays(-3);
        var fills = Enumerable.Range(0, 120).Select(i => new LinkedFill(i < 60 ? OrderLinkRole.Entry : OrderLinkRole.Exit, new ImportedFill
        {
            Id = Guid.NewGuid(), OwnerId = f.Owner, AccountId = account.Id, ContractId = "BTC", SourceFillId = $"f{i:D3}",
            ExternalOrderId = $"o{i:D3}", TransactionHash = "", Side = i < 60 ? ExecutionFacts.Buy : ExecutionFacts.Sell, Direction = "",
            PositionEffect = i < 60 ? ExecutionFacts.Open : ExecutionFacts.Close, Quantity = 1, Price = 100, Fee = 0, FeeToken = "",
            OccurredAtUtc = start.AddMinutes(i),
        })).ToList();
        f.Closed.Clear();
        f.Closed.Add(facts with { Fills = fills });
        var exclusions = await f.Service.ExclusionsAsync(new(Period: "all"), default);
        var export = await f.Service.ExportAsync(new(Period: "all"), default);
        f.Closed[0] = facts with { Fills = fills.AsEnumerable().Reverse().ToList() };
        var reversed = await f.Service.ExclusionsAsync(new(Period: "all"), default);
        Assert.Equal(exclusions.Items.Single().Reasons, reversed.Items.Single().Reasons);
        Assert.Equal(export.Content, (await f.Service.ExportAsync(new(Period: "all"), default)).Content);
        var reasons = exclusions.Items.Single().Reasons;
        Assert.Equal(100, reasons.Count);
        // The earliest 99 fills, in time order, then the count of those left out.
        Assert.Equal(Enumerable.Range(0, 99).Select(i => $"Fill f{i:D3} of order o{i:D3} has missing or unsupported fee inputs (, reported)."),
            reasons.Where(r => r.StartsWith("Fill ", StringComparison.Ordinal)));
        Assert.StartsWith("21 additional reasons omitted", reasons[^1]);
    }
}
