using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Vessel.Application.Activity;
using Vessel.Application.Common;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Numerics;
using Vessel.Domain.Workspace;
using Vessel.Persistence.Events;

namespace Vessel.Persistence;

/// <summary>
/// Issue #108: process-wide state of the Activity read model: one refresh at a time per account in this process (the database
/// claim covers other processes and replicas), and versions already hashed for a scope's exact set of account builds.
/// </summary>
public sealed class ActivityReadModelState
{
    private const int VersionLimit = 4096;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> refreshes = new();
    private readonly ConcurrentDictionary<string, string> versions = new(StringComparer.Ordinal);

    internal SemaphoreSlim Refresh(Guid accountId) => refreshes.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));

    internal bool TryVersion(string key, out string version) => versions.TryGetValue(key, out version!);

    internal void Remember(string key, string version)
    {
        // A version is a few bytes; a full table is simply started again.
        if (versions.Count >= VersionLimit) versions.Clear();
        versions[key] = version;
    }
}

/// <summary>Issue #108: what <c>activity-verify</c> found for one owner.</summary>
public sealed record ActivityVerifyResult(int Accounts, int Operations, int StaleAccounts, IReadOnlyList<string> Differences);

/// <summary>Issue #182: what one refresh attempt of an account did.</summary>
public enum ActivityRefreshOutcome
{
    /// <summary>The part was current (or the account is not an enabled real account of this owner): nothing written.</summary>
    Current,
    /// <summary>The part was built and written.</summary>
    Rebuilt,
    /// <summary>Another refresh holds the account (this process or another replica), or a concurrent write won; try later.</summary>
    Busy
}

