using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vessel.Application.Monitoring;
using Vessel.Application.Venues;
using Vessel.Domain.Monitoring;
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
    /// <summary>
    /// trk #210: an owner Refresh the shared budget refuses is answered "venue busy" with the refill time, like a check is
    /// postponed: no sync failure, no state, error or cooldown change, no venue deadline. Retried once the bucket has refilled
    /// it imports the fills once; a refusal of the later order read keeps the committed import. A venue's own 429 still fails.
    /// </summary>
    [PostgresFact]
    public async Task An_owner_refresh_the_shared_budget_refuses_records_no_failure_and_answers_venue_busy()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var clock = new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        var server = new ServerStateStore(data);
        var budget = new VenueRequestBudget(new VenueBudgetStore(data, clock), server,
            [new VenueRequestLimit("hyperliquid", 60, "test")], new VenueBudgetOptions(), clock);
        using (VenueReadScope.Monitor()) await budget.AcquireAsync("hyperliquid", 30, default);
        var venue = new VenueHistory();
        venue.Add("BTC", clock.Now.AddMinutes(-30));
        venue.Add("BTC", clock.Now.AddMinutes(-5));
        // The account read needs 20 tokens (20 s away, past the monitor's 15 s wait); the order read 25.
        var reader = new Reader { BeforeRead = ct => budget.AcquireAsync("hyperliquid", 20, ct), Shape = read => venue.Shape(read, clock.Now) };
        var orders = new Orders { BeforeRead = ct => budget.AcquireAsync("hyperliquid", 25, ct) };
        await using var db = database.Context(owner);
        var store = MonitorTestPaths.Store(db, TestUnitOfWork.For(db));
        var coordinator = Coordinator(db, owner, reader, clock: clock, orders: orders);

        var busy = await Assert.ThrowsAsync<MonitorAdmissionException>(async () =>
            await coordinator.RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        Assert.Equal((true, 20), (busy.VenueBusy, busy.RetryAfter));
        db.ChangeTracker.Clear();
        var account = await db.Accounts.SingleAsync();
        Assert.NotEqual("error", account.SyncStatus);
        Assert.Null(account.LastSyncError);
        Assert.Null(account.LastSyncedAtUtc);
        Assert.Equal(0, await db.Fills.CountAsync());
        var row = (await store.FindAsync(id, default))!;
        Assert.Equal((0, "idle", (string?)null, "idle"), (row.ConsecutiveFailures, row.State, row.Error, row.ManualState));
        Assert.Null(row.LeaseUntilUtc);
        // No owner cooldown and no venue deadline: the refill time is only the answer's Retry-After.
        Assert.False(row.NextManualAllowedAtUtc > clock.Now);
        Assert.Null(await server.VenueRetryAtAsync("hyperliquid", default));

        // Retried once the bucket has refilled: the account read is served, and the order read the budget then refuses
        // leaves the committed import and an honest notice, not a sync failure.
        clock.Now = clock.Now.AddSeconds(20);
        Assert.True(await coordinator.RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        db.ChangeTracker.Clear();
        account = await db.Accounts.SingleAsync();
        Assert.Equal("synced", account.SyncStatus);
        Assert.Contains("the venue was busy", account.HistoryNotice);
        Assert.Equal(2, await db.Fills.CountAsync());
        Assert.Null(await server.VenueRetryAtAsync("hyperliquid", default));

        // A later refresh reads the same fills again without duplicating them.
        clock.Now = clock.Now.AddMinutes(10);
        Assert.True(await Coordinator(db, owner, new Reader { Shape = read => venue.Shape(read, clock.Now) }, clock: clock)
            .RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.Fills.CountAsync());

        // A venue's own 429 still fails the refresh and holds the venue.
        clock.Now = clock.Now.AddMinutes(10);
        var deadline = clock.Now.AddSeconds(600);
        Assert.False(await Coordinator(db, owner, new Reader { Failure = new VenueRateLimitException(deadline) }, clock: clock)
            .RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        db.ChangeTracker.Clear();
        Assert.Equal("error", (await db.Accounts.SingleAsync()).SyncStatus);
        Assert.Equal(deadline, await server.VenueRetryAtAsync("hyperliquid", default));
    }

    /// <summary>
    /// trk #210 review: while the hold a refused Refresh left on the venue lasts, another Refresh is answered "venue busy" at
    /// admission with the hold's remaining time. It never reaches the venue reader or the budget, starts no cooldown and
    /// records nothing; once the hold has passed the Refresh runs.
    /// </summary>
    [PostgresFact]
    public async Task A_refresh_inside_the_venue_budget_hold_is_answered_venue_busy_without_reading()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var clock = new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        await using var data = NpgsqlDataSource.Create(database.ConnectionString);
        var server = new ServerStateStore(data);
        var budget = new VenueRequestBudget(new VenueBudgetStore(data, clock), server,
            [new VenueRequestLimit("hyperliquid", 60, "test")], new VenueBudgetOptions(), clock);
        using (VenueReadScope.Monitor()) await budget.AcquireAsync("hyperliquid", 30, default);
        var reads = 0;
        // The account read needs 20 tokens: 20 s away, past the monitor's 15 s wait.
        var reader = new Reader { BeforeRead = ct => { Interlocked.Increment(ref reads); return budget.AcquireAsync("hyperliquid", 20, ct); } };
        await using var db = database.Context(owner);
        var store = MonitorTestPaths.Store(db, TestUnitOfWork.For(db));
        var coordinator = Coordinator(db, owner, reader, clock: clock, orders: new Orders());

        var refused = await Assert.ThrowsAsync<MonitorAdmissionException>(async () =>
            await coordinator.RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        Assert.Equal((true, 20, 1), (refused.VenueBusy, refused.RetryAfter, reads));
        var heldUntil = await server.VenueBudgetHeldUntilAsync("hyperliquid", default);
        Assert.Equal(clock.Now.AddSeconds(20), heldUntil);

        // A second Refresh (another tab, a batch, a script) inside the hold never reaches the reader.
        clock.Now = clock.Now.AddSeconds(5);
        var held = await Assert.ThrowsAsync<MonitorAdmissionException>(() => coordinator.AdmitRefreshAsync(id, "api", default));
        Assert.Equal((true, 15, 1), (held.VenueBusy, held.RetryAfter, reads));
        db.ChangeTracker.Clear();
        var row = (await store.FindAsync(id, default))!;
        Assert.Equal((0, "idle", "idle"), (row.ConsecutiveFailures, row.State, row.ManualState));
        Assert.Null(row.LeaseUntilUtc);
        Assert.False(row.NextManualAllowedAtUtc > clock.Now);
        Assert.Equal(heldUntil, await server.VenueBudgetHeldUntilAsync("hyperliquid", default));
        Assert.Null(await server.VenueRetryAtAsync("hyperliquid", default));
        var account = await db.Accounts.SingleAsync();
        Assert.Null(account.LastSyncError);

        // Once the hold has passed the Refresh is admitted and reads the venue.
        clock.Now = clock.Now.AddSeconds(15);
        Assert.True(await coordinator.RunAsync(await coordinator.AdmitRefreshAsync(id, "api", default), default));
        Assert.Equal(2, reads);
    }
}
