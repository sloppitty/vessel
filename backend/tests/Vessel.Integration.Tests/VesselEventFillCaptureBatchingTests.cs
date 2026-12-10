using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Vessel.Application.Events;
using Vessel.Application.Ownership;
using Vessel.Application.Plays;
using Vessel.Domain.Accounts;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Persistence;
using Vessel.Persistence.Events;
using Vessel.Domain.Common;

namespace Vessel.Tests;

/// <summary>
/// Set-based fill capture: one baseline read, one linked-order read and one batched identity claim per unit.
/// Claims and events must match the former per-order capture exactly, including claims that suppress events.
/// </summary>
public sealed class VesselEventFillCaptureBatchingTests
{
    /// <summary>The current schema: links reference orders by internal ID.</summary>
    private const string? Migration = null;

    [VesselEventPostgresFact]
    public async Task Mixed_orders_claim_exactly_as_before_and_emit_only_watched_fills_in_order()
    {
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, retro) = await SeedAsync(database, owner, now);
        await using var scope = new Scope(database, owner);
        await scope.Work.ExecuteAsync(async () => { await scope.Store.EnsureMonitoringBaselineAsync(account.Id, default); return true; }, default);
        await scope.Work.ExecuteAsync(async () =>
        {
            var planned = await scope.Db.Plays.SingleAsync(p => p.Id == play.Id);
            var retrospective = await scope.Db.Plays.SingleAsync(p => p.Id == retro.Id);
            Link(scope.Db, planned, "entry", OrderLinkRole.Entry);
            Link(scope.Db, planned, "exit", OrderLinkRole.Exit);
            Link(scope.Db, planned, "late", OrderLinkRole.Entry);
            Link(scope.Db, retrospective, "retro", OrderLinkRole.Entry);
            return true;
        }, default);
        var before = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Sequence();

        await scope.Work.ExecuteAsync(() =>
        {
            scope.Db.Fills.AddRange(
                Fill(owner, account.Id, "unlinked", "u1", now), Fill(owner, account.Id, "unlinked", "u2", now),
                Fill(owner, account.Id, "retro", "r1", now),
                Fill(owner, account.Id, "late", "p1", now.AddHours(-2)),
                Fill(owner, account.Id, "entry", "e1", now.AddMinutes(-2), quantity: 0.25m),
                Fill(owner, account.Id, "entry", "e0", now.AddMinutes(-3), quantity: 0.5m),
                Fill(owner, account.Id, "entry", "c1", now.AddMinutes(-1), side: "sell"),
                Fill(owner, account.Id, "entry", "e1", now, contract: "ETH"),
                Fill(owner, account.Id, "exit", "x1", now, side: "sell", effect: "close"));
            return Task.FromResult(true);
        }, default);

