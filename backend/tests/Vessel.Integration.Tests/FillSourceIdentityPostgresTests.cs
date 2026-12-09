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
/// Issue #186: an imported fill is identified by its venue trade ID within the account, never by the derived canonical
/// contract. A trade reported again under another contract (a renamed market or a changed native-to-canonical mapping)
/// keeps its first copy and is recorded as a conflict; it is never a second fill and never rewritten.
/// </summary>
public sealed class FillSourceIdentityPostgresTests
{
    private const string Previous = "20261209114557_EventRunId";
    private const string NewIndex = "IX_imported_fills_OwnerId_AccountId_SourceFillId";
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
    public async Task The_identity_is_the_trade_id_within_one_account_across_its_markets()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        await using var db = database.Context(owner);
        // RISEx: a retired and a live market reduce to the same canonical key. Its trade ID is unique (derived from the
        // maker and taker order IDs), so the same ID on another native market is a conflict on the venue market.
        var risex = await AccountAsync(db, owner, "risex");
        await RefreshAsync(db, risex.Id, Read(2, Fill("0xtrade", "DOGE", "13")));
        await RefreshAsync(db, risex.Id, Read(3, Fill("0xtrade", "DOGE", "14")));
        // Lighter: one account index sees an exchange-wide trade ID once; another canonical key is a conflict.
        var lighter = await AccountAsync(db, owner, "lighter");
        await RefreshAsync(db, lighter.Id, Read(2, Fill("42", "BTC", "1")));
        await RefreshAsync(db, lighter.Id, Read(3, Fill("42", "ETH", "0")));
        // The same trade ID in another account (the counterparty, or another venue) is that account's own fill.
        var other = await AccountAsync(db, owner);
        await RefreshAsync(db, other.Id, Read(2, Fill("0xtrade", "DOGE"), Fill("42", "BTC")));

        var rows = await db.Fills.AsNoTracking().ToListAsync();
        Assert.Equal(1, rows.Count(f => f.AccountId == risex.Id));
        Assert.Equal(1, rows.Count(f => f.AccountId == lighter.Id));
        Assert.Equal(2, rows.Count(f => f.AccountId == other.Id));
        var conflicts = await db.FillImportConflicts.AsNoTracking().ToDictionaryAsync(c => c.AccountId, c => c.Fields);
        Assert.Equal("venueContract", conflicts[risex.Id]);
        Assert.Equal("contract,venueContract", conflicts[lighter.Id]);
        Assert.False(conflicts.ContainsKey(other.Id));

        // The database holds the same identity: a second row for a trade ID in one account is refused.
        db.Fills.Add(new ImportedFill
        {
            Id = Guid.NewGuid(), OwnerId = owner, AccountId = risex.Id, ContractId = "OTHER", SourceFillId = "0xtrade", Side = "buy",
            Direction = "Open Long", PositionEffect = "open", Price = 1, Quantity = 1, FeeToken = "USDC", FeeBasis = "reported",
            PnlBasis = "gross", OccurredAtUtc = Start, ExternalOrderId = "o", TransactionHash = "",
        });
        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(NewIndex, Assert.IsType<PostgresException>(refused.InnerException).ConstraintName);
    }

    [PostgresFact]
    public async Task Migration_without_duplicates_replaces_the_index_keeps_every_fill_and_reverses()
    {
        await using var database = await CoreDatabase.CreateAsync(Previous);
        var owner = Guid.NewGuid();
        var account = await SeedAsync(database, owner, ("t1", "BTC"), ("t2", "BTC"), ("t3", "ETH"));
        Assert.Equal([OldIndex], await IdentityIndexesAsync(database.ConnectionString));

        // As an upgrade runs it.
        await MigrateAsync(database, null);
        Assert.Equal([NewIndex], await IdentityIndexesAsync(database.ConnectionString));
        Assert.Equal(3L, await ScalarAsync(database.ConnectionString, $"SELECT count(*) FROM imported_fills WHERE \"AccountId\"='{account}'"));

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
        // Two trades stored twice by past renames, and one trade ID shared with another account, which is not a duplicate.
        var account = await SeedAsync(database, owner, ("t1", "kFOO"), ("t1", "1000FOO"), ("t2", "kBAR"), ("t2", "1000BAR"), ("t3", "BTC"));
        await SeedAsync(database, owner, ("t3", "BTC"));
        var before = await FactsAsync(database.ConnectionString);

        var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(database, null));
        Assert.Equal(
            "Fill identity upgrade stopped: 2 imported trade IDs are stored more than once in the same account under different " +
            "contracts. Nothing was changed. See deploy/README.md, \"Duplicate imported fills\".", refused.MessageText);
        // Nothing was deleted, merged or rewritten, the old index is in place and the migration is not recorded.
        Assert.Equal(before, await FactsAsync(database.ConnectionString));
        Assert.Equal(5L, await ScalarAsync(database.ConnectionString, $"SELECT count(*) FROM imported_fills WHERE \"AccountId\"='{account}'"));
        Assert.Equal([OldIndex], await IdentityIndexesAsync(database.ConnectionString));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString,
            "SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%_FillSourceIdentity'"));
    }

    private static async Task<Guid> SeedAsync(CoreDatabase database, Guid owner, params (string Id, string Contract)[] fills)
    {
        // The model is the current one; at the earlier migration only the unique index differs, so EF can still write rows.
        await using var db = database.Context(owner);
        var account = await AccountAsync(db, owner);
        foreach (var (id, contract) in fills)
            db.Fills.Add(new ImportedFill
            {
                Id = Guid.NewGuid(), OwnerId = owner, AccountId = account.Id, ContractId = contract, SourceFillId = id, Side = "buy",
                Direction = "Open Long", PositionEffect = "open", Price = 1, Quantity = 1, FeeToken = "USDC", FeeBasis = "reported",
                PnlBasis = "gross", OccurredAtUtc = Start, ExternalOrderId = "o-" + id, TransactionHash = "",
            });
        await db.SaveChangesAsync();
        return account.Id;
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
            SELECT "Id"::text || '|' || "AccountId" || '|' || "ContractId" || '|' || "SourceFillId" FROM imported_fills ORDER BY "Id"
            """, open);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
        return rows.ToArray();
    }

    private static async Task<long> ScalarAsync(string connection, string sql)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand(sql, open);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
