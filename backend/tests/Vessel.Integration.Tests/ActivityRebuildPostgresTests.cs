using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Vessel.Application.Activity;
using Vessel.Application.Ownership;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Persistence;
using Vessel.Persistence.Events;
using Vessel.Worker;

namespace Vessel.Tests;

/// <summary>
/// Issue #182: the worker rebuilds out-of-date Activity parts ahead of reads, one builder per account across replicas; a read
/// builds only an account never built and otherwise serves the last build with a notice; an incremental rebuild stores exactly
/// what a full rebuild stores; the in-memory fallback is unchanged.
/// </summary>
public sealed partial class ActivityReadModelPostgresTests
{
    /// <summary>What the worker does for one owner: every part that is not current, rebuilt if no one else holds it.</summary>
    private static async Task<int> WorkerStepAsync(ActivityReadModel model)
    {
        var (_, stale) = await model.StaleAsync(default);
        var rebuilt = 0;
        foreach (var account in stale)
            if (await model.TryRefreshAsync(account, default) == ActivityRefreshOutcome.Rebuilt) rebuilt++;
        return rebuilt;
    }

    private static async Task<int> WorkerStepAsync(CoreDatabase database, Guid owner)
    {
        await using var db = database.Context(owner);
        return await WorkerStepAsync(new ActivityReadModel(db, new ActivityStore(db), new ActivityReadModelState(), GoldenJournal.Venues()));
    }

    /// <summary>Every stored value of the read model except build identities and times (which a rebuild always renews).</summary>
    private static async Task<List<string>> ContentAsync(CoreDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT concat_ws(' ', 'part', account_id, owner_id, revision, observation_key, snapshot_at, snapshot_after, snapshot_before,
                snapshot_pinned, fill_count, operation_count, array_to_string(contracts, ','), coverage, unassigned_funding)
            FROM activity_projection_accounts
            UNION ALL SELECT concat_ws(' ', 'operation', account_id, operation_id, owner_id, last_occurred_at, contract_id,
                coalesce(direction, '-'), status, partial) FROM activity_operations
            UNION ALL SELECT concat_ws(' ', 'row', account_id, operation_id, owner_id, last_occurred_at, contract_identity, contract_native,
                coalesce(basis_notional, '-'), coalesce(basis_quantity, '-'), summary) FROM activity_operation_rows
            ORDER BY 1
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>Each stored operation's contract and the physical versions of its two rows.</summary>
    private static async Task<Dictionary<string, (string Contract, string Versions)>> VersionsAsync(CoreDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT o.operation_id, o.contract_id, o.xmin::text || '/' || r.xmin::text
            FROM activity_operations o JOIN activity_operation_rows r USING (account_id, operation_id)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        while (await reader.ReadAsync()) rows[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
        return rows;
    }

    private static async Task<long> ScalarAsync(CoreDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task SqlAsync(CoreDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<GoldenJournal> GoldenAsync(CoreDatabase database, Func<PlayOrderLink, bool>? leaveOut = null)
    {
        var j = new GoldenJournal();
        await using var db = database.Context(GoldenJournal.Owner);
        db.Portfolios.Add(j.Swing);
        db.Accounts.AddRange(j.Accounts);
        db.Plays.AddRange(j.Plays);
        db.PlanRevisions.AddRange(j.Revisions);
        db.StatusChanges.AddRange(j.StatusChanges);
        db.Orders.AddRange(j.Orders);
        db.Fills.AddRange(j.Fills);
        db.OrderLinks.AddRange(j.Links.Where(l => leaveOut is null || !leaveOut(l)));
        db.Snapshots.AddRange(j.Snapshots);
        await db.SaveChangesAsync();
        return j;
    }

    [PostgresFact]
    public async Task A_read_serves_an_outdated_part_from_its_last_build_and_wakes_the_worker()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 120);
        var venues = GoldenJournal.Venues();
        await using var paths = new Paths(database, seed.Owner, new Clock(End.AddDays(2)), venues);
        // Never built: the read builds every account itself, as before.
        var before = await SameAsync(paths, new(PageSize: "25"));
        var stored = await StoredAsync(database);
        Assert.Equal(3, (await BuildsAsync(database)).Count);

        await using (var writer = database.Context(seed.Owner))
        {
            (await writer.Fills.Where(f => f.AccountId == seed.Accounts[1].Id).OrderBy(f => f.OccurredAtUtc).FirstAsync()).Price += 1;
            await writer.SaveChangesAsync();
        }
        await using var listener = new NpgsqlConnection(database.ConnectionString);
        await listener.OpenAsync();
        string channel;
        await using (var name = new NpgsqlCommand($"SELECT {VesselNotifications.ChannelSql}", listener))
        {
            name.Parameters.AddWithValue("channel", VesselNotifications.ActivityRebuild);
            channel = (string)(await name.ExecuteScalarAsync())!;
        }
        var woken = 0;
        listener.Notification += (_, n) => { if (n.Channel == channel) Interlocked.Increment(ref woken); };
        await using (var listen = new NpgsqlCommand($"LISTEN \"{channel}\"", listener)) await listen.ExecuteNonQueryAsync();

        // Already built but out of date: served from its last build, with a notice for that account only, and nothing written.
        var page = await paths.Projected.PageAsync(new(PageSize: "25"), default);
        Assert.Equal(stored, await StoredAsync(database));
        Assert.Equal([seed.Accounts[1].Id], page.Coverage.Where(c => c.Notice == ActivityReadModel.OutdatedNotice).Select(c => c.AccountId));
        Assert.Equal(JsonDocument.Parse(before).RootElement.GetProperty("version").GetString(), page.Version);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref woken) == 0 && DateTime.UtcNow < deadline) await listener.WaitAsync(TimeSpan.FromMilliseconds(200));
        Assert.True(woken > 0, "The read did not wake the worker.");

        // The worker rebuilds that account only; the next read is the aggregate again, without the notice.
        var builds = await BuildsAsync(database);
        Assert.Equal(1, await WorkerStepAsync(paths.Model));
        var rebuilt = await BuildsAsync(database);
        Assert.NotEqual(builds[seed.Accounts[1].Id], rebuilt[seed.Accounts[1].Id]);
        Assert.Equal(builds.Where(b => b.Key != seed.Accounts[1].Id), rebuilt.Where(b => b.Key != seed.Accounts[1].Id));
        Assert.DoesNotContain(ActivityReadModel.OutdatedNotice, await SameAsync(paths, new(PageSize: "25")));

        // A part that is gone (never built, as for a new account) is built by the read again.
        await SqlAsync(database, $"DELETE FROM activity_projection_accounts WHERE account_id = '{seed.Accounts[2].Id}'");
        await SameAsync(paths, new(PageSize: "25"));
        Assert.Equal(3, (await BuildsAsync(database)).Count);
    }