        var events = (await EventReads.ReadAsync(scope.Db, before, 200, default)).Events;
        var orders = await scope.Db.Orders.AsNoTracking().ToDictionaryAsync(o => o.ExternalOrderId, o => o.Id);
        Assert.Equal(["order:" + account.Id + ":" + orders["entry"] + ":filled:0.75", "order:" + account.Id + ":" + orders["exit"] + ":filled:0.5"],
            events.Select(e => e.DedupKey).ToArray());
        Assert.All(events, e => Assert.Equal("execution.filled", e.Type));
        // Fills keep the per-order (occurred, source fill id) order; the contradictory sell is claimed, not counted.
        Assert.Equal(["e0", "e1"], events[0].Source.FillIds!);
        Assert.Equal("0.75", events[0].Data.GetProperty("filledQuantity").GetString());
        Assert.Equal("100", events[0].Data.GetProperty("averagePrice").GetString());
        Assert.Equal(["x1"], events[1].Source.FillIds!);
        var claims = await ClaimsAsync(database, owner);
        Assert.Equal(["BTC/c1", "BTC/e0", "BTC/e1", "BTC/old", "BTC/p1", "BTC/r1", "BTC/x1"], claims);
    }

    [VesselEventPostgresFact]
    public async Task Repeated_refresh_and_relink_do_not_duplicate_events_and_later_fills_report_only_themselves()
    {
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        await using var scope = new Scope(database, owner);
        await scope.Work.ExecuteAsync(async () => { await scope.Store.EnsureMonitoringBaselineAsync(account.Id, default); return true; }, default);
        await scope.Work.ExecuteAsync(async () => { Link(scope.Db, await scope.Db.Plays.SingleAsync(p => p.Id == play.Id), "entry", OrderLinkRole.Entry); return true; }, default);
        await scope.Work.ExecuteAsync(() => { scope.Db.Fills.Add(Fill(owner, account.Id, "entry", "e1", now)); return Task.FromResult(true); }, default);
        // A refresh that changes nothing, then an unlink and relink of the same order.
        await scope.Work.ExecuteAsync(() => Task.FromResult(true), default);
        await scope.Work.ExecuteAsync(async () => { scope.Db.OrderLinks.Remove(await scope.Db.OrderLinks.SingleAsync()); return true; }, default);
        await scope.Work.ExecuteAsync(async () => { Link(scope.Db, await scope.Db.Plays.SingleAsync(p => p.Id == play.Id), "entry", OrderLinkRole.Entry); return true; }, default);
        Assert.Single((await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events, e => e.Type == "execution.filled");
        await scope.Work.ExecuteAsync(() => { scope.Db.Fills.Add(Fill(owner, account.Id, "entry", "e2", now, quantity: 0.25m)); return Task.FromResult(true); }, default);
        var filled = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Where(e => e.Type == "execution.filled").ToList();
        Assert.Equal(2, filled.Count);
        Assert.Equal(["e2"], filled[1].Source.FillIds!);
        Assert.Equal("0.25", filled[1].Data.GetProperty("filledQuantity").GetString());
        Assert.Equal("0.75", filled[1].Data.GetProperty("cumulativeQuantity").GetString());
    }

    [VesselEventPostgresFact]
    public async Task Rolled_back_capture_leaves_no_claims_and_a_retry_emits_the_fill()
    {
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        await using (var scope = new Scope(database, owner))
        {
            await scope.Work.ExecuteAsync(async () => { await scope.Store.EnsureMonitoringBaselineAsync(account.Id, default); return true; }, default);
            await scope.Work.ExecuteAsync(async () => { Link(scope.Db, await scope.Db.Plays.SingleAsync(p => p.Id == play.Id), "entry", OrderLinkRole.Entry); return true; }, default);
        }
        await using (var failing = new Scope(database, owner, new FailAfterCapture()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.Work.ExecuteAsync(() =>
            {
                failing.Db.Fills.Add(Fill(owner, account.Id, "entry", "e1", now));
                return Task.FromResult(true);
            }, default));
        Assert.Equal(["BTC/old"], await ClaimsAsync(database, owner));
        await using var retry = new Scope(database, owner);
        Assert.DoesNotContain((await EventReads.ReadAsync(retry.Db, 0, 200, default)).Events, e => e.Type == "execution.filled");
        await retry.Work.ExecuteAsync(() => { retry.Db.Fills.Add(Fill(owner, account.Id, "entry", "e1", now)); return Task.FromResult(true); }, default);
        var filled = Assert.Single((await EventReads.ReadAsync(retry.Db, 0, 200, default)).Events, e => e.Type == "execution.filled");
        Assert.Equal(["e1"], filled.Source.FillIds!);
        Assert.Equal(["BTC/e1", "BTC/old"], await ClaimsAsync(database, owner));
    }

    [VesselEventPostgresFact]
    public async Task One_source_fill_id_on_two_contracts_is_claimed_and_reported_per_contract()
    {
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        var eth = TestPlays.Create(account, new("hyperliquid", "ETH"));
        await using var scope = new Scope(database, owner);
        await scope.Work.ExecuteAsync(async () =>
        {
            scope.Db.Plays.Add(eth);
            var planned = eth.MarkPlanned(now.AddHours(-3));
            scope.Db.StatusChanges.Add(planned.Change); scope.Db.PlanRevisions.Add(planned.Revision);
            await scope.Store.EnsureMonitoringBaselineAsync(account.Id, default);
            return true;
        }, default);
        await scope.Work.ExecuteAsync(async () =>
        {
            Link(scope.Db, await scope.Db.Plays.SingleAsync(p => p.Id == play.Id), "btc-entry", OrderLinkRole.Entry);
            Link(scope.Db, await scope.Db.Plays.SingleAsync(p => p.Id == eth.Id), "eth-entry", OrderLinkRole.Entry);
            return true;
        }, default);
        var before = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Sequence();
        await scope.Work.ExecuteAsync(() =>
        {
            scope.Db.Fills.AddRange(Fill(owner, account.Id, "btc-entry", "same", now),
                Fill(owner, account.Id, "eth-entry", "same", now, contract: "ETH", quantity: 2));
            return Task.FromResult(true);
        }, default);
        var events = (await EventReads.ReadAsync(scope.Db, before, 200, default)).Events;
        Assert.Equal([("BTC", "0.5"), ("ETH", "2")], events.Select(e =>
            (e.Subject.ContractId!, e.Data.GetProperty("filledQuantity").GetString()!)).ToArray());
        Assert.All(events, e => Assert.Equal(["same"], e.Source.FillIds!));
        Assert.Equal(["BTC/old", "BTC/same", "ETH/same"], await ClaimsAsync(database, owner));
    }

    [VesselEventPostgresFact]
    public async Task One_trade_id_on_two_venue_markets_of_one_contract_is_claimed_and_reported_per_market()
    {
        // Issue #207: RISEx trade IDs are not unique across markets, and a retired and a live market can share a contract
        // name. Both trades are stored (FillSourceIdentity), so both are claimed and announced.
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        await using var scope = new Scope(database, owner);
        await scope.Work.ExecuteAsync(async () => { await scope.Store.EnsureMonitoringBaselineAsync(account.Id, default); return true; }, default);
        await scope.Work.ExecuteAsync(async () =>
        {
            var planned = await scope.Db.Plays.SingleAsync(p => p.Id == play.Id);
            Link(scope.Db, planned, "entry-13", OrderLinkRole.Entry);
            Link(scope.Db, planned, "entry-14", OrderLinkRole.Entry);
            return true;
        }, default);
        await scope.Work.ExecuteAsync(() => { scope.Db.Fills.Add(Fill(owner, account.Id, "entry-13", "7", now, venue: "13")); return Task.FromResult(true); }, default);
        await scope.Work.ExecuteAsync(() =>
        {
            scope.Db.Fills.Add(Fill(owner, account.Id, "entry-14", "7", now, venue: "14", quantity: 0.25m));
            return Task.FromResult(true);
        }, default);

        var filled = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Where(e => e.Type == "execution.filled").ToList();
        Assert.Equal([("entry-13", "0.5"), ("entry-14", "0.25")], filled.Select(e =>
            (e.Source.OrderIds!.Single(), e.Data.GetProperty("filledQuantity").GetString()!)).ToArray());
        Assert.All(filled, e => Assert.Equal(["7"], e.Source.FillIds!));
        Assert.Equal(["13/7", "14/7", "BTC/old"], await ClaimsAsync(database, owner));
    }

    [VesselEventPostgresFact]
    public async Task Upgrade_keeps_every_claimed_trade_claimed_under_its_venue_market_and_announces_nothing_again()
    {
        const string previous = "20261209230000_ActivityOperationResults";
        await using var database = await CoreDatabase.CreateAsync(previous);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        // Before the upgrade: claims named the contract. Trade 7 was claimed on market 13, which also covered its copy on
        // market 14 (the bug); trade 9 was stored on an unlinked order and never claimed. Two more copies of trade 7 sit in
        // orders the owner had not linked: market 16 in a suggestion, market 18 in an order without any link. One on market
        // 17 sits in an order whose link was dismissed, which may have been linked before.
        await using (var seed = database.Context(owner))
        {
            var planned = await seed.Plays.SingleAsync(p => p.Id == play.Id);
            Link(seed, planned, "entry", OrderLinkRole.Entry);
            Link(seed, planned, "dropped", OrderLinkRole.Entry);
            seed.OrderLinks.Local.Single(l => l.ImportedOrderId == seed.Orders.Local.Single(o => o.ExternalOrderId == "dropped").Id)
                .Dismiss(DateTimeOffset.UtcNow);
            var suggested = TestOrders.For(planned, "suggested", "buy", "open");
            seed.Orders.AddRange(suggested, TestOrders.For(planned, "unlinked", "buy", "open"));
            seed.OrderLinks.Add(new(planned, suggested, OrderLinkRole.Entry, "entry-1", null, OrderLinkState.Suggested,
                OrderLinkSource.Automatic, DateTimeOffset.UtcNow));
            seed.Fills.AddRange(Fill(owner, account.Id, "entry", "7", now, venue: "13"), Fill(owner, account.Id, "entry", "7", now, venue: "14"),
                Fill(owner, account.Id, "later", "9", now, venue: "13"), Fill(owner, account.Id, "suggested", "7", now, venue: "16"),
                Fill(owner, account.Id, "dropped", "7", now, venue: "17"), Fill(owner, account.Id, "unlinked", "7", now, venue: "18"));
            await seed.SaveChangesAsync();
        }
        await ExecuteAsync(database, """
            INSERT INTO event_baselines(owner_id, account_id, started_at) VALUES (@owner, @account, now());
            INSERT INTO event_fills(owner_id, account_id, contract_id, source_fill_id) VALUES (@owner, @account, 'BTC', 'old'), (@owner, @account, 'BTC', '7');
            """, owner, account.Id);

        await MigrateAsync(database, null);
        // Each copy of a claimed trade whose order is or may have been linked is claimed under its market; the contract-name
        // rows stay. Trade 9 and the copies in orders that were never linked stay open: the old key would have hidden them.
        Assert.Equal(["13/7", "14/7", "17/7", "BTC/7", "BTC/old"], await ClaimsAsync(database, owner));

        await using (var scope = new Scope(database, owner))
        {
            // Relinking the order re-reads its fills: no copy of trade 7 is announced again, nor the dismissed one. Linking
            // the other orders announces trade 9 and the never-linked copies of trade 7, like fresh fills.
            var entry = await scope.Db.Orders.SingleAsync(o => o.ExternalOrderId == "entry");
            await scope.Work.ExecuteAsync(async () =>
            {
                scope.Db.OrderLinks.Remove(await scope.Db.OrderLinks.SingleAsync(l => l.ImportedOrderId == entry.Id));
                return true;
            }, default);
            await scope.Work.ExecuteAsync(async () =>
            {
                var planned = await scope.Db.Plays.SingleAsync(p => p.Id == play.Id);
                Link(scope.Db, planned, "entry", OrderLinkRole.Entry);
                Link(scope.Db, planned, "later", OrderLinkRole.Entry);
                Link(scope.Db, planned, "unlinked", OrderLinkRole.Entry);
                foreach (var waiting in await scope.Db.OrderLinks.Where(l => l.State != OrderLinkState.Linked).ToListAsync())
                    waiting.Confirm(DateTimeOffset.UtcNow);
                return true;
            }, default);
            var filled = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Where(e => e.Type == "execution.filled").ToList();
            Assert.Equal([("later", "9"), ("suggested", "7"), ("unlinked", "7")], filled.Select(e =>
                (string.Join(",", e.Source.OrderIds!), string.Join(",", e.Source.FillIds!))).ToArray());
            // The same trade ID on a further market is a new trade, claimed and announced once.
            await scope.Work.ExecuteAsync(() => { scope.Db.Fills.Add(Fill(owner, account.Id, "entry", "7", now, venue: "15")); return Task.FromResult(true); }, default);
            var later = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Where(e => e.Type == "execution.filled").ToList();
            Assert.Equal(4, later.Count);
            Assert.Equal(("entry", "7"), (string.Join(",", later[3].Source.OrderIds!), string.Join(",", later[3].Source.FillIds!)));
        }
        string[] claims = ["13/7", "13/9", "14/7", "15/7", "16/7", "17/7", "18/7", "BTC/7", "BTC/old"];
        Assert.Equal(claims, await ClaimsAsync(database, owner));

        // Rollback names every claimed fill by its contract again, so the earlier key still covers trade 9; then it reapplies.
        await MigrateAsync(database, previous);
        string[] rolledBack = ["13/7", "13/9", "14/7", "15/7", "16/7", "17/7", "18/7", "BTC/7", "BTC/9", "BTC/old"];
        Assert.Equal(rolledBack, await ClaimsAsync(database, owner, "contract_id"));
        await MigrateAsync(database, null);
        Assert.Equal(rolledBack, await ClaimsAsync(database, owner));
    }

    [VesselEventPostgresFact]
    public async Task One_saves_link_changes_come_in_last_update_then_link_id_order_whatever_order_they_were_tracked()
    {
        // Issue #208: two links added in one save, the later and higher-ID one first, and a removal tracked last whose last
        // update is the earliest. Events follow the links' last update time, then link ID, never the change tracker.
        await using var database = await CoreDatabase.CreateAsync(Migration);
        var owner = Guid.NewGuid();
        var now = Fresh();
        var (account, play, _) = await SeedAsync(database, owner, now);
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await using var scope = new Scope(database, owner);
        var removed = Guid.Empty;
        await scope.Work.ExecuteAsync(async () =>
        {
            var planned = await scope.Db.Plays.SingleAsync(p => p.Id == play.Id);
            var order = TestOrders.For(planned, "removed", "buy", "open");
            scope.Db.Orders.Add(order);
            var link = new PlayOrderLink(planned, order, OrderLinkRole.Entry, "entry-1", null, OrderLinkState.Linked, OrderLinkSource.Owner, start);
            scope.Db.OrderLinks.Add(link);
            removed = link.Id;
            return true;
        }, default);
        var before = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Count;

        var tied = new List<Guid>();
        await scope.Work.ExecuteAsync(async () =>
        {
            var planned = await scope.Db.Plays.SingleAsync(p => p.Id == play.Id);
            PlayOrderLink New(string external, DateTimeOffset at)
            {
                var order = TestOrders.For(planned, external, "buy", "open");
                scope.Db.Orders.Add(order);
                return new(planned, order, OrderLinkRole.Entry, "entry-1", null, OrderLinkState.Linked, OrderLinkSource.Owner, at);
            }
            // Two links at one time, tracked in descending ID order, and a later link tracked before both.
            var pair = new[] { New("tied-a", start.AddMinutes(1)), New("tied-b", start.AddMinutes(1)) }.OrderByDescending(l => l.Id).ToArray();
            var latest = New("latest", start.AddMinutes(2));
            scope.Db.OrderLinks.Add(latest);
            scope.Db.OrderLinks.AddRange(pair);
            scope.Db.OrderLinks.Remove(await scope.Db.OrderLinks.SingleAsync(l => l.Id == removed));
            tied.AddRange(pair.Select(l => l.Id).Order());
            tied.Add(latest.Id);
            return true;
        }, default);

        var changes = (await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events.Skip(before)
            .Where(e => e.Type == "execution.link-changed").ToList();
        Assert.Equal([removed, .. tied], changes.Select(e => e.Data.GetProperty("linkId").GetGuid()).ToArray());
        Assert.Equal(["unlinked", "linked", "linked", "linked"], changes.Select(e => e.Data.GetProperty("current").GetString()!).ToArray());
    }

    [VesselEventPostgresFact]
    public async Task Capture_for_many_unlinked_orders_uses_a_constant_number_of_commands()
    {
        var counts = new List<int>();
        foreach (var orders in new[] { 3, 60 })
        {
            await using var database = await CoreDatabase.CreateAsync(Migration);
            var owner = Guid.NewGuid();
            var now = Fresh();
            var (account, play, _) = await SeedAsync(database, owner, now);
            await using (var setup = new Scope(database, owner))
            {
                await setup.Work.ExecuteAsync(async () => { await setup.Store.EnsureMonitoringBaselineAsync(account.Id, default); return true; }, default);
                await setup.Work.ExecuteAsync(async () => { Link(setup.Db, await setup.Db.Plays.SingleAsync(p => p.Id == play.Id), "linked", OrderLinkRole.Entry); return true; }, default);
            }
            var counter = new CommandCounter();
            await using var scope = new Scope(database, owner, counter.Stop, counter.Start);
            using var listener = counter.Listen();
            await scope.Work.ExecuteAsync(() =>
            {
                for (var i = 0; i < orders; i++)
                    scope.Db.Fills.Add(Fill(owner, account.Id, $"unlinked-{i:D3}", $"u{i}", now));
                return Task.FromResult(true);
            }, default, counter);
            counts.Add(counter.Count);
            Assert.DoesNotContain((await EventReads.ReadAsync(scope.Db, 0, 200, default)).Events, e => e.Type == "execution.filled");
            Assert.Equal(["BTC/old"], await ClaimsAsync(database, owner));
        }
        // The baseline read and the order read (no retained order, so no link read); per-order capture issued two commands per order.
        Assert.Equal([2, 2], counts);
    }

    // Watched fills land after the baseline (set at commit time); seeded history lies hours before it.
    private static DateTimeOffset Fresh() =>
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddMinutes(10);

    private static async Task<(Account Account, Play Play, Play Retro)> SeedAsync(CoreDatabase database, Guid owner, DateTimeOffset now)
    {
        var account = new Account(Guid.NewGuid(), owner, "hyperliquid", "Synthetic", TradingMode.Real);
        var play = TestPlays.Create(account, new("hyperliquid", "BTC"));
        var retro = Play.Retrospective(Guid.NewGuid(), account, new("hyperliquid", "BTC"),
            PlayDocuments.Serialize(TestPlays.Plan()), now.AddHours(-1), now, "Retrospective");
        await using var seed = database.Context(owner);
        seed.Accounts.Add(account); seed.Plays.AddRange(play, retro);
        var planned = play.MarkPlanned(now.AddHours(-3));
        seed.StatusChanges.Add(planned.Change); seed.PlanRevisions.Add(planned.Revision);
        seed.Fills.Add(Fill(owner, account.Id, "old-order", "old", now.AddHours(-3)));
        await seed.SaveChangesAsync();
        return (account, play, retro);
    }

    /// <summary>Links the retained order with this venue ID on the Play's contract, retaining a minimal one first if needed.</summary>
    private static void Link(VesselDbContext db, Play play, string order, OrderLinkRole role)
    {
        var retained = db.Orders.Local.FirstOrDefault(o => o.AccountId == play.AccountId && o.ContractId == play.ContractId && o.ExternalOrderId == order)
            ?? db.Orders.FirstOrDefault(o => o.AccountId == play.AccountId && o.ContractId == play.ContractId && o.ExternalOrderId == order);
        if (retained is null)
        {
            retained = TestOrders.For(play, order, role == OrderLinkRole.Entry ? "buy" : "sell", "open");
            db.Orders.Add(retained);
        }
        LinkOrder(db, play, retained, role);
    }

    private static void LinkOrder(VesselDbContext db, Play play, ImportedOrder order, OrderLinkRole role) =>
        db.OrderLinks.Add(new(play, order, role, role == OrderLinkRole.Entry ? "entry-1" : null, null,
            OrderLinkState.Linked, OrderLinkSource.Owner, DateTimeOffset.UtcNow));

    private static ImportedFill Fill(Guid owner, Guid account, string order, string id, DateTimeOffset occurred,
        string contract = "BTC", decimal quantity = 0.5m, string side = "buy", string effect = "open", string? venue = null) => new()
    {
        Id = Guid.NewGuid(), OwnerId = owner, AccountId = account, ContractId = contract, VenueContractId = venue, SourceFillId = id,
        Side = side, Direction = effect == "close" ? "Close Long" : "Open Long", PositionEffect = effect, Price = 100,
        Quantity = quantity, Fee = 0, FeeToken = "USDC", ClosedPnlUsd = 0, OccurredAtUtc = occurred, ExternalOrderId = order,
        TransactionHash = "synthetic"
    };

    /// <summary>The owner's claims as <c>market/fill</c>; <paramref name="column"/> is the market column of the schema.</summary>
    private static async Task<string[]> ClaimsAsync(CoreDatabase database, Guid owner, string column = "native_contract_id")
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT {column} || '/' || source_fill_id FROM event_fills WHERE owner_id=@owner ORDER BY ({column} || '/' || source_fill_id) COLLATE \"C\"", connection);
        command.Parameters.AddWithValue("owner", owner);
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private static async Task ExecuteAsync(CoreDatabase database, string sql, Guid owner, Guid account)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", account);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task MigrateAsync(CoreDatabase database, string? target)
    {
        await using var db = database.Context(Guid.NewGuid());
        await db.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>().MigrateAsync(target);
    }

    private sealed class Scope : IAsyncDisposable
    {
        public VesselDbContext Db { get; }
        public VesselEventStore Store { get; }
        public ScopeWork Work { get; }
        public Scope(CoreDatabase database, Guid owner, IUnitOfWorkParticipant? after = null, IUnitOfWorkParticipant? before = null)
        {
            var capture = new VesselEventMutationCapture();
            Db = new(new DbContextOptionsBuilder<VesselDbContext>().UseNpgsql(database.ConnectionString)
                .AddInterceptors(capture).Options, new CoreOwner(owner));
            Store = new(Db, capture, new NullOutbox(), Options.Create(new VesselEventSettings()));
            var participants = new List<IUnitOfWorkParticipant>();
            if (before is not null) participants.Add(before);
            participants.Add(Store);
            if (after is not null) participants.Add(after);
            Work = new(new UnitOfWork(Db, participants, Microsoft.Extensions.Logging.Abstractions.NullLogger<Vessel.Persistence.UnitOfWork>.Instance));
        }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class ScopeWork(UnitOfWork work)
    {
        public Task<T> ExecuteAsync<T>(Func<Task<T>> operation, CancellationToken ct, CommandCounter? counter = null)
        {
            CommandCounter.Current.Value = counter;
            return work.ExecuteAsync(operation, ct);
        }
    }

    private sealed class NullOutbox : IVesselEventOutbox
    {
        public Task StageAsync(VesselEvent message, CancellationToken ct) => Task.CompletedTask;
        public Task StageMonitorWakeAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FailAfterCapture : IUnitOfWorkParticipant
    {
        public Task BeforeCommitAsync(CancellationToken ct) => throw new InvalidOperationException("Deliberate rollback after capture.");
        public Task AfterCommitAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>Counts Npgsql commands of this async flow only while the event store's commit hook runs.</summary>
    private sealed class CommandCounter
    {
        public static readonly AsyncLocal<CommandCounter?> Current = new();
        private int count;
        private volatile bool counting;
        public int Count => count;
        public IUnitOfWorkParticipant Start => new Toggle(() => counting = true);
        public IUnitOfWorkParticipant Stop => new Toggle(() => counting = false);

        public ActivityListener Listen()
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStarted = _ =>
                {
                    if (Current.Value is { counting: true } counter) Interlocked.Increment(ref counter.count);
                }
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }

        private sealed class Toggle(Action action) : IUnitOfWorkParticipant
        {
            public Task BeforeCommitAsync(CancellationToken ct) { action(); return Task.CompletedTask; }
            public Task AfterCommitAsync(CancellationToken ct) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
        }
    }
}
