using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Workspace;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// Issue #186: an imported fill is identified by its venue trade ID on the venue-native market within the account, never
/// by the derived canonical contract. A trade reported again under another canonical contract (a changed
/// native-to-canonical mapping) keeps its first copy and is recorded as a conflict; it is never a second fill and never
/// rewritten. The same trade ID on another native market is another fill.
/// </summary>
public sealed class FillSourceIdentityPostgresTests
{
    private const string Previous = "20261209114557_EventRunId";
    private const string NewIndex = "IX_imported_fills_OwnerId_AccountId_Native_SourceFillId";
    private const string OldIndex = "IX_imported_fills_OwnerId_AccountId_ContractId_SourceFillId";
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    private static VenueFill Fill(string id, string contract, string? venueContract = null, int minute = 1) =>
        new(id, contract, "buy", "Open Long", 100, 1, 0.05m, "USDC", 0, Start.AddMinutes(minute), "order-" + id, "0xhash" + id, "",
            "open", VenueContractId: venueContract);

    private static PerpetualVenueReadResult Read(int minute, params VenueFill[] fills) =>
        new(new(Start.AddMinutes(minute), "primary-perpetual-dex", 100, 100, 1, []), [], fills, "Bounded history.");

    private static async Task<Account> AccountAsync(VesselDbContext db, Guid owner, string venue = "hyperliquid")
    {
        var account = new Account(Guid.NewGuid(), owner, venue, "Account", TradingMode.Real);
        account.Configure(null, "0x" + Guid.NewGuid().ToString("N")[..8] + new string('a', 32), null);
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private static async Task RefreshAsync(VesselDbContext db, Guid accountId, PerpetualVenueReadResult read)
    {
        var work = TestUnitOfWork.For(db);
        var store = new WorkspaceStore(db, work, TimeProvider.System);
        await work.ExecuteAsync(() => store.WithAccountLockAsync(accountId, async locked =>
        {
            await store.SaveRefreshAsync(locked, read, default);
            return true;
        }, default), default);
    }

    private static async Task<IReadOnlyList<ImportedFill>> BackfillAsync(VesselDbContext db, Guid accountId, int minute, params VenueFill[] fills)
    {
        var work = TestUnitOfWork.For(db);
        var store = new WorkspaceStore(db, work, TimeProvider.System);
        return await work.ExecuteAsync(() => store.WithAccountLockAsync(accountId,
            locked => store.SaveHistoricalFillsAsync(locked, fills, Start.AddMinutes(minute), default), default), default);
    }

    [PostgresFact]
    public async Task A_renamed_contract_on_refresh_and_backfill_keeps_one_fill_and_records_one_conflict_each()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using var db = database.Context(owner);
        var account = await AccountAsync(db, owner);

        // Stored before a mapping change: the native coin was its own key.
        await RefreshAsync(db, account.Id, Read(2, Fill("t1", "kFOO"), Fill("t2", "kFOO", minute: 2)));
        // After it: the same trades arrive under the new canonical key with the native coin beside it.
        await RefreshAsync(db, account.Id, Read(3, Fill("t1", "1000FOO", "kFOO")));
        var added = await BackfillAsync(db, account.Id, 4, Fill("t2", "1000FOO", "kFOO", minute: 2));
        Assert.Empty(added);
        // Repeated reports widen nothing and only count.
        await RefreshAsync(db, account.Id, Read(5, Fill("t1", "1000FOO", "kFOO")));

        var fills = await db.Fills.AsNoTracking().OrderBy(f => f.SourceFillId).ToListAsync();
        // One row per trade, and the stored fact is never rewritten.
        Assert.Equal([("t1", "kFOO", (string?)null), ("t2", "kFOO", null)],
            fills.Select(f => (f.SourceFillId, f.ContractId, f.VenueContractId)).ToArray());
        var conflicts = await db.FillImportConflicts.AsNoTracking().OrderBy(c => c.SourceFillId).ToListAsync();
        Assert.Equal([("t1", "kFOO", "contract", 2), ("t2", "kFOO", "contract", 1)],
            conflicts.Select(c => (c.SourceFillId, c.ContractId, c.Fields, c.Reports)).ToArray());
        Assert.Equal(fills.Select(f => f.Id), conflicts.Select(c => c.FillId));
    }