/// <summary>
/// Issue #108: the Activity read model. Each enabled real account has one stored part (<c>activity_projection_accounts</c>)
/// and its operations (<c>activity_operations</c>), built by <see cref="ActivityService.Aggregate"/> over that account's facts.
/// A part is current while the account's history revision (moved by commit triggers on the same facts as the execution
/// revision) and its observation key are unchanged and its snapshot time stays inside the window it was built in. Issue #182:
/// the worker rebuilds parts that are not current ahead of reads (<see cref="TryRefreshAsync"/>). A read builds an account
/// that has never been built (waiting for another builder), and tries once, without waiting, to rebuild an out-of-date part;
/// only when another builder holds that account or the rebuild fails does it serve the last build with a notice. Pages,
/// filters and counts run in SQL; a monitor check that only moves an observation time rewrites nothing.
/// </summary>
public sealed class ActivityReadModel(VesselDbContext db, IActivityStore store, ActivityReadModelState state, IVenueRegistry venues,
    ILogger<ActivityReadModel> logger) : IActivityPageReader
{
    // A read that keeps finding history changed under it falls back to the in-memory aggregate rather than wait.
    private const int Attempts = 3;
    // Issue #182: changing more than this share of an account's stored operations replaces the part instead (binary COPY).
    private const double ReplaceShare = 0.5;

    /// <summary>
    /// Issue #182: the coverage notice of an account whose part is served from its last build while the worker rebuilds it.
    /// Not stored and not in the version: the version still hashes exactly the rows served.
    /// </summary>
    public const string OutdatedNotice = "Activity for this account is being updated with newer history or positions; the rows " +
        "shown are from its last update. Reload in a moment.";

    private sealed record Part(ActivityProjectedAccountState State, long Revision, string ObservationKey, DateTimeOffset? SnapshotAtUtc,
        DateTimeOffset? SnapshotAfterUtc, DateTimeOffset? SnapshotBeforeUtc, bool SnapshotPinned);

    public async Task<ActivityProjectedPage?> PageAsync(IReadOnlySet<Guid> accountIds, ActivityFilter filter, int page, int pageSize,
        CancellationToken ct)
    {
        var scope = accountIds.ToHashSet();
        var tried = new HashSet<Guid>();
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            List<Guid> missing, outdated;
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
            {
                var (observed, parts, stale) = await CurrentAsync(scope, ct);
                // Issue #182: a read builds an account that has no part yet, and tries each out-of-date part once without
                // waiting, so the owner's own change shows on the next read. A part another builder holds (the worker is building
                // it now) or whose rebuild failed is served as last built, with a notice, and the worker is woken for it.
                missing = stale.Where(id => !parts.ContainsKey(id)).ToList();
                outdated = stale.Where(id => parts.ContainsKey(id) && !tried.Contains(id)).ToList();
                if (missing.Count == 0 && outdated.Count == 0)
                {
                    var result = await ReadPageAsync(observed, parts, filter, page, pageSize, ct, stale);
                    if (stale.Count > 0)
                        await ExecuteAsync($"SELECT pg_notify({VesselNotifications.ChannelSql}, '')",
                            [new("channel", VesselNotifications.ActivityRebuild)], ct);
                    await transaction.CommitAsync(ct);
                    return result;
                }
                await transaction.CommitAsync(ct);
            }
            foreach (var id in missing) await RefreshAsync(id, ct);
            foreach (var id in outdated)
            {
                tried.Add(id);
                await TryRefreshOnceAsync(id, ct);
            }
        }
        return null;
    }

    /// <summary>
    /// Issue #182: a read's one non-waiting rebuild of an out-of-date part. A failed build leaves the last build to be served
    /// with the notice (the worker retries it); a cancelled read still stops.
    /// </summary>
    private async Task TryRefreshOnceAsync(Guid accountId, CancellationToken ct)
    {
        try { await TryRefreshAsync(accountId, ct); }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("The Activity rebuild of account {AccountId} during a read failed with {ErrorType}; its last build is served.",
                accountId, error.GetType().Name);
        }
    }

    /// <summary>The scoped enabled real accounts' observations and parts, and the accounts whose part is not current.</summary>
    private async Task<(ActivityObservations Observed, Dictionary<Guid, Part> Parts, List<Guid> Stale)> CurrentAsync(IReadOnlySet<Guid>? scope,
        CancellationToken ct)
    {
        var observed = await ActivityStore.ObservationsAsync(db, null, TradingMode.Real, ct, scope);
        var ids = observed.Accounts.Select(a => a.Id).ToArray();
        var revisions = await RevisionsAsync(ids, ct);
        var parts = await PartsAsync(ids, ct);
        var stale = observed.Accounts.Where(a => !Current(parts.GetValueOrDefault(a.Id), revisions.GetValueOrDefault(a.Id), observed, a))
            .Select(a => a.Id).ToList();
        return (observed, parts, stale);
    }

    private static bool Current(Part? part, long revision, ActivityObservations observed, Account account)
    {
        if (part is null || part.Revision != revision) return false;
        var snapshot = observed.Snapshots.SingleOrDefault(s => s.AccountId == account.Id);
        var funding = observed.FundingStates.SingleOrDefault(s => s.AccountId == account.Id);
        return part.ObservationKey == ActivityProjection.ObservationKey(account, snapshot, funding) &&
            ActivityProjection.SnapshotHolds(part.SnapshotAtUtc, part.SnapshotAfterUtc, part.SnapshotBeforeUtc, part.SnapshotPinned,
                snapshot?.ObservedAtUtc);
    }

    private async Task<ActivityProjectedPage> ReadPageAsync(ActivityObservations observed, Dictionary<Guid, Part> parts,
        ActivityFilter filter, int page, int pageSize, CancellationToken ct, IReadOnlyCollection<Guid>? outdated = null)
    {
        var accounts = observed.Accounts;
        var ids = accounts.Select(a => a.Id).ToArray();
        var states = accounts.ToDictionary(a => a.Id, a => parts[a.Id].State);
        var shown = accounts.Where(a => filter.MatchesAccount(a.Id, a.PortfolioId)).Select(a => a.Id).ToArray();
        var parameters = Filter(shown, filter);
        // One static statement per read: an absent filter's coalesce reduces to the column itself.
        var total = (int)(long)(await ScalarAsync("""
            SELECT count(*) FROM activity_operations
            WHERE owner_id = @owner AND account_id = ANY(@accounts) AND contract_id = coalesce(@contract, contract_id)
                AND direction IS NOT DISTINCT FROM coalesce(@direction, direction) AND status = coalesce(@status, status)
                AND partial >= @partial AND last_occurred_at >= coalesce(@from, '-infinity') AND last_occurred_at < coalesce(@to, 'infinity')
            """, parameters, ct))!;
        page = ListPaging.Clamp(page, pageSize, total);
        // The page's keys from the narrow rows, then those operations' list rows.
        var keys = new List<(Guid Account, string Operation)>();
        await using (var command = Command("""
            SELECT account_id, operation_id FROM activity_operations
            WHERE owner_id = @owner AND account_id = ANY(@accounts) AND contract_id = coalesce(@contract, contract_id)
                AND direction IS NOT DISTINCT FROM coalesce(@direction, direction) AND status = coalesce(@status, status)
                AND partial >= @partial AND last_occurred_at >= coalesce(@from, '-infinity') AND last_occurred_at < coalesce(@to, 'infinity')
            ORDER BY last_occurred_at DESC, account_id, operation_id LIMIT @take OFFSET @skip
            """, parameters))
        {
            command.Parameters.AddWithValue("take", pageSize);
            command.Parameters.AddWithValue("skip", ListPaging.Skip(page, pageSize));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) keys.Add((reader.GetGuid(0), reader.GetString(1)));
        }
        var found = new Dictionary<(Guid, string), ActivityOperationDto>();
        if (keys.Count > 0)
        {
            await using var command = Command("""
                SELECT account_id, operation_id, summary, contract_identity, contract_native, basis_notional, basis_quantity
                FROM activity_operation_rows WHERE owner_id = @owner AND account_id = ANY(@accounts) AND operation_id = ANY(@operations)
                """, [new("owner", db.CurrentOwnerId), new("accounts", keys.Select(k => k.Account).Distinct().ToArray()),
                new("operations", keys.Select(k => k.Operation).Distinct().ToArray())]);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                found[(reader.GetGuid(0), reader.GetString(1))] = ActivityProjection.Operation(reader.GetString(2), reader.GetString(3),
                    reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6));
        }
        var rows = keys.Select(k => found[k]).ToList();
        var (forced, forcedCounts) = await ActivityStore.ForcedAsync(db, ids, ct);
        var coverage = ActivityProjection.Coverage(accounts, states, forced, forcedCounts, observed.FundingStates);
        var version = await VersionAsync(observed, states, coverage, ct);
        // Issue #182: after the version, so the version stays the hash of the rows served.
        if (outdated is { Count: > 0 })
            coverage.AddRange(accounts.Where(a => outdated.Contains(a.Id)).Select(a => new ActivityCoverageDto(a.Id, null, OutdatedNotice)));
        var facets = new ActivityFacetsDto(
            states.Values.Where(s => s.OperationCount > 0).Select(s => s.AccountId).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToList(),
            states.Values.SelectMany(s => s.Contracts).Distinct().Order(StringComparer.Ordinal).ToList());
        return new(rows, page, total, states.Values.Sum(s => s.OperationCount), states.Values.Sum(s => s.FillCount), version, facets,
            coverage, accounts.SelectMany(a => states[a.Id].UnassignedFunding).ToList(),
            new(accounts, [], observed.Snapshots, new Dictionary<Guid, Guid>()));
    }

    // "partial" is an open operation with exited and remaining quantity, stored as its own column.
    private NpgsqlParameter[] Filter(Guid[] accounts, ActivityFilter filter) =>
    [
        new("owner", db.CurrentOwnerId), new("accounts", accounts), Text("contract", filter.Contract), Text("direction", filter.Direction),
        Text("status", filter.Status == "partial" ? "open" : filter.Status), new("partial", filter.Status == "partial"),
        Time("from", filter.From), Time("to", filter.To)
    ];

    private static NpgsqlParameter Text(string name, string? value) =>
        new(name, NpgsqlDbType.Text) { Value = value is null ? DBNull.Value : value };

    /// <summary>
    /// The scope's version, hashed once per exact set of account builds and funding attempt details (which only the version
    /// reads), so a page or filter change, or a routine observation, reads no operation twice.
    /// </summary>
    private async Task<string> VersionAsync(ActivityObservations observed, Dictionary<Guid, ActivityProjectedAccountState> states,
        IReadOnlyList<ActivityCoverageDto> coverage, CancellationToken ct)
    {
        var key = new StringBuilder(db.CurrentOwnerId.ToString("N"));
        foreach (var part in states.Values.OrderBy(s => s.AccountId)) key.Append('|').Append(part.AccountId.ToString("N")).Append(':').Append(part.BuildId);
        foreach (var attempt in observed.FundingStates.Where(s => states.ContainsKey(s.AccountId)).OrderBy(s => s.AccountId))
            key.Append('|').Append(attempt.AccountId.ToString("N")).Append(':').Append(attempt.LastAttemptToUtc.UtcTicks)
                .Append(':').Append(attempt.LastReadComplete);
        var cacheKey = key.ToString();
        if (state.TryVersion(cacheKey, out var cached)) return cached;
        var ids = states.Keys.ToArray();
        var funding = await db.FundingPayments.Where(p => ids.Contains(p.AccountId)).AsNoTracking().ToListAsync(ct);
        var omissions = await ActivityStore.OmissionsAsync(db, ids, ct);
        var version = await ActivityProjection.VersionAsync(SummariesAsync(ids, ct), coverage, funding,
            observed.FundingStates.Where(s => states.ContainsKey(s.AccountId)), omissions, ct);
        state.Remember(cacheKey, version);
        return version;
    }

    private async IAsyncEnumerable<string> SummariesAsync(Guid[] ids, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var command = Command("""
            SELECT summary FROM activity_operation_rows WHERE owner_id = @owner AND account_id = ANY(@accounts)
            ORDER BY last_occurred_at DESC, account_id, operation_id
            """, [new("owner", db.CurrentOwnerId), new("accounts", ids)]);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        while (await reader.ReadAsync(ct)) yield return reader.GetString(0);
    }

    /// <summary>
    /// Issue #183: reads <paramref name="read"/> from current parts only, in one repeatable-read snapshot. Summaries are
    /// financial totals and are never served from an out-of-date build, so a part that is not current (never built or out of
    /// date) gets one rebuild attempt that never waits, as a page's does. When another builder holds that account (the worker
    /// is building it, as after a migration that marks every part out of date) or the rebuild fails, this returns null at once
    /// and the caller aggregates in memory, as before the read model; so does a read that writes kept racing.
    /// </summary>
    private async Task<T?> SettledAsync<T>(IReadOnlySet<Guid>? scope, Func<ActivityObservations, Dictionary<Guid, Part>, Task<T?>> read,
        CancellationToken ct) where T : class
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            List<Guid> stale;
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
            {
                (var observed, var parts, stale) = await CurrentAsync(scope, ct);
                if (stale.Count == 0)
                {
                    var result = await read(observed, parts);
                    await transaction.CommitAsync(ct);
                    return result;
                }
                await transaction.CommitAsync(ct);
            }
            foreach (var id in stale)
            {
                ActivityRefreshOutcome outcome;
                try { outcome = await TryRefreshAsync(id, ct); }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning("The Activity rebuild of account {AccountId} during a summary read failed with {ErrorType}; the " +
                        "summary is aggregated in memory.", id, error.GetType().Name);
                    return null;
                }
                if (outcome == ActivityRefreshOutcome.Busy)
                {
                    logger.LogInformation("Another builder holds the Activity part of account {AccountId}; the summary is aggregated in memory.", id);
                    return null;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Issue #183: whether the stored operation <c>o</c> (columns <c>account_id</c>, <c>operation_id</c>) holds an execution
    /// of an order with known missing executions (<see cref="Vessel.Application.Plays.Execution.ExecutionIntegrity"/>'s rule,
    /// by the shared <c>OrderKey</c>): an order an import left an execution of out, or a filled order other than a position
    /// TP/SL whose size is unreported or larger than its retained executions. The retained quantity is stored with the
    /// operation (it moves only with the account's fills, which rebuild the part); the order is read live, by its whole
    /// unique key, one lookup per key of this operation (the <c>OFFSET 0</c> keeps the planner from reading an account's
    /// orders first). No fill is read.
    /// </summary>
    private const string MissingSql = """
        EXISTS (SELECT 1 FROM activity_operation_rows r
            CROSS JOIN LATERAL unnest(r.order_contracts, r.order_ids, r.order_retained) AS k(contract, external, retained)
            CROSS JOIN LATERAL (SELECT io."ExecutionsOmitted", io."Status", io."IsPositionTpsl", io."OriginalSize" FROM imported_orders io
                WHERE io."OwnerId" = @owner AND io."AccountId" = r.account_id AND io."ContractId" = k.contract
                    AND io."ExternalOrderId" = k.external OFFSET 0) io
            WHERE r.owner_id = @owner AND r.account_id = o.account_id AND r.operation_id = o.operation_id
                AND (io."ExecutionsOmitted" OR io."Status" = 'filled' AND NOT io."IsPositionTpsl" AND
                    (io."OriginalSize" IS NULL OR io."OriginalSize" > k.retained::numeric)))
        """;

    /// <summary>
    /// Issue #183: Overview's per-account period results (parameters <c>owner</c>, <c>accounts</c>, <c>to</c> and nullable
    /// <c>from</c>), read by <c>ix_activity_operations_results</c>. Public so the plan test explains the exact statement.
    /// </summary>
    public const string ResultsSql = $"""
            WITH ops AS MATERIALIZED (
                SELECT o.account_id, o.status, o.closed_at IS NOT NULL AND o.net_result IS NOT NULL AS known, o.net_result,
                    CASE WHEN o.status = 'closed' AND o.closed_at IS NOT NULL AND o.net_result IS NOT NULL THEN {MissingSql} ELSE false END
                        AS missing
                FROM activity_operations o
                WHERE o.owner_id = @owner AND o.account_id = ANY(@accounts) AND o.status IN ('closed', 'incomplete')
                    AND coalesce(o.closed_at, o.last_occurred_at) <= @to AND coalesce(o.closed_at, o.last_occurred_at) >= coalesce(@from, '-infinity'))
            SELECT account_id,
                count(*) FILTER (WHERE status = 'incomplete'),
                count(*) FILTER (WHERE status = 'closed' AND NOT known),
                count(*) FILTER (WHERE status = 'closed' AND known AND NOT missing),
                count(*) FILTER (WHERE missing),
                (sum(net_result::numeric) FILTER (WHERE status = 'closed' AND known AND NOT missing))::text
            FROM ops
            GROUP BY account_id
        """;

    /// <summary>
    /// Issue #183: the closed operations sizing and Review score (parameters <c>owner</c>, <c>accounts</c> and
    /// <c>allocated</c>). Public so the plan test explains the exact statement.
    /// </summary>
    public const string ClosedOperationsSql = $"""
            SELECT w.summary, w.contract_identity, w.contract_native, w.basis_notional, w.basis_quantity, w.entry_notional,
                CASE WHEN o.status = 'closed' AND o.net_result IS NOT NULL THEN {MissingSql} ELSE false END, w.fill_ids && @allocated
            FROM activity_operations o
            JOIN activity_operation_rows w ON w.owner_id = @owner AND w.account_id = o.account_id AND w.operation_id = o.operation_id
            WHERE o.owner_id = @owner AND o.account_id = ANY(@accounts) AND o.status IN ('closed', 'incomplete') AND o.closed_at IS NOT NULL
            ORDER BY o.last_occurred_at DESC, o.account_id, o.operation_id
        """;

    /// <summary>
    /// Issue #183: Overview's realized-result inputs for these accounts from current parts: per account, the closed and
    /// incomplete operations placed in the period by their exit (else their last execution), counted and summed in SQL with
    /// the missing-execution rule; and the observations, retained fill counts and coverage the totals read beside them.
    /// </summary>
    public Task<ActivityResultFacts?> ResultsAsync(IReadOnlySet<Guid> accountIds, DateTimeOffset asOf, DateTimeOffset? from,
        CancellationToken ct) => SettledAsync(accountIds.ToHashSet(), async (observed, parts) =>
    {
        var accounts = observed.Accounts;
        var ids = accounts.Select(a => a.Id).ToArray();
        var states = accounts.ToDictionary(a => a.Id, a => parts[a.Id].State);
        var (forced, forcedCounts) = await ActivityStore.ForcedAsync(db, ids, ct);
        var coverage = ActivityProjection.Coverage(accounts, states, forced, forcedCounts, observed.FundingStates);
        var results = new Dictionary<Guid, ActivityAccountResult>();
        await using (var command = Command(ResultsSql, [new("owner", db.CurrentOwnerId), new("accounts", ids),
                Time("to", FloorMicros(asOf)), Time("from", from is { } start ? CeilingMicros(start) : null)]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                results[reader.GetGuid(0)] = new(reader.GetGuid(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2), (int)reader.GetInt64(3),
                    (int)reader.GetInt64(4), reader.IsDBNull(5) ? null : ExactAmount.Parse(reader.GetString(5)).ToString());
        return new ActivityResultFacts(observed.Snapshots, coverage, observed.FundingStates,
            states.ToDictionary(p => p.Key, p => p.Value.FillCount), results);
    }, ct);

    /// <summary>
    /// Issue #183: the closed operations with an exit time (status closed or incomplete) of these enabled real accounts (all of
    /// the owner's when null) from current parts, as list rows with their exact entry notional, newest first, each with whether
    /// it holds an execution of an order with known missing executions and whether it holds one of
    /// <paramref name="allocatedFillIds"/>. What the sizing fallback and Review score, without aggregating any fill.
    /// </summary>
    public Task<IReadOnlyList<ActivityClosedOperation>?> ClosedOperationsAsync(IReadOnlySet<Guid>? accountIds,
        IReadOnlySet<Guid> allocatedFillIds, CancellationToken ct) => SettledAsync<IReadOnlyList<ActivityClosedOperation>>(
        accountIds?.ToHashSet(), async (observed, _) =>
    {
        var result = new List<ActivityClosedOperation>();
        await using var command = Command(ClosedOperationsSql, [new("owner", db.CurrentOwnerId),
                new("accounts", observed.Accounts.Select(a => a.Id).ToArray()), new("allocated", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = allocatedFillIds.ToArray() }]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(ActivityProjection.Operation(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)),
                reader.GetBoolean(6), reader.GetBoolean(7)));
        return result;
    }, ct);

    /// <summary>Issue #183: one stored operation of an enabled real account's current part; null when the account is not one.</summary>
    public Task<ActivityStoredOperation?> OperationAsync(Guid accountId, string operationId, CancellationToken ct) =>
        SettledAsync(new HashSet<Guid> { accountId }, async (observed, _) =>
        {
            if (observed.Accounts.Count == 0) return null;
            await using var command = Command("""
                SELECT o.contract_id, r.summary FROM activity_operations o
                JOIN activity_operation_rows r ON r.owner_id = @owner AND r.account_id = o.account_id AND r.operation_id = o.operation_id
                WHERE o.owner_id = @owner AND o.account_id = @account AND o.operation_id = @operation
                """, [new("owner", db.CurrentOwnerId), new("account", accountId), new("operation", operationId)]);
            await using var reader = await command.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct) ? new ActivityStoredOperation(reader.GetString(0), reader.GetString(1)) : new(null, null);
        }, ct);

    // PostgreSQL keeps microseconds: an instant at or before asOf is at or before its whole microsecond, and one at or after
    // the period start is at or after the next whole microsecond, so the SQL period is the in-memory one.
    private static DateTimeOffset FloorMicros(DateTimeOffset at) => new(at.UtcTicks - at.UtcTicks % 10, TimeSpan.Zero);

    private static DateTimeOffset CeilingMicros(DateTimeOffset at) => at.UtcTicks % 10 == 0 ? at.ToUniversalTime()
        : new(at.UtcTicks - at.UtcTicks % 10 + 10, TimeSpan.Zero);

    /// <summary>
    /// Rebuilds one account's part when it is not current, waiting while another refresh holds the account: a read of an
    /// account that was never built, and <c>activity-rebuild --apply</c>. True when it wrote a part.
    /// </summary>
    public async Task<bool> RefreshAsync(Guid accountId, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(50);
        while (true)
        {
            var outcome = await TryRefreshAsync(accountId, ct);
            if (outcome != ActivityRefreshOutcome.Busy) return outcome == ActivityRefreshOutcome.Rebuilt;
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(1).Ticks));
        }
    }

    /// <summary>
    /// Issue #182: rebuilds one account's part when it is not current, or returns <see cref="ActivityRefreshOutcome.Busy"/> at
    /// once when another refresh holds it. One repeatable-read transaction claims the account with a transaction advisory
    /// lock as its first statement (never waiting, so its snapshot is never older than the claim), reads the revision and
    /// facts, builds the part and writes it; the claim ends with the transaction, also when the connection is lost. A part
    /// built from an older revision than the stored one is never written. An existing part of this owner is updated in place:
    /// only operations whose stored rows differ are written and vanished ones deleted; otherwise the part is replaced.
    /// </summary>
    public async Task<ActivityRefreshOutcome> TryRefreshAsync(Guid accountId, CancellationToken ct)
    {
        var gate = state.Refresh(accountId);
        if (!await gate.WaitAsync(0, ct)) return ActivityRefreshOutcome.Busy;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            if (await ScalarAsync("SELECT pg_try_advisory_xact_lock(hashtextextended('vessel.activity-projection:' || @account::text, 0))",
                    [new("account", accountId)], ct) is not true)
                return ActivityRefreshOutcome.Busy;
            var (observed, _, stale) = await CurrentAsync(new HashSet<Guid> { accountId }, ct);
            if (stale.Count == 0 || observed.Accounts.Count == 0)
            {
                await transaction.CommitAsync(ct);
                return ActivityRefreshOutcome.Current;
            }
            var revision = (await RevisionsAsync([accountId], ct)).GetValueOrDefault(accountId);
            var facts = await store.ReadAsync(accountId, TradingMode.Real, ct);
            var part = ActivityProjection.Build(facts, accountId, venues);
            if (part is null || !await WriteAsync(part, revision, ct)) return ActivityRefreshOutcome.Current;
            await transaction.CommitAsync(ct);
            return ActivityRefreshOutcome.Rebuilt;
        }
        // The account was deleted meanwhile: nothing to store.
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation) { return ActivityRefreshOutcome.Current; }
        // A refresh that committed just before this snapshot was taken: the next attempt sees its part.
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation)
        {
            return ActivityRefreshOutcome.Busy;
        }
        finally { gate.Release(); }
    }

    private async Task<bool> WriteAsync(ActivityProjectedAccount part, long revision, CancellationToken ct)
    {
        NpgsqlParameter Account() => new("account", part.AccountId);
        NpgsqlParameter Owner() => new("owner", db.CurrentOwnerId);
        // Only an account that still exists for this owner gets a part (the context filters by owner).
        if (!await db.Accounts.AnyAsync(a => a.Id == part.AccountId, ct)) return false;
        var stored = await ScalarAsync("SELECT revision FROM activity_projection_accounts WHERE owner_id = @owner AND account_id = @account",
            [Owner(), Account()], ct) as long?;
        if (stored > revision) return false;
        if (stored is null || !await UpdateAsync(part, revision, Account, Owner, ct)) await ReplaceAsync(part, revision, Account, Owner, ct);
        return true;
    }

    /// <summary>
    /// Issue #182: writes only the operations whose stored rows differ from the new build, deletes the ones it no longer has,
    /// and moves the part's own row to the new build. False, having written nothing, when so many operations changed that a
    /// replacement is cheaper.
    /// </summary>
    private async Task<bool> UpdateAsync(ActivityProjectedAccount part, long revision, Func<NpgsqlParameter> Account,
        Func<NpgsqlParameter> Owner, CancellationToken ct)
    {
        var narrow = new Dictionary<string, (long At, string Contract, string? Direction, string Status, bool Partial, long? ClosedAt,
            string? Net)>(StringComparer.Ordinal);
        await using (var command = Command("""
            SELECT operation_id, last_occurred_at, contract_id, direction, status, partial, closed_at, net_result FROM activity_operations
            WHERE owner_id = @owner AND account_id = @account
            """, [Owner(), Account()]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                narrow[reader.GetString(0)] = (Micros(reader.GetFieldValue<DateTimeOffset>(1)), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4), reader.GetBoolean(5),
                    reader.IsDBNull(6) ? null : Micros(reader.GetFieldValue<DateTimeOffset>(6)), reader.IsDBNull(7) ? null : reader.GetString(7));
        var rows = new Dictionary<string, (long At, string Identity, bool Native, string? Notional, string? Quantity, string Hash, string? Entry,
            string Facts)>(StringComparer.Ordinal);
        await using (var command = Command($"""
            SELECT operation_id, last_occurred_at, contract_identity, contract_native, basis_notional, basis_quantity,
                encode(sha256(convert_to(summary, 'UTF8')), 'hex'), entry_notional, {FactsKeySql}
            FROM activity_operation_rows WHERE owner_id = @owner AND account_id = @account
            """, [Owner(), Account()]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows[reader.GetString(0)] = (Micros(reader.GetFieldValue<DateTimeOffset>(1)), reader.GetString(2), reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8));
        var changed = part.Operations.Where(o =>
        {
            var at = Micros(o.LastOccurredAtUtc);
            return !narrow.TryGetValue(o.Id, out var n) || !rows.TryGetValue(o.Id, out var r) ||
                n != (at, o.ContractId, o.Direction, o.Status, o.Partial, o.ClosedAtUtc is { } closed ? Micros(closed) : null, o.NetResultUsd) ||
                r != (at, o.ContractIdentity, o.ContractNative, o.BasisNotional, o.BasisQuantity, Hash(o.Summary), o.EntryNotional, o.FactsKey);
        }).ToList();
        var kept = part.Operations.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var removed = narrow.Keys.Concat(rows.Keys).Where(id => !kept.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (changed.Count + removed.Length > Math.Max(1, part.Operations.Count * ReplaceShare)) return false;
        if (removed.Length > 0)
        {
            var ids = new NpgsqlParameter("ids", removed);
            await ExecuteAsync("DELETE FROM activity_operations WHERE owner_id = @owner AND account_id = @account AND operation_id = ANY(@ids)",
                [Owner(), Account(), ids], ct);
            await ExecuteAsync("DELETE FROM activity_operation_rows WHERE owner_id = @owner AND account_id = @account AND operation_id = ANY(@ids)",
                [Owner(), Account(), ids], ct);
        }
        if (changed.Count > 0)
        {
            NpgsqlParameter Texts(string name, IEnumerable<string?> values) =>
                new(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values.ToArray() };
            NpgsqlParameter Ids() => Texts("ids", changed.Select(o => o.Id));
            NpgsqlParameter Times() => new("times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
                { Value = changed.Select(o => o.LastOccurredAtUtc.ToUniversalTime()).ToArray() };
            await ExecuteAsync("""
                INSERT INTO activity_operations (account_id, operation_id, owner_id, last_occurred_at, contract_id, direction, status, partial,
                    closed_at, net_result)
                SELECT @account, o.id, @owner, o.at, o.contract, o.direction, o.status, o.partial, o.closed, o.net
                FROM unnest(@ids, @times, @contracts, @directions, @statuses, @partials, @closed, @nets)
                    AS o(id, at, contract, direction, status, partial, closed, net)
                ON CONFLICT (account_id, operation_id) DO UPDATE SET last_occurred_at = EXCLUDED.last_occurred_at,
                    contract_id = EXCLUDED.contract_id, direction = EXCLUDED.direction, status = EXCLUDED.status, partial = EXCLUDED.partial,
                    closed_at = EXCLUDED.closed_at, net_result = EXCLUDED.net_result
                """,
            [
                Account(), Owner(), Ids(), Times(), Texts("contracts", changed.Select(o => o.ContractId)),
                Texts("directions", changed.Select(o => o.Direction)), Texts("statuses", changed.Select(o => o.Status)),
                new("partials", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = changed.Select(o => o.Partial).ToArray() },
                new("closed", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)
                    { Value = changed.Select(o => o.ClosedAtUtc is { } at ? (object)at.ToUniversalTime() : DBNull.Value).ToArray() },
                Texts("nets", changed.Select(o => o.NetResultUsd))
            ], ct);
            await ExecuteAsync("""
                INSERT INTO activity_operation_rows (account_id, operation_id, owner_id, last_occurred_at, contract_identity, contract_native,
                    basis_notional, basis_quantity, summary, entry_notional, order_contracts, order_ids, order_retained, fill_ids)
                SELECT @account, o.id, @owner, o.at, o.identity, o.native, o.notional, o.quantity, o.summary, o.entry,
                    ARRAY(SELECT e FROM jsonb_array_elements_text(o.facts::jsonb -> 'c') WITH ORDINALITY AS x(e, n) ORDER BY n),
                    ARRAY(SELECT e FROM jsonb_array_elements_text(o.facts::jsonb -> 'o') WITH ORDINALITY AS x(e, n) ORDER BY n),
                    ARRAY(SELECT e FROM jsonb_array_elements_text(o.facts::jsonb -> 'q') WITH ORDINALITY AS x(e, n) ORDER BY n),
                    ARRAY(SELECT e::uuid FROM jsonb_array_elements_text(o.facts::jsonb -> 'f') WITH ORDINALITY AS x(e, n) ORDER BY n)
                FROM unnest(@ids, @times, @identities, @natives, @notionals, @quantities, @summaries, @entries, @facts)
                    AS o(id, at, identity, native, notional, quantity, summary, entry, facts)
                ON CONFLICT (account_id, operation_id) DO UPDATE SET last_occurred_at = EXCLUDED.last_occurred_at,
                    contract_identity = EXCLUDED.contract_identity, contract_native = EXCLUDED.contract_native,
                    basis_notional = EXCLUDED.basis_notional, basis_quantity = EXCLUDED.basis_quantity, summary = EXCLUDED.summary,
                    entry_notional = EXCLUDED.entry_notional, order_contracts = EXCLUDED.order_contracts, order_ids = EXCLUDED.order_ids,
                    order_retained = EXCLUDED.order_retained, fill_ids = EXCLUDED.fill_ids
                """,
            [
                Account(), Owner(), Ids(), Times(), Texts("identities", changed.Select(o => o.ContractIdentity)),
                new("natives", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = changed.Select(o => o.ContractNative).ToArray() },
                Texts("notionals", changed.Select(o => o.BasisNotional)), Texts("quantities", changed.Select(o => o.BasisQuantity)),
                Texts("summaries", changed.Select(o => o.Summary)), Texts("entries", changed.Select(o => o.EntryNotional)),
                Texts("facts", changed.Select(FactsJson))
            ], ct);
        }
        await ExecuteAsync("""
            UPDATE activity_projection_accounts SET build_id = nextval('activity_projection_builds'), revision = @revision,
                observation_key = @key, snapshot_at = @at, snapshot_after = @after, snapshot_before = @before, snapshot_pinned = @pinned,
                fill_count = @fills, operation_count = @operations, contracts = @contracts, coverage = @coverage,
                unassigned_funding = @unassigned, built_at = now()
            WHERE owner_id = @owner AND account_id = @account
            """, [Account(), Owner(), .. PartValues(part, revision)], ct);
        return true;
    }

    // PostgreSQL keeps microseconds; a build's times are compared at that precision.
    private static long Micros(DateTimeOffset at) => at.UtcTicks / 10;

    private static string Hash(string summary) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(summary)));

    /// <summary>Issue #183: <see cref="ActivityProjectedOperation.FactsKey"/> computed from a stored row's arrays.</summary>
    private const string FactsKeySql = "encode(sha256(convert_to(array_to_string(order_contracts, chr(31)) || chr(30) || " +
        "array_to_string(order_ids, chr(31)) || chr(30) || array_to_string(order_retained, chr(31)) || chr(30) || " +
        "array_to_string(fill_ids, ','), 'UTF8')), 'hex')";

    // One operation's order keys and fill IDs, passed per row to an unnest of the changed operations (arrays of unequal length).
    private static string FactsJson(ActivityProjectedOperation o) =>
        JsonSerializer.Serialize(new { c = o.OrderContracts, o = o.OrderIds, q = o.OrderRetained, f = o.FillIds });

    private static NpgsqlParameter[] PartValues(ActivityProjectedAccount part, long revision) =>
    [
        new("revision", revision), new("key", part.ObservationKey),
        Time("at", part.SnapshotAtUtc), Time("after", part.SnapshotAfterUtc), Time("before", part.SnapshotBeforeUtc),
        new("pinned", part.SnapshotPinned), new("fills", part.FillCount), new("operations", part.Operations.Count),
        new("contracts", part.Contracts.ToArray()), new("coverage", JsonSerializer.Serialize(part.Coverage)),
        new("unassigned", JsonSerializer.Serialize(part.UnassignedFunding))
    ];

    private async Task ReplaceAsync(ActivityProjectedAccount part, long revision, Func<NpgsqlParameter> Account, Func<NpgsqlParameter> Owner,
        CancellationToken ct)
    {
        // By account alone: a part another owner left before the account moved is replaced, never read.
        await ExecuteAsync("DELETE FROM activity_projection_accounts WHERE account_id = @account", [Account()], ct);
        await ExecuteAsync("""
            INSERT INTO activity_projection_accounts (account_id, owner_id, build_id, revision, observation_key, snapshot_at,
                snapshot_after, snapshot_before, snapshot_pinned, fill_count, operation_count, contracts, coverage, unassigned_funding, built_at)
            VALUES (@account, @owner, nextval('activity_projection_builds'), @revision, @key, @at, @after, @before, @pinned, @fills,
                @operations, @contracts, @coverage, @unassigned, now())
            """, [Account(), Owner(), .. PartValues(part, revision)], ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await using (var copy = await connection.BeginBinaryImportAsync("""
            COPY activity_operations (account_id, operation_id, owner_id, last_occurred_at, contract_id, direction, status, partial,
                closed_at, net_result) FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var o in part.Operations)
            {
                await copy.StartRowAsync(ct);
                await copy.WriteAsync(part.AccountId, NpgsqlDbType.Uuid, ct);
                await copy.WriteAsync(o.Id, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(db.CurrentOwnerId, NpgsqlDbType.Uuid, ct);
                await copy.WriteAsync(o.LastOccurredAtUtc.ToUniversalTime(), NpgsqlDbType.TimestampTz, ct);
                await copy.WriteAsync(o.ContractId, NpgsqlDbType.Text, ct);
                await WriteNullableAsync(copy, o.Direction, ct);
                await copy.WriteAsync(o.Status, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(o.Partial, NpgsqlDbType.Boolean, ct);
                if (o.ClosedAtUtc is { } closed) await copy.WriteAsync(closed.ToUniversalTime(), NpgsqlDbType.TimestampTz, ct);
                else await copy.WriteNullAsync(ct);
                await WriteNullableAsync(copy, o.NetResultUsd, ct);
            }
            await copy.CompleteAsync(ct);
        }
        await using (var copy = await connection.BeginBinaryImportAsync("""
            COPY activity_operation_rows (account_id, operation_id, owner_id, last_occurred_at, contract_identity, contract_native,
                basis_notional, basis_quantity, summary, entry_notional, order_contracts, order_ids, order_retained, fill_ids)
                FROM STDIN (FORMAT BINARY)
            """, ct))
        {
            foreach (var o in part.Operations)
            {
                await copy.StartRowAsync(ct);
                await copy.WriteAsync(part.AccountId, NpgsqlDbType.Uuid, ct);
                await copy.WriteAsync(o.Id, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(db.CurrentOwnerId, NpgsqlDbType.Uuid, ct);
                await copy.WriteAsync(o.LastOccurredAtUtc.ToUniversalTime(), NpgsqlDbType.TimestampTz, ct);
                await copy.WriteAsync(o.ContractIdentity, NpgsqlDbType.Text, ct);
                await copy.WriteAsync(o.ContractNative, NpgsqlDbType.Boolean, ct);
                await WriteNullableAsync(copy, o.BasisNotional, ct);
                await WriteNullableAsync(copy, o.BasisQuantity, ct);
                await copy.WriteAsync(o.Summary, NpgsqlDbType.Text, ct);
                await WriteNullableAsync(copy, o.EntryNotional, ct);
                await copy.WriteAsync(o.OrderContracts.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(o.OrderIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(o.OrderRetained.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text, ct);
                await copy.WriteAsync(o.FillIds.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid, ct);
            }
            await copy.CompleteAsync(ct);
        }
    }

    private static async Task WriteNullableAsync(NpgsqlBinaryImporter copy, string? value, CancellationToken ct)
    {
        if (value is null) await copy.WriteNullAsync(ct);
        else await copy.WriteAsync(value, NpgsqlDbType.Text, ct);
    }

    /// <summary>The owner's enabled real accounts whose part is not current (what the worker or <c>activity-rebuild</c> rebuilds).</summary>
    public async Task<(int Accounts, IReadOnlyList<Guid> Stale)> StaleAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var (observed, _, stale) = await CurrentAsync(null, ct);
        await transaction.CommitAsync(ct);
        return (observed.Accounts.Count, stale);
    }

    /// <summary>
    /// <c>activity-verify</c>: recomputes the owner's whole real aggregate in memory, from the facts read in the same snapshot as
    /// the stored parts, and compares every current part with that aggregate's part for the account, operation by operation,
    /// then the owner-wide version and coverage, read as a page in that same snapshot. Parts that are not current are counted,
    /// never compared. Read-only.
    /// </summary>
    public async Task<ActivityVerifyResult> VerifyAsync(CancellationToken ct)
    {
        ActivityFacts facts;
        Dictionary<Guid, Part> parts;
        ActivityObservations observed;
        List<Guid> stale;
        Dictionary<Guid, Dictionary<string, ActivityProjectedOperation>> stored;
        ActivityProjectedPage? page = null;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            (observed, parts, stale) = await CurrentAsync(null, ct);
            facts = await store.ReadAsync(null, TradingMode.Real, ct);
            stored = await OperationsAsync(observed.Accounts.Select(a => a.Id).ToArray(), ct);
            // The owner-wide page from the same snapshot: a later snapshot can differ in funding attempts or enabled accounts
            // without any build changing.
            if (stale.Count == 0 && observed.Accounts.Count > 0)
                page = await ReadPageAsync(observed, parts, new ActivityFilter(null, null, null, null, null, null, null), 1, 1, ct);
            await transaction.CommitAsync(ct);
        }
        var aggregate = ActivityService.Aggregate(facts, TradingMode.Real, null, null, venues);
        var expected = ActivityProjection.Split(aggregate).ToDictionary(p => p.AccountId);
        var differences = new List<string>();
        var operations = 0;
        void Differ(string text) { if (differences.Count < 1000) differences.Add(text); }
        if (!expected.Keys.ToHashSet().SetEquals(observed.Accounts.Select(a => a.Id)))
            Differ("The aggregate and the read model see different enabled real accounts.");
        foreach (var account in observed.Accounts)
        {
            if (stale.Contains(account.Id) || !expected.TryGetValue(account.Id, out var want)) continue;
            var have = parts[account.Id].State;
            var rows = stored.GetValueOrDefault(account.Id) ?? [];
            operations += rows.Count;
            if (have.FillCount != want.FillCount) Differ($"Account {account.Id}: retained fill count differs.");
            if (!have.Contracts.SequenceEqual(want.Contracts, StringComparer.Ordinal)) Differ($"Account {account.Id}: contracts differ.");
            if (JsonSerializer.Serialize(have.Coverage) != JsonSerializer.Serialize(want.Coverage)) Differ($"Account {account.Id}: coverage differs.");
            if (JsonSerializer.Serialize(have.UnassignedFunding) != JsonSerializer.Serialize(want.UnassignedFunding))
                Differ($"Account {account.Id}: unattributed funding differs.");
            if (have.OperationCount != rows.Count) Differ($"Account {account.Id}: stored operation count differs from its rows.");
            foreach (var o in want.Operations)
                if (!rows.TryGetValue(o.Id, out var row)) Differ($"Account {account.Id}: operation {o.Id} is missing.");
                else if (row != o) Differ($"Account {account.Id}: operation {o.Id} differs.");
            foreach (var id in rows.Keys.Except(want.Operations.Select(o => o.Id)))
                Differ($"Account {account.Id}: operation {id} is not in the aggregate.");
        }
        if (page is not null)
        {
            if (page.Version != aggregate.Version) Differ("The owner-wide version differs.");
            if (JsonSerializer.Serialize(page.Coverage) != JsonSerializer.Serialize(aggregate.Coverage)) Differ("The owner-wide coverage differs.");
            if (page.ScopeCount != aggregate.Operations.Count) Differ("The owner-wide operation count differs.");
        }
        return new(observed.Accounts.Count, operations, stale.Count, differences);
    }

    private async Task<Dictionary<Guid, Dictionary<string, ActivityProjectedOperation>>> OperationsAsync(Guid[] ids, CancellationToken ct)
    {
        var narrow = new Dictionary<(Guid, string), (DateTimeOffset Last, string Contract, string? Direction, string Status, bool Partial,
            DateTimeOffset? ClosedAt, string? Net)>();
        await using (var command = Command("""
            SELECT account_id, operation_id, last_occurred_at, contract_id, direction, status, partial, closed_at, net_result
            FROM activity_operations WHERE owner_id = @owner AND account_id = ANY(@accounts)
            """, [new("owner", db.CurrentOwnerId), new("accounts", ids)]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                narrow[(reader.GetGuid(0), reader.GetString(1))] = (reader.GetFieldValue<DateTimeOffset>(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetString(5), reader.GetBoolean(6),
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7), reader.IsDBNull(8) ? null : reader.GetString(8));
        var result = new Dictionary<Guid, Dictionary<string, ActivityProjectedOperation>>();
        await using (var command = Command("""
            SELECT account_id, operation_id, last_occurred_at, contract_identity, contract_native, basis_notional, basis_quantity, summary,
                entry_notional, order_contracts, order_ids, order_retained, fill_ids
            FROM activity_operation_rows WHERE owner_id = @owner AND account_id = ANY(@accounts)
            """, [new("owner", db.CurrentOwnerId), new("accounts", ids)]))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var account = reader.GetGuid(0);
                var id = reader.GetString(1);
                if (!result.TryGetValue(account, out var rows)) result[account] = rows = new(StringComparer.Ordinal);
                // A row without its narrow twin (or with another time) never equals the aggregate's operation.
                var n = narrow.Remove((account, id), out var found) ? found
                    : (reader.GetFieldValue<DateTimeOffset>(2), "", null, "", false, null, null);
                rows[id] = new ActivityProjectedOperation(id, reader.GetFieldValue<DateTimeOffset>(2) == n.Last ? n.Last : DateTimeOffset.MinValue,
                    n.Contract, n.Direction, n.Status, n.Partial, reader.GetString(3), reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetString(7))
                {
                    ClosedAtUtc = n.ClosedAt, NetResultUsd = n.Net, EntryNotional = reader.IsDBNull(8) ? null : reader.GetString(8),
                    OrderContracts = reader.GetFieldValue<string[]>(9), OrderIds = reader.GetFieldValue<string[]>(10),
                    OrderRetained = reader.GetFieldValue<string[]>(11), FillIds = reader.GetFieldValue<Guid[]>(12)
                };
            }
        // Narrow rows without a list row are extra operations to the comparison.
        foreach (var ((account, id), n) in narrow)
        {
            if (!result.TryGetValue(account, out var rows)) result[account] = rows = new(StringComparer.Ordinal);
            rows[id] = new ActivityProjectedOperation(id, n.Last, n.Contract, n.Direction, n.Status, n.Partial, "", false, null, null, "")
                { ClosedAtUtc = n.ClosedAt, NetResultUsd = n.Net };
        }
        return result;
    }

    private async Task<Dictionary<Guid, long>> RevisionsAsync(Guid[] ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, long>();
        await using var command = Command(
            "SELECT account_id, revision FROM activity_account_revisions WHERE owner_id = @owner AND account_id = ANY(@accounts)",
            [new("owner", db.CurrentOwnerId), new("accounts", ids)]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result[reader.GetGuid(0)] = reader.GetInt64(1);
        return result;
    }

    private async Task<Dictionary<Guid, Part>> PartsAsync(Guid[] ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, Part>();
        await using var command = Command("""
            SELECT account_id, build_id, revision, observation_key, snapshot_at, snapshot_after, snapshot_before, snapshot_pinned,
                fill_count, operation_count, contracts, coverage, unassigned_funding
            FROM activity_projection_accounts WHERE owner_id = @owner AND account_id = ANY(@accounts)
            """, [new("owner", db.CurrentOwnerId), new("accounts", ids)]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            DateTimeOffset? At(int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
            var account = reader.GetGuid(0);
            var parsed = new ActivityProjectedAccountState(account, reader.GetInt64(1), reader.GetInt32(8), reader.GetInt32(9),
                reader.GetFieldValue<string[]>(10),
                JsonSerializer.Deserialize<List<ActivityCoverageDto>>(reader.GetString(11)) ?? [],
                JsonSerializer.Deserialize<List<OperationFundingDto>>(reader.GetString(12)) ?? []);
            result[account] = new(parsed, reader.GetInt64(2), reader.GetString(3), At(4), At(5), At(6), reader.GetBoolean(7));
        }
        return result;
    }

    private NpgsqlCommand Command(string sql, IEnumerable<NpgsqlParameter> parameters)
    {
        var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection(),
            (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction());
        foreach (var parameter in parameters) command.Parameters.Add(parameter.Clone());
        return command;
    }

    private async Task<object?> ScalarAsync(string sql, IEnumerable<NpgsqlParameter> parameters, CancellationToken ct)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteScalarAsync(ct);
    }

    private async Task<int> ExecuteAsync(string sql, IEnumerable<NpgsqlParameter> parameters, CancellationToken ct)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlParameter Time(string name, DateTimeOffset? value) =>
        new(name, NpgsqlDbType.TimestampTz) { Value = value is { } at ? at.ToUniversalTime() : DBNull.Value };
}
