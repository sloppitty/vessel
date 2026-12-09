using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using System.Reflection;
using Vessel.Application.MarketData;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Application.Paper;
using Vessel.Application.Plays;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Markets;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Paper;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Persistence;
using Vessel.Worker;
using Vessel.Domain.Common;

namespace Vessel.Tests;

// Real monitor tests use the same database-wide venue advisory key even in a different synthetic schema.
[CollectionDefinition("Paper worker server state", DisableParallelization = true)]
public sealed class PaperWorkerServerStateCollection;

[Collection("Paper worker server state")]
public sealed class PaperWorkerPostgresTests
{
    private static readonly DateTimeOffset Open = new(2026, 10, 20, 12, 1, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task Newly_closed_minute_waits_for_settlement_before_it_can_advance_a_frontier()
    {
        await using var f = await Fixture.CreateAsync();
        f.Clock.Now = Open.AddMinutes(2).AddMilliseconds(1);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            (await db.PaperSettings.SingleAsync()).CheckIntervalMinutes = 60;
            await db.SaveChangesAsync();
        }
        await f.Scheduler.TickAsync(default);
        Assert.Equal(Open.AddMinutes(1).ToUnixTimeMilliseconds() - 1, f.Reader.Last!.Value.To);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.All(await db.PaperSimulations.ToListAsync(), s =>
            {
                Assert.Equal(Open.AddMinutes(1), s.CheckpointUtc);
                Assert.Equal(f.Clock.GetUtcNow().AddMinutes(60), s.NextCheckAtUtc);
            });
        }
    }

    [PostgresFact]
    public async Task An_account_arithmetic_failure_preserves_its_frontier_without_starving_another_owner_or_heartbeat()
    {
        await using var f = await Fixture.CreateAsync(failFirstOwnerCapital: true);
        await f.Scheduler.StartAsync(default);
        try
        {
            await EventuallyAsync(() => File.Exists(f.Heartbeat));
            await using var failed = f.Database.Context(f.Owners[0]);
            await using var healthy = f.Database.Context(f.Owners[1]);
            Assert.Empty(await failed.PaperExecutions.ToListAsync());
            Assert.All(await failed.PaperSimulations.ToListAsync(), s =>
            {
                Assert.Equal(Open, s.CheckpointUtc);
                Assert.True(s.NextCheckAtUtc > f.Clock.GetUtcNow());
                Assert.Contains("Simulation evaluation failed", s.IssuesJson);
            });
            Assert.Equal(2, await healthy.PaperExecutions.CountAsync());
        }
        finally { await f.Scheduler.StopAsync(default); }
    }

    [PostgresTheory]
    [InlineData("malformed")]
    [InlineData("transport")]
    [InlineData("timeout")]
    public async Task A_coin_read_failure_does_not_create_a_real_venue_cooldown_or_starve_other_symbols(string failure)
    {
        await using var f = await Fixture.CreateAsync(separateOwnerSymbols: true);
        f.Reader.FailingContract = "BTC";
        f.Reader.Failure = failure switch
        {
            "malformed" => new FormatException("Synthetic malformed candle."),
            "transport" => new HttpRequestException("Synthetic coin read failure."),
            _ => new OperationCanceledException("Synthetic public-read timeout.")
        };
        await f.Scheduler.TickAsync(default);
        Assert.Null(await f.Services.GetRequiredService<IServerStateStore>().VenueRetryAtAsync("hyperliquid", default));
        await using var failed = f.Database.Context(f.Owners[0]);
        await using var healthy = f.Database.Context(f.Owners[1]);
        Assert.Empty(await failed.PaperExecutions.ToListAsync());
        Assert.All(await failed.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
        Assert.Equal(2, await healthy.PaperExecutions.CountAsync());
        Assert.Equal(2, f.Reader.Reads);
    }

    [PostgresFact]
    public async Task A_tick_of_slow_reads_longer_than_the_stale_limit_never_trips_the_watchdog()
    {
        // Issue #105: each read finishing is progress, so only one read (at most the 20-second venue deadline) counts
        // against the limit. Here each read takes 6 minutes of a 10-minute limit and the tick takes 12.
        await using var f = await Fixture.CreateAsync(separateOwnerSymbols: true);
        var progress = f.Progress;
        var exit = new WorkerExit();
        var lifetime = new StoppingLifetime();
        var watchdog = new WorkerWatchdog(progress, [new("paper", TimeSpan.FromMinutes(10))], f.Clock, lifetime, exit,
            NullLogger<WorkerWatchdog>.Instance);
        var checks = new List<bool>();
        f.Reader.BeforeReturn = () =>
        {
            f.Clock.Now = f.Clock.Now.AddMinutes(6);
            checks.Add(watchdog.Check());
        };
        await f.Scheduler.TickAsync(default);
        Assert.Equal(2, f.Reader.Reads);
        Assert.Equal([false, false], checks);
        Assert.False(lifetime.Stopped);
        Assert.Equal(f.Clock.Now, progress.Last("paper"));
        Assert.Equal(0, exit.Code);
    }

    [PostgresFact]
    public async Task Each_paper_venue_is_evaluated_against_its_own_candles()
    {
        await using var f = await Fixture.CreateAsync(secondVenue: true);
        // Same contract on both venues: a shared window would hand the second account Hyperliquid's touching candles.
        f.Second.Away = true;
        await f.Scheduler.TickAsync(default);
        Assert.Equal(1, f.Reader.Reads);
        Assert.Equal(1, f.Second.Reads);
        Assert.Equal("BTC", f.Reader.Last!.Value.Contract);
        Assert.Equal("BTC", f.Second.Last!.Value.Contract);
        await using var first = f.Database.Context(f.Owners[0]);
        await using var second = f.Database.Context(f.Owners[1]);
        Assert.Equal(2, await first.PaperExecutions.CountAsync());
        Assert.Empty(await second.PaperExecutions.ToListAsync());
        Assert.All(await second.PaperSimulations.ToListAsync(), s => Assert.Equal(Open.AddMinutes(2), s.CheckpointUtc));
    }

    [PostgresFact]
    public async Task A_venue_without_its_reader_fails_the_tick_after_the_other_venues_progress()
    {
        await using var f = await Fixture.CreateAsync(secondVenue: true, secondReaderMissing: true);
        // A missing reader is a server configuration fault: the tick throws, so the scheduler writes no heartbeat.
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Scheduler.TickAsync(default));
        Assert.Equal(1, f.Reader.Reads);
        await using var first = f.Database.Context(f.Owners[0]);
        await using var held = f.Database.Context(f.Owners[1]);
        Assert.Equal(2, await first.PaperExecutions.CountAsync());
        Assert.Empty(await held.PaperExecutions.ToListAsync());
        Assert.All(await held.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
    }

    [PostgresFact]
    public async Task A_venue_in_backoff_does_not_hold_another_paper_venue()
    {
        await using var f = await Fixture.CreateAsync(secondVenue: true);
        var server = f.Services.GetRequiredService<IServerStateStore>();
        await server.DeferVenueAsync("hyperliquid", f.Clock.GetUtcNow().AddMinutes(5), f.Clock.GetUtcNow(), default);
        await f.Scheduler.TickAsync(default);
        Assert.Equal(0, f.Reader.Reads);
        Assert.Equal(1, f.Second.Reads);
        await using var held = f.Database.Context(f.Owners[0]);
        await using var other = f.Database.Context(f.Owners[1]);
        Assert.Empty(await held.PaperExecutions.ToListAsync());
        Assert.All(await held.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
        Assert.Equal(2, await other.PaperExecutions.CountAsync());
        Assert.Null(await server.VenueRetryAtAsync(Fixture.SecondVenueId, default));
    }

    [PostgresFact]
    public async Task A_rate_limit_defers_only_its_own_venue()
    {
        await using var f = await Fixture.CreateAsync(secondVenue: true);
        var retryAt = f.Clock.GetUtcNow().AddMinutes(5);
        f.Reader.FailingContract = "BTC";
        f.Reader.Failure = new VenueRateLimitException(retryAt);
        await f.Scheduler.TickAsync(default);
        var server = f.Services.GetRequiredService<IServerStateStore>();
        Assert.Equal(retryAt, await server.VenueRetryAtAsync("hyperliquid", default));
        Assert.Null(await server.VenueRetryAtAsync(Fixture.SecondVenueId, default));
        await using var limited = f.Database.Context(f.Owners[0]);
        await using var other = f.Database.Context(f.Owners[1]);
        Assert.Empty(await limited.PaperExecutions.ToListAsync());
        Assert.Equal(2, await other.PaperExecutions.CountAsync());
    }

    [PostgresFact]
    public async Task Full_real_capacity_on_one_venue_does_not_hold_another_paper_venue()
    {
        await using var f = await Fixture.CreateAsync(secondVenue: true);
        await using (var db = f.Database.Context(f.Owners[0]))
        {
            for (var i = 0; i < 4; i++)
            {
                var account = new Account(Guid.NewGuid(), f.Owners[0], "hyperliquid", "Running real monitor", TradingMode.Real);
                db.AddRange(account, new MonitorAccount
                {
                    OwnerId = account.OwnerId, AccountId = account.Id, ManualState = "running",
                    RequestId = Guid.NewGuid(), LeaseHolder = "real-worker", LeaseUntilUtc = f.Clock.GetUtcNow().AddMinutes(5), Generation = 1
                });
            }
            await db.SaveChangesAsync();
        }
        await f.Scheduler.TickAsync(default);
        Assert.Equal(0, f.Reader.Reads);
        Assert.Equal(1, f.Second.Reads);
        await using var other = f.Database.Context(f.Owners[1]);
        Assert.Equal(2, await other.PaperExecutions.CountAsync());
    }

    [PostgresFact]
    public async Task A_candle_price_a_decimal_cannot_hold_exactly_is_rejected_not_rounded()
    {
        await using var f = await Fixture.CreateAsync();
        // 29 fractional digits: decimal.Parse would silently round this to 101 and simulate on it.
        f.Reader.High = "101.00000000000000000000000000001";
        await f.Scheduler.TickAsync(default);
        Assert.Null(await f.Services.GetRequiredService<IServerStateStore>().VenueRetryAtAsync("hyperliquid", default));
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.Empty(await db.PaperExecutions.ToListAsync());
            Assert.All(await db.PaperSimulations.ToListAsync(), s =>
            {
                Assert.Equal(Open, s.CheckpointUtc);
                // A deterministic source failure: the five-minute recovery timer starts, as for other malformed candles.
                Assert.Equal(f.Clock.GetUtcNow(), s.SourceFailureSinceUtc);
                Assert.Contains("candle read failed", s.IssuesJson);
            });
        }
    }

    private sealed class StoppingLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public bool Stopped;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }

    [PostgresFact]
    public async Task An_actual_venue_rate_limit_still_shares_its_deadline_and_stops_further_public_reads()
    {
        await using var f = await Fixture.CreateAsync(separateOwnerSymbols: true);
        f.Reader.FailingContract = "BTC";
        var retryAt = f.Clock.GetUtcNow().AddMinutes(5);
        f.Reader.Failure = new VenueRateLimitException(retryAt);
        await f.Scheduler.TickAsync(default);
        Assert.Equal(retryAt, await f.Services.GetRequiredService<IServerStateStore>().VenueRetryAtAsync("hyperliquid", default));
        Assert.Equal(1, f.Reader.Reads);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.Empty(await db.PaperExecutions.ToListAsync());
        }
    }

    [PostgresFact]
    public async Task Replicas_share_one_bounded_instrument_read_and_never_duplicate_private_decisions()
    {
        await using var f = await Fixture.CreateAsync();
        await Task.WhenAll(f.Scheduler.TickAsync(default), f.Scheduler.TickAsync(default));
        Assert.Equal(1, f.Reader.Reads);
        Assert.Equal(("BTC", "1m", Open.ToUnixTimeMilliseconds(), Open.AddMinutes(2).ToUnixTimeMilliseconds() - 1),
            f.Reader.Last);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.Equal(2, await db.PaperExecutions.CountAsync());
            Assert.Equal(1, await db.PaperLedgerEntries.CountAsync());
            Assert.All(await db.Plays.ToListAsync(), p => Assert.Equal(PlayStatus.Open, p.Status));
        }
        await f.Scheduler.TickAsync(default);
        Assert.Equal(1, f.Reader.Reads);
    }

    [PostgresFact]
    public async Task Suspended_owner_is_rechecked_after_shared_public_read_before_private_execution()
    {
        await using var f = await Fixture.CreateAsync();
        f.Reader.BeforeReturn = () => f.Directory.Suspended = f.Owners[0];
        await f.Scheduler.TickAsync(default);
        Assert.Equal(1, f.Reader.Reads);
        await using var suspended = f.Database.Context(f.Owners[0]);
        await using var active = f.Database.Context(f.Owners[1]);
        Assert.Empty(await suspended.PaperExecutions.ToListAsync());
        Assert.Equal(2, await active.PaperExecutions.CountAsync());
        Assert.All(await suspended.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
    }

    [PostgresFact]
    public async Task Tick_budget_never_splits_or_strands_an_accounts_active_siblings()
    {
        await using var f = await Fixture.CreateAsync(maxPlaysPerTick: 1);
        await f.Scheduler.TickAsync(default);
        await using (var first = f.Database.Context(f.Owners[0]))
        {
            Assert.Equal(2, await first.PaperExecutions.CountAsync());
            Assert.All(await first.PaperSimulations.ToListAsync(), s => Assert.Equal(Open.AddMinutes(2), s.CheckpointUtc));
        }
        await f.Scheduler.TickAsync(default);
        await using var second = f.Database.Context(f.Owners[1]);
        Assert.Equal(2, await second.PaperExecutions.CountAsync());
        Assert.All(await second.PaperSimulations.ToListAsync(), s => Assert.Equal(Open.AddMinutes(2), s.CheckpointUtc));
    }

    [PostgresFact]
    public async Task Public_instrument_groups_are_read_first_then_apply_one_chronological_account_timeline()
    {
        await using var f = await Fixture.CreateAsync(crossInstrumentLoss: true);
        await f.Scheduler.TickAsync(default);
        Assert.Equal(2, f.Reader.Reads);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.Equal(1000, await db.PaperLedgerEntries.SumAsync(x => x.AmountUsd));
            var other = await db.Plays.SingleAsync(p => p.ContractId == "ETH");
            Assert.Equal(29, await db.PaperExecutions.Where(e => e.PlayId == other.Id && e.Role == "entry").SumAsync(e => e.Quantity));
            Assert.Equal("ready", (await db.PaperSimulations.FindAsync(other.Id))!.State);
        }
    }

    [PostgresFact]
    public async Task Sibling_revision_during_public_reads_invalidates_all_prepared_account_decisions()
    {
        await using var f = await Fixture.CreateAsync();
        f.Reader.BeforeReturn = () =>
        {
            using var db = f.Database.Context(f.Owners[0]);
            var play = db.Plays.First();
            // A plan revision on a sibling is enough: the fetched account set no longer proves a common frontier.
            play.ChangePlan(PlayDocuments.Serialize(PlayDocuments.Read(play.Plan) with { Size = "101" }), "During read", Open);
            db.SaveChanges();
        };
        await f.Scheduler.TickAsync(default);
        await using var first = f.Database.Context(f.Owners[0]);
        Assert.Empty(await first.PaperExecutions.ToListAsync());
        Assert.All(await first.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
        await using var other = f.Database.Context(f.Owners[1]);
        Assert.Equal(2, await other.PaperExecutions.CountAsync());
    }

    [PostgresFact]
    public async Task Full_real_venue_capacity_defers_paper_without_advancing_private_frontiers()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = f.Database.Context(f.Owners[0]))
        {
            for (var i = 0; i < 4; i++)
            {
                var account = new Account(Guid.NewGuid(), f.Owners[0], "hyperliquid", "Running real monitor", TradingMode.Real);
                db.AddRange(account, new MonitorAccount
                {
                    OwnerId = account.OwnerId, AccountId = account.Id, ManualState = "running",
                    RequestId = Guid.NewGuid(), LeaseHolder = "real-worker", LeaseUntilUtc = f.Clock.GetUtcNow().AddMinutes(5), Generation = 1
                });
            }
            await db.SaveChangesAsync();
        }
        await f.Scheduler.TickAsync(default);
        Assert.Equal(0, f.Reader.Reads);
        foreach (var owner in f.Owners)
        {
            await using var db = f.Database.Context(owner);
            Assert.Empty(await db.PaperExecutions.ToListAsync());
            Assert.All(await db.PaperSimulations.ToListAsync(), s => Assert.Equal(Open, s.CheckpointUtc));
        }
    }

    [PostgresFact]
    public async Task A_paper_read_in_progress_uses_one_venue_slot_without_making_account_row_writers_wait()
    {
        await using var f = await Fixture.CreateAsync();
        // Three of the four Hyperliquid slots run real monitor leases, none for the owner who refreshes below.
        var others = new[] { f.Owners[0], f.Owners[0], Guid.NewGuid() };
        foreach (var owner in others)
        {
            await using var db = f.Database.Context(owner);
            var running = new Account(Guid.NewGuid(), owner, "hyperliquid", "Running real monitor", TradingMode.Real);
            db.AddRange(running, new MonitorAccount
            {
                OwnerId = owner, AccountId = running.Id, ManualState = "running",
                RequestId = Guid.NewGuid(), LeaseHolder = "real-worker", LeaseUntilUtc = f.Clock.GetUtcNow().AddMinutes(5), Generation = 1
            });
            await db.SaveChangesAsync();
        }
        var refresher = f.Owners[1];
        var real = new Account(Guid.NewGuid(), refresher, "hyperliquid", "Real", TradingMode.Real);
        await using (var db = f.Database.Context(refresher))
        {
            db.Add(real);
            await db.SaveChangesAsync();
        }
        async Task<bool> AdmitUnderAccountRowAsync()
        {
            await using var scope = f.Services.GetRequiredService<IOwnerScopeFactory>().Create(refresher);
            var workspace = scope.Services.GetRequiredService<Vessel.Application.Workspace.IWorkspaceStore>();
            var monitor = scope.Services.GetRequiredService<IMonitorStore>();
            return await scope.Services.GetRequiredService<IUnitOfWork>().ExecuteAsync(() => workspace.WithAccountLockAsync(real.Id,
                _ => monitor.ReadCapacityAsync("hyperliquid", f.Clock.GetUtcNow(), default), default), default);
        }
        async Task WriteAccountRowAsync()
        {
            await using var scope = f.Services.GetRequiredService<IOwnerScopeFactory>().Create(refresher);
            var workspace = scope.Services.GetRequiredService<Vessel.Application.Workspace.IWorkspaceStore>();
            await scope.Services.GetRequiredService<IUnitOfWork>().ExecuteAsync(() =>
                workspace.WithAccountLockAsync(real.Id, _ => Task.FromResult(true), default), default);
        }

        f.Reader.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var tick = f.Scheduler.TickAsync(default);
        await f.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            // Admission holds the account row while it checks capacity; the paper read counts as the fourth slot.
            var admission = AdmitUnderAccountRowAsync();
            var writer = WriteAccountRowAsync();
            var limit = TimeSpan.FromSeconds(3);
            Assert.False(await admission.WaitAsync(limit));
            await writer.WaitAsync(limit);
            Assert.False(tick.IsCompleted);
        }
        finally { f.Reader.Hold.TrySetResult(); }
        await tick.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await AdmitUnderAccountRowAsync());
    }

    [PostgresFact]
    public async Task Healthy_empty_scan_writes_heartbeat_but_failed_schema_scan_does_not()
    {
        await using var f = await Fixture.CreateAsync();
        f.Directory.Empty = true;
        await f.Scheduler.StartAsync(default);
        try
        {
            await EventuallyAsync(() => File.Exists(f.Heartbeat));
            var fields = (await File.ReadAllTextAsync(f.Heartbeat)).Split(' ');
            Assert.Equal([f.Clock.GetUtcNow().ToUnixTimeSeconds().ToString(), "120"], fields);
        }
        finally { await f.Scheduler.StopAsync(default); }
        Assert.Equal(0, f.Reader.Reads);

        var missing = f.Heartbeat + ".unmigrated";
        await using var data = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(f.Database.ConnectionString)
            { SearchPath = "paper_deliberately_unmigrated" }.ConnectionString);
        using var broken = new PaperScheduler(f.Services.GetRequiredService<IOwnerScopeFactory>(), f.Directory, data,
            f.Services.GetRequiredService<IServerStateStore>(), new() { HeartbeatFile = missing }, f.Clock,
            NullLogger<PaperScheduler>.Instance, new Vessel.Worker.WorkerProgress(TimeProvider.System));
        await broken.StartAsync(default);
        try
        {
            await Task.Delay(100);
            Assert.False(File.Exists(missing));
            await Assert.ThrowsAsync<PostgresException>(() => broken.TickAsync(default));
        }
        finally { await broken.StopAsync(default); }
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, limit.Token);
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Open.AddMinutes(2).AddSeconds(10);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Fault injection is at the account-store boundary; all other reads/writes use real PostgreSQL.
    public class FailingCapitalStore : DispatchProxy
    {
        public IPaperStore Inner = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPaperStore.TimelineCapitalAsync))
                throw new OverflowException("Synthetic account-local arithmetic failure.");
            try { return method.Invoke(Inner, args); }
            catch (TargetInvocationException error) when (error.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
                throw;
            }
        }
    }
    private sealed class Directory(Guid[] ids) : IJournalOwnerDirectory
    {
        public Guid? Suspended;
        public bool Empty;
        public Task<JournalOwnerStatus> StatusAsync(Guid ownerId, CancellationToken cancellationToken) =>
            Task.FromResult(!ids.Contains(ownerId) ? JournalOwnerStatus.Unknown :
                Suspended == ownerId ? JournalOwnerStatus.Suspended : JournalOwnerStatus.Active);
        public Task<IReadOnlyList<Guid>> ActiveOwnersAsync(Guid? after, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>(Empty ? [] : ids.Where(x => x != Suspended &&
                (after is null || x.CompareTo(after.Value) > 0)).Order().Take(limit).ToArray());
    }
    private sealed class Reader : ICandleReader
    {
        public string VenueId { get; init; } = "hyperliquid";
        /// <summary>Prices 20 above the plan's entry, so nothing touches.</summary>
        public bool Away;
        /// <summary>Venue text for every candle's high, when set.</summary>
        public string? High;
        public int Reads;
        public Action? BeforeReturn;
        public bool CrossInstrumentLoss;
        public string? FailingContract;
        public Exception? Failure;
        public (string Contract, string Interval, long From, long To)? Last;
        public Task<IReadOnlyList<VenueCandle>> ReadCandlesAsync(string contractId, string interval, long fromMs, long toMs,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            Last = (contractId, interval, fromMs, toMs);
            if (contractId == FailingContract && Failure is not null)
                return Task.FromException<IReadOnlyList<VenueCandle>>(Failure);
            BeforeReturn?.Invoke();
            IReadOnlyList<VenueCandle> candles = Enumerable.Range(0, 2).Select(i =>
            {
                var loss = CrossInstrumentLoss && contractId == "BTC" && i == 1;
                var (open, high, low) = loss ? ("70", "71", "69") : Away ? ("120", "121", "119") : ("100", "101", "99");
                return new VenueCandle(Open.AddMinutes(i).ToUnixTimeMilliseconds(), Open.AddMinutes(i + 1).ToUnixTimeMilliseconds() - 1,
                    open, High ?? high, low, open, "1", 1);
            }).ToArray();
            if (Hold is not { } hold) return Task.FromResult(candles);
            Started.TrySetResult();
            return hold.Task.ContinueWith(_ => candles, TaskScheduler.Default);
        }
        /// <summary>When set, a read stays in progress until this completes.</summary>
        public TaskCompletionSource? Hold;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Fixture(CoreDatabase database, ServiceProvider services, Guid[] owners, Reader reader, Reader second,
        Directory directory, Clock clock, string heartbeat, PaperScheduler scheduler, WorkerProgress progress) : IAsyncDisposable
    {
        public const string SecondVenueId = "paper-second";
        /// <summary>A second paper-capable venue with its own public candles, standing in for any future adapter.</summary>
        public static readonly VenueDescriptor SecondVenue = new(SecondVenueId, "Second", "read-only", VenueSources.EvmAddress,
            VenueCapabilities.None with { Candles = true, PaperExecution = true });

        public CoreDatabase Database { get; } = database;
        public ServiceProvider Services { get; } = services;
        public Guid[] Owners { get; } = owners;
        public Reader Reader { get; } = reader;
        /// <summary>The second venue's candle reader; the second owner's account is on it when the fixture asks.</summary>
        public Reader Second { get; } = second;
        public Directory Directory { get; } = directory;
        public Clock Clock { get; } = clock;
        public string Heartbeat { get; } = heartbeat;
        public PaperScheduler Scheduler { get; } = scheduler;
        public WorkerProgress Progress { get; } = progress;

        public static async Task<Fixture> CreateAsync(int maxPlaysPerTick = 200, bool crossInstrumentLoss = false,
            bool failFirstOwnerCapital = false, bool separateOwnerSymbols = false, bool secondVenue = false,
            bool secondReaderMissing = false)
        {
            var database = await CoreDatabase.CreateAsync();
            if (secondVenue)
            {
                // The schema still holds the owner's Hyperliquid-only paper rule. This throwaway copy lifts it to stand in
                // for a future second paper venue; the scheduler itself must not depend on which venue that is.
                await using var admin = NpgsqlDataSource.Create(database.ConnectionString);
                await using var drop = admin.CreateCommand("""ALTER TABLE accounts DROP CONSTRAINT "CK_accounts_paper" """);
                await drop.ExecuteNonQueryAsync();
            }
            var owners = new[] { Guid.NewGuid(), Guid.NewGuid() }.Order().ToArray();
            foreach (var owner in owners)
            {
                await using var db = database.Context(owner);
                var portfolio = new Portfolio(Guid.NewGuid(), owner, "Paper", tradingMode: TradingMode.Paper);
                var venue = secondVenue && owner == owners[1] ? SecondVenueId : "hyperliquid";
                var account = new Account(Guid.NewGuid(), owner, venue, "Paper", TradingMode.Paper, 4000);
                account.Configure(portfolio.Id, null, null);
                db.AddRange(portfolio, account, PaperLedgerEntry.Seed(owner, account.Id, 4000, Open.AddHours(-1)),
                    new PaperSettings { OwnerId = owner, Enabled = true, CheckIntervalMinutes = 1 });
                for (var i = 0; i < 2; i++)
                {
                    var size = crossInstrumentLoss ? i == 0 ? "1000" : "2900" : "100";
                    var plan = new PlayPlanDocument("long", "margin", size, crossInstrumentLoss && i == 0 ? "10" : "1", null,
                        [new("e", "Entry", "#ffffff", "100", "100",
                            crossInstrumentLoss ? i == 0 ? [new("s", "price", "70", "100")] : [] : [new("s", "price", "90", "100")],
                            crossInstrumentLoss ? [] : [new("t", "price", "110", "100")])],
                        new("", "", "", ""));
                    var contract = separateOwnerSymbols && owner == owners[1] || crossInstrumentLoss && i == 1 ? "ETH" : "BTC";
                    var play = new Play(Guid.NewGuid(), account, new PerpetualInstrument(venue, contract),
                        InstrumentSource.Venue, PlayDocuments.Serialize(plan), Open.AddMinutes(-1));
                    var planned = play.MarkPlanned(Open.AddMinutes(-1));
                    db.AddRange(play, planned.Change, planned.Revision,
                        new PaperSimulation { OwnerId = owner, AccountId = account.Id, PlayId = play.Id,
                            CheckpointUtc = Open, NextCheckAtUtc = Open.AddMinutes(1) },
                        new PaperPlanActivation { Id = Guid.NewGuid(), OwnerId = owner, AccountId = account.Id,
                            PlayId = play.Id, PlanVersion = 1, PlanJson = play.Plan, EffectiveAtUtc = Open },
                        new PaperReservation { OwnerId = owner, AccountId = account.Id, PlayId = play.Id, AmountUsd = decimal.Parse(size) });
                }
                await db.SaveChangesAsync();
            }
            var directory = new Directory(owners);
            var reader = new Reader { CrossInstrumentLoss = crossInstrumentLoss };
            var second = new Reader { VenueId = SecondVenueId };
            var clock = new Clock();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Vessel"] = database.ConnectionString }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IJournalOwnerDirectory>(directory);
            services.AddScoped<IJournalOwnerContext, AssignedOwnerContext>();
            services.AddScoped<IVenueRegistry>(_ => new VenueRegistry(
                [VenueDescriptor.Manual, Vessel.Infrastructure.Venues.Hyperliquid.HyperliquidPerpetualReader.Descriptor, SecondVenue],
                [new FixtureReader()], [], secondReaderMissing ? [reader] : [reader, second], [], [], [], []));
            services.AddVesselPersistence(config);
            services.AddPaperTrading();
            // The monitor store (venue capacity reads) takes the default monitor settings, as a host binds them.
            services.AddSingleton(new Vessel.Application.Monitoring.MonitorOptions());
            if (failFirstOwnerCapital)
                services.AddScoped<IPaperStore>(scope =>
                {
                    var inner = new PaperStore(scope.GetRequiredService<VesselDbContext>(), scope.GetRequiredService<UnitOfWork>());
                    if (inner.OwnerId != owners[0]) return inner;
                    var proxy = DispatchProxy.Create<IPaperStore, FailingCapitalStore>();
                    ((FailingCapitalStore)proxy).Inner = inner;
                    return proxy;
                });
            var provider = services.BuildServiceProvider();
            var heartbeat = Path.Combine(Path.GetTempPath(), "vessel-paper-test-" + Guid.NewGuid().ToString("N"));
            var progress = new WorkerProgress(clock);
            var scheduler = new PaperScheduler(provider.GetRequiredService<IOwnerScopeFactory>(), directory,
                provider.GetRequiredService<NpgsqlDataSource>(), provider.GetRequiredService<IServerStateStore>(),
                new() { HeartbeatFile = heartbeat, MaxPlaysPerTick = maxPlaysPerTick }, clock, NullLogger<PaperScheduler>.Instance,
                progress);
            return new(database, provider, owners, reader, second, directory, clock, heartbeat, scheduler, progress);
        }
        public async ValueTask DisposeAsync()
        {
            Scheduler.Dispose();
            await Services.DisposeAsync();
            await Database.DisposeAsync();
            if (File.Exists(Heartbeat)) File.Delete(Heartbeat);
        }
    }
}