    [PostgresFact]
    public async Task A_new_trade_under_the_new_contract_is_still_imported_and_a_changed_copy_in_one_batch_is_a_conflict()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using var db = database.Context(owner);
        var account = await AccountAsync(db, owner);

        // The backfill path: one page holds a trade twice under two contracts; the first copy is stored.
        var added = await BackfillAsync(db, account.Id, 2, Fill("t1", "kFOO"), Fill("t1", "1000FOO", "kFOO"), Fill("t3", "1000FOO", "kFOO"));
        Assert.Equal(["t1", "t3"], added.Select(f => f.SourceFillId).Order().ToArray());
        await RefreshAsync(db, account.Id, Read(3, Fill("t4", "1000FOO", "kFOO", minute: 3)));
        Assert.Equal([("t1", "kFOO"), ("t3", "1000FOO"), ("t4", "1000FOO")],
            (await db.Fills.AsNoTracking().OrderBy(f => f.SourceFillId).ToListAsync()).Select(f => (f.SourceFillId, f.ContractId)).ToArray());
        var conflict = await db.FillImportConflicts.AsNoTracking().SingleAsync();
        Assert.Equal(("t1", "contract"), (conflict.SourceFillId, conflict.Fields));
    }

    [PostgresFact]
    public async Task One_trade_id_on_two_native_markets_is_two_fills_on_refresh_and_backfill()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using var db = database.Context(owner);
        // RISEx: a retired and a live market reduce to the same canonical key, and the trade ID is not documented as unique
        // across markets, so the same ID on another native market is another trade.
        var risex = await AccountAsync(db, owner, "risex");
        await RefreshAsync(db, risex.Id, Read(2, Fill("7", "DOGE", "13"), Fill("8", "DOGE", "13", minute: 2)));
        await RefreshAsync(db, risex.Id, Read(3, Fill("7", "DOGE", "14")));
        Assert.Equal(["8"], (await BackfillAsync(db, risex.Id, 4, Fill("8", "DOGE", "14", minute: 2))).Select(f => f.SourceFillId).ToArray());
        // One read holding both, as RisexReader passes them on.
        await RefreshAsync(db, risex.Id, Read(5, Fill("9", "BTC", "1", minute: 3), Fill("9", "BTC", "2", minute: 3)));
        // A changed copy on the same native market is still one fill and a conflict.
        await RefreshAsync(db, risex.Id, Read(6, Fill("7", "DOGE", "14") with { Price = 101 }));
        // The same trade ID in another account (the counterparty, or another venue) is that account's own fill.
        var other = await AccountAsync(db, owner);
        await RefreshAsync(db, other.Id, Read(2, Fill("7", "DOGE")));

        var rows = await db.Fills.AsNoTracking().Where(f => f.AccountId == risex.Id).OrderBy(f => f.SourceFillId).ThenBy(f => f.VenueContractId).ToListAsync();
        Assert.Equal([("7", "13"), ("7", "14"), ("8", "13"), ("8", "14"), ("9", "1"), ("9", "2")],
            rows.Select(f => (f.SourceFillId, f.VenueContractId!)).ToArray());
        var conflict = await db.FillImportConflicts.AsNoTracking().SingleAsync();
        Assert.Equal((risex.Id, "7", "price"), (conflict.AccountId, conflict.SourceFillId, conflict.Fields));
        Assert.Equal(rows.Single(f => f is { SourceFillId: "7", VenueContractId: "14" }).Id, conflict.FillId);
        Assert.Equal(1, await db.Fills.CountAsync(f => f.AccountId == other.Id));
    }

    [PostgresFact]
    public async Task The_database_refuses_a_second_row_for_a_trade_on_its_native_market()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using var db = database.Context(owner);
        var account = await AccountAsync(db, owner);
        await RefreshAsync(db, account.Id, Read(2, Fill("t1", "kFOO"), Fill("t2", "1000BAR", "kBAR")));
        db.ChangeTracker.Clear();

        // A stored copy without a venue contract and one naming it as the native market are the same identity, either way round.
        foreach (var (id, contract, native) in new[] { ("t1", "1000FOO", "kFOO"), ("t2", "kBAR", (string?)null) })
        {
            db.Fills.Add(Row(owner, account.Id, id, contract, native));
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(NewIndex, Assert.IsType<PostgresException>(refused.InnerException).ConstraintName);
            db.ChangeTracker.Clear();
        }
        Assert.Equal(["kBAR", "kFOO"], (await db.Fills.AsNoTracking().Select(f => EF.Property<string>(f, "NativeContractId")).ToListAsync()).Order().ToArray());
    }

    [PostgresFact]
    public async Task Migration_without_duplicates_replaces_the_index_keeps_every_fill_and_reverses()
    {
        await using var database = await CoreDatabase.CreateAsync(Previous);
        var owner = Guid.NewGuid();
        // A trade ID on two canonical contracts with no venue contract is on two native markets, as before.
        var account = await SeedAsync(database, owner, ("t1", "BTC", null), ("t2", "BTC", null), ("t3", "ETH", null), ("t1", "ETH", null),
            ("t4", "1000PEPE", "kPEPE"));
        Assert.Equal([OldIndex], await IdentityIndexesAsync(database.ConnectionString));

        // As an upgrade runs it.
        await MigrateAsync(database, null);
        Assert.Equal([NewIndex], await IdentityIndexesAsync(database.ConnectionString));
        Assert.Equal(5L, await ScalarAsync(database.ConnectionString, $"SELECT count(*) FROM imported_fills WHERE \"AccountId\"='{account}'"));
        Assert.Equal("BTC,BTC,ETH,ETH,kPEPE", await TextAsync(database.ConnectionString,
            "SELECT string_agg(\"NativeContractId\", ',' ORDER BY \"NativeContractId\") FROM imported_fills"));

        await MigrateAsync(database, Previous);
        Assert.Equal([OldIndex], await IdentityIndexesAsync(database.ConnectionString));
        await MigrateAsync(database, null);
        Assert.Equal([NewIndex], await IdentityIndexesAsync(database.ConnectionString));
    }

    [PostgresFact]
    public async Task Migration_with_a_trade_stored_under_two_contracts_stops_with_the_count_and_changes_nothing()
    {
        await using var database = await CoreDatabase.CreateAsync(Previous);
        var owner = Guid.NewGuid();
        // Two trades stored twice by past mapping changes (one copy without a venue contract, one naming it), a trade ID on
        // two native markets, and one trade ID shared with another account: only the first two are duplicates.
        var account = await SeedAsync(database, owner, ("t1", "kFOO", null), ("t1", "1000FOO", "kFOO"), ("t2", "1000BAR", "kBAR"),
            ("t2", "kBAR", null), ("t3", "BTC", null), ("t3", "ETH", null));
        await SeedAsync(database, owner, ("t3", "BTC", null));
        var before = await FactsAsync(database.ConnectionString);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(database, null));
        Assert.Equal(
            "Fill identity upgrade stopped: 2 imported trade IDs are stored more than once on the same venue market of an account " +
            "under different contracts. Nothing was changed. See deploy/README.md, \"Duplicate imported fills\".", refused.MessageText);
        // Nothing was deleted, merged or rewritten, the old index is in place and the migration is not recorded.
        Assert.Equal(before, await FactsAsync(database.ConnectionString));
        Assert.Equal(6L, await ScalarAsync(database.ConnectionString, $"SELECT count(*) FROM imported_fills WHERE \"AccountId\"='{account}'"));
        Assert.Equal([OldIndex], await IdentityIndexesAsync(database.ConnectionString));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString,
            "SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%_FillSourceIdentity'"));
    }

    [PostgresFact]
    public async Task Rollback_with_a_trade_id_on_two_native_markets_of_one_contract_stops_and_changes_nothing()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using (var db = database.Context(owner))
        {
            var risex = await AccountAsync(db, owner, "risex");
            await RefreshAsync(db, risex.Id, Read(2, Fill("7", "DOGE", "13"), Fill("7", "DOGE", "14")));
        }
        var before = await FactsAsync(database.ConnectionString);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(database, Previous));
        Assert.Equal("Fill identity rollback stopped: 1 imported trade IDs are stored on more than one venue market of the same " +
            "contract in an account, which the earlier index cannot hold. Nothing was changed.", refused.MessageText);
        Assert.Equal(before, await FactsAsync(database.ConnectionString));
        Assert.Equal([NewIndex], await IdentityIndexesAsync(database.ConnectionString));
    }

    private static ImportedFill Row(Guid owner, Guid account, string id, string contract, string? native) => new()
    {
        Id = Guid.NewGuid(), OwnerId = owner, AccountId = account, ContractId = contract, VenueContractId = native, SourceFillId = id,
        Side = "buy", Direction = "Open Long", PositionEffect = "open", Price = 1, Quantity = 1, FeeToken = "USDC", FeeBasis = "reported",
        PnlBasis = "gross", OccurredAtUtc = Start, ExternalOrderId = "o-" + id, TransactionHash = "",
    };

    private static async Task<Guid> SeedAsync(CoreDatabase database, Guid owner, params (string Id, string Contract, string? Native)[] fills)
    {
        // At the earlier migration the generated column does not exist yet, so the rows are written in SQL.
        Guid accountId;
        await using (var db = database.Context(owner)) accountId = (await AccountAsync(db, owner)).Id;
        await using var open = new NpgsqlConnection(database.ConnectionString);
        await open.OpenAsync();
        foreach (var (id, contract, native) in fills)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO imported_fills ("Id","OwnerId","AccountId","ContractId","VenueContractId","SourceFillId","Side","Direction",
                  "PositionEffect","Price","Quantity","Fee","FeeToken","FeeBasis","ClosedPnlUsd","PnlBasis","OccurredAtUtc","ExternalOrderId",
                  "TransactionHash","Backfilled")
                VALUES (@id,@owner,@account,@contract,@native,@source,'buy','Open Long','open',1,1,0,'USDC','reported',0,'gross',@at,@order,'',false)
                """, open);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("account", accountId);
            command.Parameters.AddWithValue("contract", contract);
            command.Parameters.AddWithValue("native", (object?)native ?? DBNull.Value);
            command.Parameters.AddWithValue("source", id);
            command.Parameters.AddWithValue("at", Start);
            command.Parameters.AddWithValue("order", "o-" + id);
            await command.ExecuteNonQueryAsync();
        }
        return accountId;
    }

    private static async Task MigrateAsync(CoreDatabase database, string? target)
    {
        await using var db = database.Context(Guid.NewGuid());
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task<string[]> IdentityIndexesAsync(string connection)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT indexname FROM pg_indexes WHERE schemaname=current_schema() AND tablename='imported_fills'
              AND indexname LIKE '%SourceFillId' ORDER BY indexname
            """, open);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        return names.ToArray();
    }

    private static async Task<string[]> FactsAsync(string connection)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT "Id"::text || '|' || "AccountId" || '|' || "ContractId" || '|' || coalesce("VenueContractId", '-') || '|' || "SourceFillId"
              FROM imported_fills ORDER BY "Id"
            """, open);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private static async Task<string> TextAsync(string connection, string sql)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand(sql, open);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> ScalarAsync(string connection, string sql)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand(sql, open);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
