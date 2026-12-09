using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vessel.Application.Venues;
using Vessel.Domain.Markets;
using Vessel.Domain.Plays;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// trk #185 review: a check refused by Vessel's own shared request budget is postponed, not failed, and the budget holds the
/// venue's other accounts back until it has refilled. A venue's real 429 still fails the check as before.
/// </summary>
public sealed partial class MonitorPostgresTests
{
    [PostgresFact]
    public async Task A_check_the_shared_budget_refuses_is_postponed_without_a_failure_and_holds_the_venue()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var ids = await AccountsAsync(database, owner, 2);
        var clock = new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await using (var seed = database.Context(owner))
        {
            foreach (var account in await seed.Accounts.ToListAsync())
            {
                var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument("hyperliquid", "BTC"),
                    InstrumentSource.Venue, "{}", clock.Now.AddMinutes(-2));
                play.MarkPlanned(clock.Now.AddMinutes(-1));
                seed.Add(play);
            }
            await seed.SaveChangesAsync();
        }
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        var server = new ServerStateStore(data);
        // One token per second, thirty in the bucket; the monitor has just spent all of them.
        var budget = new VenueRequestBudget(new VenueBudgetStore(data, clock), server,
            [new VenueRequestLimit("hyperliquid", 60, "test")], new VenueBudgetOptions(), clock);
        using (VenueReadScope.Monitor()) await budget.AcquireAsync("hyperliquid", 30, default);

        var sink = new EventSink();
        await using var db = database.Context(owner);
        var store = MonitorTestPaths.Store(db, TestUnitOfWork.For(db));
        // The check's read needs 20 tokens: 20 s away, longer than a monitor request waits (15 s).
        var coordinator = Coordinator(db, owner, new Reader { BeforeRead = ct => budget.AcquireAsync("hyperliquid", 20, ct) }, sink, clock);
        await coordinator.DiscoverAsync(["hyperliquid"], clock.Now, default);
        var before = (await store.FindAsync(ids[0], default))!;
        var stateEvents = sink.Drafts.Count(d => d.Type == "monitor.state-changed");
        var lease = (await store.ClaimAsync(ids[0], null, "worker", clock.Now, default))!;
        Assert.False(await coordinator.RunAsync(lease, default));

        // No failure, no state change, no venue deadline: the check is pending until the budget has refilled.
        var row = (await store.FindAsync(ids[0], default))!;
        Assert.Equal((0, before.State, before.StateRevision, before.Error, "pending"),
            (row.ConsecutiveFailures, row.State, row.StateRevision, row.Error, row.ManualState));
        Assert.Equal(clock.Now.AddSeconds(20), row.NextRunAtUtc);
        Assert.Null(row.LeaseUntilUtc);
        Assert.Equal(stateEvents, sink.Drafts.Count(d => d.Type == "monitor.state-changed"));
        Assert.Null(await server.VenueRetryAtAsync("hyperliquid", default));
        Assert.Equal(clock.Now.AddSeconds(20), await server.VenueBudgetHeldUntilAsync("hyperliquid", default));

        // The scheduler offers none of the venue's accounts into the empty bucket.
        var system = new SystemMonitorStore(data, clock);
        Assert.Empty(await system.DueCandidatesAsync(null, clock.Now, 10, default));
        // A check claimed before the hold was seen waits at its start, without asking the venue or failing.
        var unasked = Coordinator(db, owner, new Reader { BeforeRead = _ => throw new InvalidOperationException("The venue must not be asked.") },
            sink, clock);
        Assert.False(await unasked.RunAsync((await store.ClaimAsync(ids[1], null, "worker", clock.Now, default))!, default));
        var other = (await store.FindAsync(ids[1], default))!;
        Assert.Equal((0, "pending", clock.Now.AddSeconds(20)), (other.ConsecutiveFailures, other.ManualState, other.NextRunAtUtc));
        // Owner Check cooldowns follow venue deadlines only; the budget's hold is never shown as one.
        Assert.False(other.NextManualAllowedAtUtc > clock.Now);

        // Once the bucket has refilled, both checks are offered again and the postponed one succeeds.
        clock.Now = clock.Now.AddSeconds(20);
        Assert.Equal(ids.Order(), (await system.DueCandidatesAsync(null, clock.Now, 10, default)).Select(c => c.AccountId).Order());
        Assert.True(await coordinator.RunAsync((await store.ClaimAsync(ids[0], row.RequestId, "worker", clock.Now, default))!, default));
        Assert.Equal((0, "idle"), ((await store.FindAsync(ids[0], default))!.ConsecutiveFailures, (await store.FindAsync(ids[0], default))!.ManualState));

        // A venue's own 429 still fails the check and holds the venue as before.
        var deadline = clock.Now.AddSeconds(600);
        var limited = Coordinator(db, owner, new Reader { Failure = new VenueRateLimitException(deadline) }, sink, clock);
        Assert.False(await limited.RunAsync((await store.ClaimAsync(ids[1], null, "worker", clock.Now, default))!, default));
        var failed = (await store.FindAsync(ids[1], default))!;
        Assert.Equal((1, "degraded", "idle"), (failed.ConsecutiveFailures, failed.State, failed.ManualState));
        Assert.Equal(deadline, await server.VenueRetryAtAsync("hyperliquid", default));
    }
}
