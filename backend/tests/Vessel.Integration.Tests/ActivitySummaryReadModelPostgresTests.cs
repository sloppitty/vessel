using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Vessel.Application.Activity;
using Vessel.Application.Common;
using Vessel.Application.Overview;
using Vessel.Application.Review;
using Vessel.Application.Sizing;
using Vessel.Application.Venues;
using Vessel.Application.Workspace;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Workspace;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// Issue #183: Overview, the sizing fallback, Review's imported positions and an Activity row's executions read from the read
/// model equal what the in-memory aggregate gives, on the golden journal and on the synthetic journal with edge cases added
/// (partial and scratch round trips, open and incomplete operations, funding, orders with missing or omitted executions, a
/// position TP/SL, several accounts and scopes); and none of them loads an owner's whole history through the summary reader.
/// </summary>
public sealed partial class ActivityReadModelPostgresTests
{
    /// <summary>The summary reader the read-model path must never need: it counts every whole-history aggregate.</summary>
    private sealed class CountedSummaries(IActivityStore store, IVenueRegistry venues) : IActivitySummaryReader
    {
        public int Loads;

        public async Task<ActivitySummaries> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct, IReadOnlySet<Guid>? accountIds = null)
        {
            Interlocked.Increment(ref Loads);
            return ActivityService.Aggregate(await store.ReadAsync(accountId, tradingMode, ct, accountIds), tradingMode, accountId, accountIds, venues);
        }
    }

    /// <summary>The summaries one service set reads, through the in-memory aggregate or through the read model.</summary>
    private sealed class Summaries : IAsyncDisposable
    {
        private readonly List<VesselDbContext> contexts = [];
        public ActivityService Activity { get; }
        public OverviewSummaryService Overview { get; }
        public SizingService Sizing { get; }
        public ActivityReviewPositions Positions { get; }
        public CountedSummaries Loads { get; }

        public Summaries(CoreDatabase database, Guid owner, TimeProvider clock, IVenueRegistry venues, bool projected)
        {
            var db = database.Context(owner); contexts.Add(db);
            var unit = TestUnitOfWork.For(db);
            var workspaceStore = new WorkspaceStore(db, unit, TimeProvider.System);
            var sizingStore = new SizingStore(db, unit);
            Loads = new CountedSummaries(new ActivityStore(db), venues);
            IActivityPageReader pages = new AggregateActivityPages();
            if (projected)
            {
                var model = database.Context(owner); contexts.Add(model);
                pages = new ActivityReadModel(model, new ActivityStore(model), new ActivityReadModelState(), venues, NullLogger<ActivityReadModel>.Instance);
            }
            Activity = TestCollaborators.Activity(new ActivityStore(db), workspaceStore, clock, venues, Loads, pages: pages);
            Overview = new OverviewSummaryService(workspaceStore, new WorkspaceService(workspaceStore, new CoreOwner(owner), venues, unit), Activity,
                sizingStore, clock);
            Sizing = TestCollaborators.Sizing(sizingStore, new CoreOwner(owner), clock, unit, Activity, venues);
            Positions = new ActivityReviewPositions(Activity, sizingStore);
        }

        public async ValueTask DisposeAsync() { foreach (var db in contexts) await db.DisposeAsync(); }
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Web);

    /// <summary>
    /// Every Overview grouping, period and scope, sizing, Review's positions for every account set, and every operation's
    /// executions, compared between the two paths; then that the read-model path loaded no whole history.
    /// </summary>
    private static async Task SameSummariesAsync(CoreDatabase database, Guid owner, TimeProvider clock, IVenueRegistry venues,
        IReadOnlyList<Guid> accounts, IReadOnlyList<Guid> portfolios)
    {
        await using var memory = new Summaries(database, owner, clock, venues, projected: false);
        await using var model = new Summaries(database, owner, clock, venues, projected: true);
        var scopes = new List<string> { "all", "unassigned" };
        scopes.AddRange(portfolios.Select(p => $"portfolio:{p:D}"));
        scopes.AddRange(accounts.Select(a => $"account:{a:D}"));
        var realized = 0;
        foreach (var scope in scopes)
        foreach (var period in new[] { "7", "30", "90", "all" })
        foreach (var group in new[] { "account", "portfolio" })
        {
            var expected = await memory.Overview.GetAsync(group, period, scope, TradingMode.Real, default);
            Assert.Equal(Json(expected), Json(await model.Overview.GetAsync(group, period, scope, TradingMode.Real, default)));
            if (expected.Totals.RealizedResult.AmountUsd is not null) realized++;
        }
        Assert.True(realized > 0);

        Assert.Equal(Json(await memory.Sizing.GetAsync(TradingMode.Real, default)), Json(await model.Sizing.GetAsync(TradingMode.Real, default)));

        var sets = accounts.Select(a => (IReadOnlySet<Guid>)new HashSet<Guid> { a }).Append(accounts.ToHashSet()).ToList();
        foreach (var set in sets)
        {
            // Review orders positions itself (by close time, Play and operation ID); the source's order is not part of the rule.
            static string Sorted(IEnumerable<ReviewPosition> positions) => Json(positions.OrderBy(p => p.AccountId).ThenBy(p => p.OperationId, StringComparer.Ordinal));
            Assert.Equal(Sorted(await memory.Positions.ReadAsync(set, default)), Sorted(await model.Positions.ReadAsync(set, default)));
        }

        var page = await memory.Activity.PageAsync(new ActivityQuery(PageSize: "100"), default);
        var operations = new List<ActivityOperationSummaryDto>(page.Operations);
        for (var next = 2; operations.Count < page.ScopeCount; next++)
            operations.AddRange((await memory.Activity.PageAsync(new ActivityQuery(Page: next.ToString(), PageSize: "100"), default)).Operations);
        foreach (var operation in operations)
            Assert.Equal(Json(await memory.Activity.FillsAsync(operation.AccountId, operation.Id, TradingMode.Real, default)),
                Json(await model.Activity.FillsAsync(operation.AccountId, operation.Id, TradingMode.Real, default)));
        await Assert.ThrowsAsync<ProblemException>(() => model.Activity.FillsAsync(accounts[0], "not-an-operation", TradingMode.Real, default));

        Assert.True(memory.Loads.Loads > 0);
        // Overview, sizing, Review and every expanded row came from stored operations and their connected markets only.
        Assert.Equal(0, model.Loads.Loads);
    }

    [PostgresFact]
    public async Task Summaries_match_the_in_memory_aggregate_on_a_synthetic_journal_with_edge_cases_without_loading_whole_history()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 600);
        var owner = seed.Owner;
        var edge = new Account(Guid.NewGuid(), owner, "hyperliquid", "Edge", TradingMode.Real);
        await using (var db = database.Context(owner))
        {
            db.Accounts.Add(edge);
            var at = End.AddDays(-3);
            ImportedFill Fill(string id, string side, string effect, decimal price, decimal quantity, decimal pnl, string order, int minutes,
                string contract = "ETH", decimal fee = 0) => new()
            {
                Id = Guid.NewGuid(), OwnerId = owner, AccountId = edge.Id, ContractId = contract, SourceFillId = id, Side = side,
                Direction = side == ExecutionFacts.Buy ? "Open Long" : "Close Long", PositionEffect = effect, Price = price, Quantity = quantity,
                Fee = fee, FeeToken = "USDC", PnlBasis = ExecutionFacts.PnlGross, ClosedPnlUsd = pnl, OccurredAtUtc = at.AddMinutes(minutes),
                ExternalOrderId = order, TransactionHash = ""
            };
            db.Fills.AddRange(
                // A scratch: closed at the entry price with no fee, a net result of exactly zero.
                Fill("s1", ExecutionFacts.Buy, ExecutionFacts.Open, 100, 1, 0, "scratch-in", 0),
                Fill("s2", ExecutionFacts.Sell, ExecutionFacts.Close, 100, 1, 0, "scratch-out", 10),
                // A win whose entry order is filled at a larger size than its retained executions: known missing executions.
                Fill("m1", ExecutionFacts.Buy, ExecutionFacts.Open, 100, 1, 0, "missing-in", 20, fee: 0.1m),
                Fill("m2", ExecutionFacts.Sell, ExecutionFacts.Close, 110, 1, 10, "complete-out", 30, fee: 0.1m),
                // A loss whose exit order an import left an execution of out, and one closed by a position TP/SL of no fixed size.
                Fill("o1", ExecutionFacts.Buy, ExecutionFacts.Open, 120, 2, 0, "omitted-in", 40),
                Fill("o2", ExecutionFacts.Sell, ExecutionFacts.Close, 115, 2, -10, "omitted-out", 50),
                Fill("t1", ExecutionFacts.Buy, ExecutionFacts.Open, 50, 3, 0, "tpsl-in", 60, contract: "DOGE"),
                Fill("t2", ExecutionFacts.Sell, ExecutionFacts.Close, 55, 3, 15, "tpsl-out", 70, contract: "DOGE"),
                // A partial reduction left open.
                Fill("p1", ExecutionFacts.Buy, ExecutionFacts.Open, 10, 5, 0, "partial-in", 80, contract: "SOL"),
                Fill("p2", ExecutionFacts.Sell, ExecutionFacts.Close, 12, 2, 4, "partial-out", 90, contract: "SOL"));
            db.Orders.AddRange(
                TestOrders.For(edge, "ETH", "scratch-in"), TestOrders.For(edge, "ETH", "scratch-out", "sell"),
                TestOrders.For(edge, "ETH", "missing-in", size: 3), TestOrders.For(edge, "ETH", "complete-out", "sell"),
                TestOrders.For(edge, "ETH", "omitted-in", size: 2), WithOmitted(TestOrders.For(edge, "ETH", "omitted-out", "sell", size: 2)),
                TestOrders.For(edge, "DOGE", "tpsl-in", size: 3), Tpsl(TestOrders.For(edge, "DOGE", "tpsl-out", "sell", size: 9)),
                TestOrders.For(edge, "SOL", "partial-in", size: 5));
            // Orders on the synthetic accounts too: some filled beyond their retained executions, some with none reported.
            var fills = (await db.Fills.Where(f => f.AccountId == seed.Accounts[0].Id && f.ExternalOrderId != "").ToListAsync())
                .GroupBy(f => (f.ContractId, f.ExternalOrderId)).OrderBy(g => g.Key.ExternalOrderId, StringComparer.Ordinal)
                .ThenBy(g => g.Key.ContractId, StringComparer.Ordinal).Take(120).ToList();
            var n = 0;
            foreach (var group in fills)
            {
                var size = group.Sum(f => f.Quantity) + (n % 4 == 0 ? 1 : 0);
                var order = TestOrders.For(seed.Accounts[0], group.Key.ContractId, group.Key.ExternalOrderId, group.First().Side, size: size);
                if (n % 11 == 0) order.OriginalSize = null;
                db.Orders.Add(order);
                n++;
            }
            await db.SaveChangesAsync();
        }
        var venues = GoldenJournal.Venues();
        // A clock between whole microseconds, so the SQL period's bounds are checked at PostgreSQL's precision.
        var clock = new Clock(End.AddDays(2).AddTicks(7));
        await SameSummariesAsync(database, owner, clock, venues, [.. seed.Accounts.Select(a => a.Id), edge.Id], [seed.Portfolio.Id]);

        // The missing-execution rule left the edge account's win out, and the scratch and the TP/SL close stayed scored.
        await using var model = new Summaries(database, owner, clock, venues, projected: true);
        var overview = await model.Overview.GetAsync("account", "all", $"account:{edge.Id:D}", TradingMode.Real, default);
        Assert.Contains(overview.Totals.RealizedResult.Coverage.Reasons, r => r.Reason == OverviewSummaryService.MissingExecutionsReason && r.Count == 2);
        Assert.Equal(2, overview.Totals.RealizedResult.Coverage.ContributingOperationCount);
        Assert.Equal("15", overview.Totals.RealizedResult.AmountUsd);
    }

    private static ImportedOrder WithOmitted(ImportedOrder order) { order.ExecutionsOmitted = true; return order; }

    private static ImportedOrder Tpsl(ImportedOrder order) { order.IsPositionTpsl = true; return order; }

    [PostgresFact]
    public async Task Summaries_match_the_in_memory_aggregate_on_the_golden_journal_without_loading_whole_history()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var j = new GoldenJournal();
        await using (var db = database.Context(GoldenJournal.Owner))
        {
            db.Portfolios.Add(j.Swing);
            db.Accounts.AddRange(j.Accounts);
            db.Plays.AddRange(j.Plays);
            db.PlanRevisions.AddRange(j.Revisions);
            db.StatusChanges.AddRange(j.StatusChanges);
            db.Orders.AddRange(j.Orders);
            db.Fills.AddRange(j.Fills);
            db.OrderLinks.AddRange(j.Links);
            db.Snapshots.AddRange(j.Snapshots);
            await db.SaveChangesAsync();
        }
        await SameSummariesAsync(database, GoldenJournal.Owner, new GoldenClock(), GoldenJournal.Venues(), j.Accounts.Select(a => a.Id).ToList(),
            [j.Swing.Id]);
    }

    [PostgresFact]
    public async Task Closed_operations_flag_allocated_fills_as_the_aggregate_does()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 300);
        var venues = GoldenJournal.Venues();
        await using var db = database.Context(seed.Owner);
        var model = new ActivityReadModel(db, new ActivityStore(db), new ActivityReadModelState(), venues, NullLogger<ActivityReadModel>.Instance);
        var aggregate = ActivityService.Aggregate(await new ActivityStore(db).ReadAsync(null, TradingMode.Real, default), TradingMode.Real, venues: venues);
        // Every third fill of the closed operations, as if the owner had allocated it between Plays.
        var closed = aggregate.Operations.Where(o => o.ClosedAtUtc is not null && o.Status is "closed" or "incomplete").ToList();
        var allocated = closed.SelectMany(o => o.Fills).Select(f => f.Fill.Id).Distinct().Where((_, i) => i % 3 == 0).ToHashSet();
        var stored = await model.ClosedOperationsAsync(null, allocated, default);
        Assert.NotNull(stored);
        Assert.Equal(closed.Select(o => o.Id).Order(StringComparer.Ordinal), stored.Select(c => c.Operation.Id).Order(StringComparer.Ordinal));
        var expected = closed.ToDictionary(o => o.Id, o => o.Fills.Any(f => allocated.Contains(f.Fill.Id)));
        Assert.Contains(stored, c => c.Allocated);
        Assert.Contains(stored, c => !c.Allocated);
        Assert.All(stored, c => Assert.Equal(expected[c.Operation.Id], c.Allocated));
    }
}