    private static IHost RebuildHost(CoreDatabase database, Guid owner)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Vessel"] = database.ConnectionString,
            ["Vessel:Auth:OwnerId"] = owner.ToString(),
            ["Vessel:Identity:Origins:0"] = TestAuthentication.Origin,
            ["Vessel:Monitor:HeartbeatFile"] = Path.Combine(Path.GetTempPath(), "vessel-activity-" + Guid.NewGuid().ToString("N"))
        });
        builder.Logging.ClearProviders();
        Vessel.Worker.WorkerHost.Configure(builder);
        VesselEventTestHosting.ConfigureServices(builder.Services);
        builder.Services.Replace(ServiceDescriptor.Singleton<IJournalOwnerDirectory>(new ConfiguredOwnerDirectory(owner)));
        return builder.Build();
    }

    private static ActivityRebuilder Rebuilder(IHost host) => host.Services.GetServices<IHostedService>().OfType<ActivityRebuilder>().Single();

    [PostgresFact]
    public async Task The_worker_sweep_claims_and_rebuilds_stale_accounts_and_reports_progress()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 80);
        using var host = RebuildHost(database, seed.Owner);
        var rebuilder = Rebuilder(host);
        var progress = host.Services.GetRequiredService<WorkerProgress>();
        Assert.Null(progress.Last(ActivityRebuilder.ProgressName));
        Assert.Contains(new WatchedModule(ActivityRebuilder.ProgressName, TimeSpan.FromMinutes(10)),
            WorkerWatchdog.For(host.Services, host.Services.GetRequiredService<WorkerSettings>()));

        // Nothing built yet: every enabled real account (the disabled one is not in Activity).
        Assert.Equal(3, await rebuilder.SweepAsync(default));
        Assert.NotNull(progress.Last(ActivityRebuilder.ProgressName));
        Verified(await VerifyAsync(database, seed.Owner, GoldenJournal.Venues()));
        Assert.Equal(0, await rebuilder.SweepAsync(default));

        // History on one account and a changed position on another: those two only.
        await using (var writer = database.Context(seed.Owner))
        {
            (await writer.Fills.Where(f => f.AccountId == seed.Accounts[0].Id).OrderBy(f => f.OccurredAtUtc).FirstAsync()).Fee += 0.5m;
            (await writer.Snapshots.SingleAsync(s => s.AccountId == seed.Accounts[2].Id)).PositionsComplete = true;
            await writer.SaveChangesAsync();
        }
        var builds = await BuildsAsync(database);
        Assert.Equal(2, await rebuilder.SweepAsync(default));
        var rebuilt = await BuildsAsync(database);
        Assert.Equal(builds[seed.Accounts[1].Id], rebuilt[seed.Accounts[1].Id]);
        Verified(await VerifyAsync(database, seed.Owner, GoldenJournal.Venues()));

        // Memory mode keeps the in-memory aggregate and has nothing to rebuild.
        var memory = ActivityRebuildOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Vessel:Activity:ReadModel"] = "Memory" }).Build());
        Assert.False(memory.Enabled);
        Assert.Throws<InvalidOperationException>(() => ActivityRebuildOptions.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Vessel:Activity:RebuildInterval"] = "00:00:00.5" }).Build()));
    }

    [PostgresFact]
    public async Task Two_workers_never_build_the_same_account_at_once()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 200);
        using var first = RebuildHost(database, seed.Owner);
        using var second = RebuildHost(database, seed.Owner);

        // Two replicas sweep at once: every account is built by exactly one of them.
        var swept = await Task.WhenAll(Rebuilder(first).SweepAsync(default), Rebuilder(second).SweepAsync(default));
        Assert.Equal(3, swept.Sum());
        Assert.Equal(3, await ScalarAsync(database, "SELECT count(*) FROM activity_projection_accounts"));
        Verified(await VerifyAsync(database, seed.Owner, GoldenJournal.Venues()));

        // While another builder holds an account, a worker skips it at once and writes nothing; a waiting refresh (a read of a
        // never-built account, activity-rebuild) builds it only after the holder is done.
        await using (var writer = database.Context(seed.Owner))
        {
            (await writer.Fills.Where(f => f.AccountId == seed.Accounts[0].Id).OrderBy(f => f.OccurredAtUtc).FirstAsync()).Price += 1;
            await writer.SaveChangesAsync();
        }
        var content = await ContentAsync(database);
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync();
        var claim = await holder.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
                         $"SELECT pg_advisory_xact_lock(hashtextextended('vessel.activity-projection:{seed.Accounts[0].Id}', 0))", holder, claim))
            await hold.ExecuteNonQueryAsync();
        Assert.Equal(0, await Rebuilder(first).SweepAsync(default));
        await using var db = database.Context(seed.Owner);
        var model = new ActivityReadModel(db, new ActivityStore(db), new ActivityReadModelState(), GoldenJournal.Venues());
        Assert.Equal(ActivityRefreshOutcome.Busy, await model.TryRefreshAsync(seed.Accounts[0].Id, default));
        var waiting = model.RefreshAsync(seed.Accounts[0].Id, default);
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(content, await ContentAsync(database));
        await claim.CommitAsync();
        Assert.True(await waiting);
        Assert.Equal(0, await Rebuilder(second).SweepAsync(default));
        Verified(await VerifyAsync(database, seed.Owner, GoldenJournal.Venues()));
    }

    [PostgresTheory]
    [InlineData("fill")]
    [InlineData("order")]
    [InlineData("link")]
    [InlineData("unlink")]
    public async Task An_incremental_rebuild_stores_what_a_full_rebuild_stores(string change)
    {
        await using var database = await CoreDatabase.CreateAsync();
        // "link" starts without P5's links and adds them back; "unlink" removes them.
        var p5 = new GoldenJournal().Play["P5"].Id;
        var j = await GoldenAsync(database, change == "link" ? l => l.PlayId == p5 : null);
        Assert.Equal(2, await WorkerStepAsync(database, GoldenJournal.Owner));
        var versions = await VersionsAsync(database);
        string touched;
        await using (var writer = database.Context(GoldenJournal.Owner))
        {
            switch (change)
            {
                case "fill":
                    // A new execution on AVAX only: the open long is reduced again.
                    touched = "AVAX";
                    writer.Fills.Add(new ImportedFill
                    {
                        Id = Guid.NewGuid(), OwnerId = GoldenJournal.Owner, AccountId = j.Gross.Id, ContractId = "AVAX", SourceFillId = "late",
                        ExternalOrderId = "order-late", TransactionHash = "", Side = "sell", Direction = "Golden journal", PositionEffect = "close",
                        Quantity = 2, Price = 125, ClosedPnlUsd = 30, Fee = 0.01m, FeeToken = "USDC", FeeBasis = ExecutionFacts.FeeReported,
                        PnlBasis = ExecutionFacts.PnlGross, OccurredAtUtc = GoldenJournal.D(1).AddHours(2)
                    });
                    break;
                case "order":
                    // A resting DOGE order without fills.
                    touched = "DOGE";
                    writer.Orders.Add(TestOrders.For(j.Gross, "DOGE", "resting-doge", "buy", "open", 50));
                    break;
                case "link":
                    touched = "BTC";
                    var play = await writer.Plays.SingleAsync(p => p.Id == j.Play["P5"].Id);
                    foreach (var order in await writer.Orders.Where(o => o.ExternalOrderId == "order-a13" || o.ExternalOrderId == "order-a14").ToListAsync())
                        writer.OrderLinks.Add(new PlayOrderLink(play, order, order.ExternalOrderId == "order-a13" ? OrderLinkRole.Entry : OrderLinkRole.Exit,
                            order.ExternalOrderId == "order-a13" ? "e1" : null, null, OrderLinkState.Linked, OrderLinkSource.Owner, GoldenJournal.Now));
                    break;
                default:
                    touched = "BTC";
                    writer.OrderLinks.RemoveRange(await writer.OrderLinks.Where(l => l.PlayId == j.Play["P5"].Id).ToListAsync());
                    break;
            }
            await writer.SaveChangesAsync();
        }
        // Incremental: the account is rebuilt, and no operation of another contract is written again.
        Assert.Equal(1, await WorkerStepAsync(database, GoldenJournal.Owner));
        Verified(await VerifyAsync(database, GoldenJournal.Owner, GoldenJournal.Venues()));
        var after = await VersionsAsync(database);
        Assert.Contains(versions, v => v.Value.Contract != touched);
        foreach (var (id, (contract, physical)) in versions.Where(v => v.Value.Contract != touched))
            Assert.Equal(physical, after[id].Versions);
        if (change != "order")
            Assert.Contains(after, v => v.Value.Contract == touched && (!versions.TryGetValue(v.Key, out var old) || old.Versions != v.Value.Versions));
        var incremental = await ContentAsync(database);

        // Full: every part dropped and built again from the same facts.
        await SqlAsync(database, "DELETE FROM activity_projection_accounts");
        Assert.Equal(2, await WorkerStepAsync(database, GoldenJournal.Owner));
        Assert.Equal(incremental, await ContentAsync(database));
    }

    /// <summary>Drops one account's part after every transaction the read model commits, so the read never settles.</summary>
    private sealed class DropAfterCommit(string connection, Guid account) : DbTransactionInterceptor
    {
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var other = new NpgsqlConnection(connection);
            await other.OpenAsync(cancellationToken);
            await using var drop = new NpgsqlCommand($"DELETE FROM activity_projection_accounts WHERE account_id = '{account}'", other);
            await drop.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    [PostgresFact]
    public async Task A_read_that_cannot_settle_still_falls_back_to_the_in_memory_aggregate()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var seed = await SeedAsync(database, fills: 60);
        var venues = GoldenJournal.Venues();
        var clock = new Clock(End.AddDays(2));
        await using var db = new VesselDbContext(new DbContextOptionsBuilder<VesselDbContext>().UseNpgsql(database.ConnectionString)
            .AddInterceptors(new DropAfterCommit(database.ConnectionString, seed.Accounts[0].Id)).Options, new CoreOwner(seed.Owner));
        var model = new ActivityReadModel(db, new ActivityStore(db), new ActivityReadModelState(), venues);
        Assert.Null(await model.PageAsync(seed.Accounts.Select(a => a.Id).ToHashSet(), new ActivityFilter(null, null, null, null, null, null, null),
            1, 25, default));
        // The service then serves the in-memory aggregate, field for field.
        await using var memoryDb = database.Context(seed.Owner);
        await using var projectedDb = database.Context(seed.Owner);
        var memory = TestCollaborators.Activity(new ActivityStore(memoryDb), new WorkspaceStore(memoryDb, TestUnitOfWork.For(memoryDb), TimeProvider.System),
            clock, venues, marks: new Vessel.Application.MarketData.MarketContextCache(clock));
        var projected = TestCollaborators.Activity(new ActivityStore(projectedDb), new WorkspaceStore(projectedDb, TestUnitOfWork.For(projectedDb), TimeProvider.System),
            clock, venues, marks: new Vessel.Application.MarketData.MarketContextCache(clock), pages: model);
        Assert.Equal(JsonSerializer.Serialize(await memory.PageAsync(new(PageSize: "25"), default), Web),
            JsonSerializer.Serialize(await projected.PageAsync(new(PageSize: "25"), default), Web));
    }
}
