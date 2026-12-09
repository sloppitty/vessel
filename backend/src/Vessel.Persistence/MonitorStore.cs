using Vessel.Application.Common;
using Microsoft.EntityFrameworkCore;
using Vessel.Application.Ownership;
using Vessel.Application.Credentials;
using Vessel.Application.Monitoring;
using Vessel.Application.Venues;
using Vessel.Application.Workspace;
using Vessel.Domain.Accounts;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Domain.Common;

namespace Vessel.Persistence;

public sealed class MonitorStore(VesselDbContext db, UnitOfWork unitOfWork, IServerStateStore server,
    IJournalOwnerDirectory owners, MonitorOptions options) : IMonitorStore
{
    private readonly MonitorOptions settings = options;
    private IQueryable<MonitorAccount> Rows => db.Set<MonitorAccount>();
    private IQueryable<MonitorExitWatch> Exits => db.Set<MonitorExitWatch>();

    public async Task<MonitorCapture?> CaptureAsync(Guid accountId, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == accountId, ct);
        if (account is null) return null;
        var purpose = VenueCredentialPurpose.ReadToken(account.VenueId);
        var credential = await db.AccountCredentials.AsNoTracking()
            .SingleOrDefaultAsync(c => c.AccountId == accountId && c.Purpose == purpose, ct);
        var revision = credential is null ? null : CredentialAttempt.RevisionOf(credential);
        var newestFill = await db.Fills.Where(f => f.AccountId == accountId)
            .MaxAsync(f => (DateTimeOffset?)f.OccurredAtUtc, ct);
        // #184: the anchor a window read must return again; any fill at the newest time serves.
        var anchor = newestFill is null ? null : await db.Fills.Where(f => f.AccountId == accountId && f.OccurredAtUtc == newestFill)
            .OrderBy(f => f.Id).Select(f => f.SourceFillId).FirstOrDefaultAsync(ct);
        return new(account, revision, credential?.ExpiresAt, newestFill, anchor);
    }

    public async Task<IReadOnlyList<(MonitorAccount Row, string VenueId)>> SummaryAsync(IReadOnlyCollection<string> venueIds,
        DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - settings.WatchLifetime;
        var rows = await (from m in Rows.AsNoTracking()
                          join a in db.Accounts on m.AccountId equals a.Id
                          where a.TradingMode == TradingMode.Real && a.IsEnabled && a.SourceId != null && venueIds.Contains(a.VenueId) &&
                              (a.KeepExecutionHistory || ActivePlays.Any(p => p.AccountId == a.Id) ||
                               Watching.Any(x => x.Link.AccountId == a.Id && (x.Link.UpdatedAtUtc > cutoff || x.EndedAtUtc > cutoff)) ||
                               AwaitingDiscrepancies.Any(d => d.AccountId == a.Id) ||
                               // Independent of scheduling: what the persistent incident indicators read stays listed.
                               OutstandingAnnouncements.Any(d => d.AccountId == a.Id))
                          orderby m.AccountId
                          select new { Row = m, a.VenueId }).Take(200).ToListAsync(ct);
        return rows.Select(r => (r.Row, r.VenueId)).ToArray();
    }

    public Task<MonitorAccount?> FindAsync(Guid accountId, CancellationToken ct) =>
        Rows.AsNoTracking().SingleOrDefaultAsync(m => m.AccountId == accountId, ct);
    public async Task<FundingCursor?> FundingCursorAsync(Guid accountId, CancellationToken ct) =>
        await db.FundingStates.AsNoTracking().Where(s => s.AccountId == accountId)
            .Select(s => new FundingCursor(s.CoveredFromUtc, s.CoveredToUtc, s.LastAttemptFromUtc, s.LastAttemptToUtc,
                s.LastReadComplete)).SingleOrDefaultAsync(ct);
    public Task<DateTimeOffset?> VenueRetryAtAsync(string venueId, CancellationToken ct) => server.VenueRetryAtAsync(venueId, ct);
    public Task<IReadOnlyDictionary<string, DateTimeOffset>> VenueRetriesAsync(CancellationToken ct) => server.VenueRetriesAsync(ct);
    public Task DeferVenueAsync(string venueId, DateTimeOffset retryAtUtc, DateTimeOffset now, CancellationToken ct) =>
        server.DeferVenueAsync(venueId, retryAtUtc, now, ct);

    public Task<DateTimeOffset?> VenueBudgetHeldUntilAsync(string venueId, CancellationToken ct) =>
        server.VenueBudgetHeldUntilAsync(venueId, ct);
    public Task<ServerMonitorHeartbeat?> HeartbeatAsync(CancellationToken ct) => server.HeartbeatAsync(ct);

    private IQueryable<Play> ActivePlays => db.Plays.Where(p => p.TradingMode == TradingMode.Real && p.InstrumentSource == InstrumentSource.Venue && p.ContractId != null &&
        p.Origin == PlayOrigin.Planned && (p.Status == PlayStatus.Planned || p.Status == PlayStatus.Paused || p.Status == PlayStatus.Open));

    // Member initialization, not a constructor, so the projection stays translatable when it is composed further.
    private sealed class TerminalExit
    {
        public PlayOrderLink Link { get; init; } = null!;
        /// <summary>The link's order; immutable, so the watch identifies it through the link.</summary>
        public ImportedOrder Order { get; init; } = null!;
        public DateTimeOffset? EndedAtUtc { get; init; }
    }

    /// <summary>
    /// Linked orders of terminal planned venue Plays, exits and entries alike (a resting entry on a Cancelled Play is an
    /// orphan too), with the Play's end for the watch start. An Unresolved Play is terminal from its declaration (1.3a).
    /// </summary>
    private IQueryable<TerminalExit> TerminalLinks =>
        from l in db.OrderLinks
        join p in db.Plays on l.PlayId equals p.Id
        join o in db.Orders on new { l.OwnerId, l.AccountId, Id = l.ImportedOrderId } equals new { o.OwnerId, o.AccountId, o.Id }
        where l.State == OrderLinkState.Linked &&
            p.InstrumentSource == InstrumentSource.Venue && p.Origin == PlayOrigin.Planned &&
            (p.Status == PlayStatus.Closed || p.Status == PlayStatus.Cancelled || p.Status == PlayStatus.Unresolved)
        select new TerminalExit { Link = l, Order = o, EndedAtUtc = p.EndedAtUtc };

    /// <summary>
    /// Terminal Plays' linked orders whose current watch has not ended. A watch is current for the link's revision and the
    /// Play's end: a relinked order, or a Play that ended again (an Unresolved Play declared a second time), is a new watch.
    /// </summary>
    private IQueryable<TerminalExit> Watching => TerminalLinks.Where(x => !Exits.Any(e => e.LinkId == x.Link.Id &&
        e.EndedAtUtc != null && e.LinkRevisionAtUtc >= x.Link.UpdatedAtUtc && (x.EndedAtUtc == null || x.EndedAtUtc <= e.StartedAtUtc)));

    public async Task<bool> EligibleAsync(Guid accountId, DateTimeOffset now, CancellationToken ct) =>
        await KeepsHistoryAsync(accountId, ct) || await ProtectionEligibleAsync(accountId, now, ct) ||
        await AwaitsDiscrepancyAsync(accountId, keptHistory: true, ct);

    /// <summary>An enabled real venue account that keeps its execution history (Phase 2, item 6).</summary>
    private Task<bool> KeepsHistoryAsync(Guid accountId, CancellationToken ct) => db.Accounts.AnyAsync(a => a.Id == accountId &&
        a.KeepExecutionHistory && a.TradingMode == TradingMode.Real && a.IsEnabled && a.SourceId != null, ct);

    private IQueryable<HistoryBackfill> ActiveBackfills => db.HistoryBackfills.Where(b => b.State == HistoryBackfill.Queued);

    public Task<HistoryBackfill?> ActiveBackfillAsync(Guid accountId, CancellationToken ct) =>
        ActiveBackfills.AsNoTracking().SingleOrDefaultAsync(b => b.AccountId == accountId, ct);

    public Task<MonitorLease?> ClaimBackfillAsync(Guid accountId, string workerId, DateTimeOffset now, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(async () =>
        {
            var account = (await db.Accounts.FromSqlInterpolated($"""
                SELECT * FROM accounts WHERE "Id" = {accountId} AND "OwnerId" = {db.CurrentOwnerId} FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct)).SingleOrDefault();
            if (account is null) return null;
            return await MonitorLockedAsync<MonitorLease?>(account, async (account, row) =>
            {
                if (await owners.StatusAsync(db.CurrentOwnerId, ct) != JournalOwnerStatus.Active || account.TradingMode != TradingMode.Real ||
                    !account.IsEnabled || account.SourceId is null) return null;
                row.ReleaseAbandonedRefresh(now);
                // Never beside another run of this account: a check, Refresh or backfill holds it.
                if (row.ManualState != "idle") return null;
                if (await ActiveBackfills.AsNoTracking().SingleOrDefaultAsync(b => b.AccountId == account.Id, ct) is not { } backfill ||
                    backfill.NextPageAtUtc > now) return null;
                if (await server.VenueRetryAtAsync(account.VenueId, ct) > now) return null;
                // Behind protection checks: the same headroom as a read for kept history.
                if (!await ReadCapacityAsync(account.VenueId, now, ct, Math.Min(settings.ProtectionHeadroom, settings.VenueReadConcurrency - 1)))
                    return null;
                var request = Guid.CreateVersion7();
                row.Admit(request, "backfill", now, scheduled: true);
                return row.Claim(request, workerId, now, MonitorOptions.Lease)
                    ? new MonitorLease(db.CurrentOwnerId, accountId, request, row.Generation, workerId, "backfill") : null;
            }, ct);
        }, ct);

    public async Task<(DateTimeOffset At, IReadOnlyList<string> Ids)?> FillWitnessAsync(Guid accountId, DateTimeOffset atOrBefore,
        CancellationToken ct)
    {
        var at = await db.Fills.Where(f => f.AccountId == accountId && f.OccurredAtUtc <= atOrBefore)
            .MaxAsync(f => (DateTimeOffset?)f.OccurredAtUtc, ct);
        if (at is not { } known) return null;
        return (known, await db.Fills.Where(f => f.AccountId == accountId && f.OccurredAtUtc == known)
            .Select(f => f.SourceFillId).Distinct().ToListAsync(ct));
    }

    public async Task<IReadOnlyList<AccountHistoryGap>> OpenGapsAsync(Guid accountId, CancellationToken ct) =>
        await db.HistoryGaps.Where(g => g.AccountId == accountId && g.ClosedAtUtc == null).OrderBy(g => g.OpenedAtUtc).ToListAsync(ct);

    public async Task<DateTimeOffset> GapEndBoundAsync(AccountHistoryGap gap, CancellationToken ct)
    {
        // A gap from before the ledger is never widened, so it ended before it was recorded.
        if (gap.FromUtc is not { } from) return gap.OpenedAtUtc;
        var latest = await db.FillCoverage.Where(r => r.AccountId == gap.AccountId && r.GapFromUtc == from && r.GapToUtc == null)
            .MaxAsync(r => (DateTimeOffset?)r.LastObservedAtUtc, ct);
        return latest > gap.OpenedAtUtc ? latest.Value : gap.OpenedAtUtc;
    }

    public Task ReleaseBackfillAsync(MonitorLease lease, DateTimeOffset now, CancellationToken ct) => LockedAsync(lease.AccountId, (_, row) =>
    {
        // Only the run's own lease; a backfill run never moves the check schedule, state or cooldown.
        if (row.Owns(lease.Generation, lease.WorkerId, now) && row.Trigger == "backfill") row.Release();
        return Task.FromResult(true);
    }, ct);

    /// <summary>Phase 2, item 9c: Open Plays on a venue instrument, of any origin, whose account's funding the schedule reads.</summary>
    private IQueryable<Play> OpenVenuePlays => db.Plays.Where(p => p.TradingMode == TradingMode.Real && p.InstrumentSource == InstrumentSource.Venue &&
        p.Status == PlayStatus.Open);

    public Task<MonitorLease?> ClaimFundingAsync(Guid accountId, string workerId, DateTimeOffset now, CancellationToken ct) =>
        unitOfWork.ExecuteAsync(async () =>
        {
            var account = (await db.Accounts.FromSqlInterpolated($"""
                SELECT * FROM accounts WHERE "Id" = {accountId} AND "OwnerId" = {db.CurrentOwnerId} FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct)).SingleOrDefault();
            if (account is null) return null;
            return await MonitorLockedAsync<MonitorLease?>(account, async (account, row) =>
            {
                if (await owners.StatusAsync(db.CurrentOwnerId, ct) != JournalOwnerStatus.Active || account.TradingMode != TradingMode.Real ||
                    !account.IsEnabled || account.SourceId is null) return null;
                row.ReleaseAbandonedRefresh(now);
                // Never beside another run of this account, and never ahead of its own due check.
                if (row.ManualState != "idle" || row.NextRunAtUtc <= now || row.NextFundingAtUtc > now) return null;
                if (!account.KeepExecutionHistory && !await OpenVenuePlays.AnyAsync(p => p.AccountId == account.Id, ct)) return null;
                if (await server.VenueRetryAtAsync(account.VenueId, ct) > now) return null;
                // Behind protection checks: the same headroom as a read for kept history.
                if (!await ReadCapacityAsync(account.VenueId, now, ct, Math.Min(settings.ProtectionHeadroom, settings.VenueReadConcurrency - 1)))
                    return null;
                var request = Guid.CreateVersion7();
                row.Admit(request, "funding", now, scheduled: true);
                return row.Claim(request, workerId, now, MonitorOptions.Lease)
                    ? new MonitorLease(db.CurrentOwnerId, accountId, request, row.Generation, workerId, "funding") : null;
            }, ct);
        }, ct);

    public Task ReleaseFundingAsync(MonitorLease lease, DateTimeOffset now, DateTimeOffset? nextAtUtc, CancellationToken ct) =>
        LockedAsync(lease.AccountId, (_, row) =>
        {
            // Only the run's own lease; a funding run never moves the check schedule, state or cooldown.
            if (!row.Owns(lease.Generation, lease.WorkerId, now) || row.Trigger != "funding") return Task.FromResult(false);
            row.Release();
            if (nextAtUtc is { } next) row.NextFundingAtUtc = next;
            return Task.FromResult(true);
        }, ct);

    public Task<HistoryBackfill?> BackfillAsync(Guid accountId, Guid backfillId, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        return db.HistoryBackfills.SingleOrDefaultAsync(b => b.Id == backfillId && b.AccountId == accountId, ct);
    }

    public Task<AccountHistoryGap?> GapAsync(Guid accountId, Guid gapId, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        return db.HistoryGaps.SingleOrDefaultAsync(g => g.Id == gapId && g.AccountId == accountId, ct);
    }

    public Task AddAsync(HistoryBackfill backfill, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        db.HistoryBackfills.Add(backfill);
        return Task.CompletedTask;
    }

    public Task AddAsync(AccountHistoryGap gap, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        db.HistoryGaps.Add(gap);
        return Task.CompletedTask;
    }

    public async Task<bool> HasOpenGapAsync(Guid accountId, CancellationToken ct)
    {
        await unitOfWork.SaveChangesAsync(ct);
        return await db.HistoryGaps.AnyAsync(g => g.AccountId == accountId && g.ClosedAtUtc == null, ct);
    }

    public Task<bool> HasUnresolvedOmissionSinceAsync(Guid accountId, DateTimeOffset since, CancellationToken ct) =>
        db.ExecutionOmissions.AnyAsync(m => m.AccountId == accountId && m.FirstSeenAtUtc >= since && m.Kind != ExecutionOmission.Forced &&
            !db.Fills.Any(f => f.AccountId == accountId && f.SourceFillId == m.SourceId), ct);

    public async Task<bool> ProtectionEligibleAsync(Guid accountId, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - settings.WatchLifetime;
        // The watch starts at the later of the Play's end and the link change; it is live while that is after the cutoff.
        return await ActivePlays.AnyAsync(p => p.AccountId == accountId, ct) ||
            await Watching.AnyAsync(x => x.Link.AccountId == accountId && (x.Link.UpdatedAtUtc > cutoff || x.EndedAtUtc > cutoff), ct) ||
            await AwaitsDiscrepancyAsync(accountId, keptHistory: false, ct);
    }

    /// <summary>
    /// Announced records still awaiting the owner, the browser's incidents: an open record, or one announced unverifiable and
    /// not dismissed since. They keep their account in the summary after its scheduling work has ended; they never make it
    /// eligible for checks.
    /// </summary>
    private IQueryable<PlayDiscrepancy> OutstandingAnnouncements => db.Set<PlayDiscrepancy>().Where(PlayDiscrepancy.IsOutstanding);

    /// <summary>Outstanding, still verifiable discrepancy work: a (re-)confirmation or an open warning.</summary>
    private IQueryable<PlayDiscrepancy> AwaitingDiscrepancies => db.Set<PlayDiscrepancy>().Where(d => d.UnverifiableAtUtc == null &&
        (d.State == DiscrepancyLifecycle.Candidate || d.State == DiscrepancyLifecycle.Open || d.PendingFingerprint != null));

    /// <summary>
    /// Outstanding discrepancy work keeps the account checked, even after its last Play or watch ends: a (re-)confirmation
    /// in progress whatever the public state, including across interrupted sequences, or an open warning awaiting fresh
    /// clearance. An unverifiable record no longer does. Rows changed in this unit of work but not yet saved take precedence.
    /// </summary>
    /// <param name="keptHistory">
    /// Phase 2, item 6c: the kept-history check's own work, or every other kind's. Its open warning is not protection work,
    /// so it never brings back the full comparison on an account without Plays; it still keeps the account checked until it
    /// resolves, even after the opt-in is turned off.
    /// </param>
    private async Task<bool> AwaitsDiscrepancyAsync(Guid accountId, bool keptHistory, CancellationToken ct)
    {
        const string kept = MonitorDiscrepancyService.UnprotectedKind;
        var local = db.ChangeTracker.Entries<PlayDiscrepancy>()
            .Where(e => e.Entity.AccountId == accountId && e.State != EntityState.Deleted && (e.Entity.Kind == kept) == keptHistory)
            .Select(e => e.Entity).ToArray();
        if (local.Any(x => x.HasWork)) return true;
        var tracked = local.Select(x => x.Id).ToArray();
        return await AwaitingDiscrepancies.AnyAsync(d => d.AccountId == accountId && (d.Kind == kept) == keptHistory && !tracked.Contains(d.Id), ct);
    }

    public async Task<IReadOnlyList<MonitorCandidate>> DiscoveryCandidatesAsync(IReadOnlyCollection<string> venueIds,
        DateTimeOffset now, Guid? after, int limit, CancellationToken ct)
    {
        var cutoff = now - settings.WatchLifetime;
        // Keyset page: the filter applies before the limit, so every candidate is reached by a later page.
        var rows = await db.Accounts.AsNoTracking()
            .Where(a => a.TradingMode == TradingMode.Real && a.IsEnabled && a.SourceId != null && venueIds.Contains(a.VenueId) ||
                Rows.Any(m => m.AccountId == a.Id && (m.State != "idle" || m.NextRunAtUtc != null || m.ManualState != "idle")))
            .Where(a => after == null || a.Id.CompareTo(after.Value) > 0)
            .OrderBy(a => a.Id).Take(Math.Clamp(limit, 1, 1000))
            .Select(a => new
            {
                a.Id, a.VenueId,
                Monitorable = a.IsEnabled && a.SourceId != null && venueIds.Contains(a.VenueId),
                Active = a.KeepExecutionHistory && a.TradingMode == TradingMode.Real || ActivePlays.Any(p => p.AccountId == a.Id),
                Watching = Watching.Any(x => x.Link.AccountId == a.Id && (x.Link.UpdatedAtUtc > cutoff || x.EndedAtUtc > cutoff)),
                Expired = Watching.Any(x => x.Link.AccountId == a.Id && !(x.Link.UpdatedAtUtc > cutoff || x.EndedAtUtc > cutoff)),
                Awaiting = AwaitingDiscrepancies.Any(d => d.AccountId == a.Id),
                Row = Rows.FirstOrDefault(m => m.AccountId == a.Id)
            }).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToArray();
        var credentials = (await db.AccountCredentials.AsNoTracking().Where(c => ids.Contains(c.AccountId)).ToListAsync(ct))
            .ToLookup(c => c.AccountId);
        return rows.Select(r => new MonitorCandidate(r.Id, r.VenueId, r.Monitorable, r.Active || r.Watching || r.Awaiting, r.Expired,
            credentials[r.Id].Where(c => c.Purpose == VenueCredentialPurpose.ReadToken(r.VenueId)).Select(CredentialAttempt.RevisionOf).FirstOrDefault(),
            r.Row)).ToArray();
    }

    public Task<T> LockedAsync<T>(Guid accountId, Func<Account, MonitorAccount, Task<T>> action, CancellationToken ct) =>
        unitOfWork.ParticipateAsync(async () =>
        {
            var account = (await db.Accounts.FromSqlInterpolated($"""
                SELECT * FROM accounts WHERE "Id" = {accountId} AND "OwnerId" = {db.CurrentOwnerId} FOR UPDATE
                """).ToListAsync(ct)).SingleOrDefault() ?? throw new ProblemException(404, "Account not found.");
            return await MonitorLockedAsync(account, action, ct);
        }, ct);

    private async Task<T> MonitorLockedAsync<T>(Account account, Func<Account, MonitorAccount, Task<T>> action, CancellationToken ct)
    {
        await db.Entry(account).ReloadAsync(ct);
        var id = account.Id;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO monitor_accounts ("AccountId", "OwnerId", "State", "StateRevision", "ManualState", "Trigger", "Generation", "ConsecutiveFailures", "HasHistoryGap")
            VALUES ({id}, {db.CurrentOwnerId}, 'idle', 0, 'idle', 'monitor', 0, 0, false) ON CONFLICT ("AccountId") DO NOTHING
            """, ct);
        var row = (await db.Set<MonitorAccount>().FromSqlInterpolated($"""
            SELECT * FROM monitor_accounts WHERE "AccountId" = {id} AND "OwnerId" = {db.CurrentOwnerId} FOR UPDATE
            """).ToListAsync(ct)).Single();
        await db.Entry(row).ReloadAsync(ct);
        return await action(account, row);
    }

    // Owner-scoped convenience for callers that already have an owner; never hold several account/venue locks.
    public async Task<IReadOnlyList<MonitorLease>> ClaimDueAsync(string workerId, DateTimeOffset now, int limit, CancellationToken ct)
    {
        if (unitOfWork.IsActive) throw new InvalidOperationException("Due claims require independent account transactions.");
        var ids = await Rows.AsNoTracking().Where(m => (m.NextRunAtUtc <= now || m.ManualState != "idle") &&
                (m.LeaseUntilUtc == null || m.LeaseUntilUtc <= now))
            .OrderBy(m => m.NextRunAtUtc).ThenBy(m => m.AccountId).Select(m => m.AccountId)
            .Take(Math.Clamp(limit, 1, 64)).ToListAsync(ct);
        var leases = new List<MonitorLease>();
        foreach (var id in ids)
            if (await ClaimAsync(id, null, workerId, now, ct) is { } lease) leases.Add(lease);
        return leases;
    }

    public Task<MonitorLease?> ClaimAsync(Guid accountId, Guid? requestId, string workerId, DateTimeOffset now, CancellationToken ct,
        bool protectionOnly = false) =>
        unitOfWork.ExecuteAsync(async () =>
        {
            // Background claims must not wait behind an owner's credential verification or settings update.
            // API admission still uses the blocking account lock in LockedAsync.
            var account = (await db.Accounts.FromSqlInterpolated($"""
                SELECT * FROM accounts WHERE "Id" = {accountId} AND "OwnerId" = {db.CurrentOwnerId} FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct)).SingleOrDefault();
            if (account is null) return null;
            return await MonitorLockedAsync<MonitorLease?>(account, async (account, row) =>
            {
                if (await owners.StatusAsync(db.CurrentOwnerId, ct) != JournalOwnerStatus.Active ||
                    !account.IsEnabled || account.SourceId is null) return null;
                row.ReleaseAbandonedRefresh(now);
                if (row.ManualState == "running" && row.LeaseUntilUtc > now ||
                    row.ManualState == "idle" && !(row.NextRunAtUtc <= now) || MonitorAccount.Background(row.Trigger) && requestId is not null)
                    return null;
                var scheduled = requestId is null && row.ManualState == "idle";
                var headroom = 0;
                if (scheduled && !await ProtectionEligibleAsync(account.Id, now, ct))
                {
                    if (!await KeepsHistoryAsync(account.Id, ct) && !await AwaitsDiscrepancyAsync(account.Id, keptHistory: true, ct))
                    { row.NextRunAtUtc = null; return null; }
                    // Phase 2, item 6: a read only for kept history runs behind protection checks: the scheduler offers it
                    // only after them, and it leaves headroom, never all of a venue's capacity (Sol round 1).
                    if (protectionOnly) return null;
                    headroom = Math.Min(settings.ProtectionHeadroom, settings.VenueReadConcurrency - 1);
                }
                if (!await ReadCapacityAsync(account.VenueId, now, ct, headroom) || await server.VenueRetryAtAsync(account.VenueId, ct) > now)
                    return null;
                if (scheduled)
                    row.Admit(Guid.CreateVersion7(), row.ConfirmationAtUtc <= now ? "confirmation" : "monitor", now, scheduled: true);
                if (MonitorAccount.Background(row.Trigger)) return null;
                var request = requestId ?? row.RequestId;
                return request is { } pending && row.Claim(pending, workerId, now, MonitorOptions.Lease)
                    ? new MonitorLease(db.CurrentOwnerId, accountId, pending, row.Generation, workerId, row.Trigger) : null;
            }, ct);
        }, ct);

    public Task<bool> OwnerAtCapacityAsync(DateTimeOffset now, CancellationToken ct) => OwnerAtCapacityAsync(now, 0, ct);

    private async Task<bool> OwnerAtCapacityAsync(DateTimeOffset now, int reserved, CancellationToken ct) =>
        await Rows.CountAsync(m => m.ManualState == "running" && m.LeaseUntilUtc > now, ct) >= OwnerReadSlots - reserved;

    private const int OwnerReadSlots = 2;

    public async Task<bool> ReadCapacityAsync(string venueId, DateTimeOffset now, CancellationToken ct, int headroom = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(headroom);
        unitOfWork.RequireActive();
        var ownerKey = "vessel-monitor-budget:" + db.CurrentOwnerId;
        // A same-owner admission holds this key while it waits for the venue key below, so this wait is as long by design.
        await DatabaseLimits.BlockingWaitAsync(db.Database, $"SELECT pg_advisory_xact_lock(hashtextextended({ownerKey}, 0))", ct);
        var venueKey = "vessel-venue-budget:" + venueId;
        // Other admissions hold this key only until they commit; the paper scheduler only to count, never over a read.
        await DatabaseLimits.BlockingWaitAsync(db.Database, $"SELECT pg_advisory_xact_lock(hashtextextended({venueKey}, 0))", ct);
        // Count on this transaction's connection, including any lease it has just saved. No owner filter is removed.
        await unitOfWork.SaveChangesAsync(ct);
        if (await OwnerAtCapacityAsync(now, headroom > 0 ? 1 : 0, ct)) return false;
        // A paper candle read in progress holds its key exclusively and uses one slot. Shared, so admissions never wait.
        var paperKey = "vessel-venue-paper-read:" + venueId;
        var paperReading = !await db.Database.SqlQuery<bool>(
            $"""SELECT pg_try_advisory_xact_lock_shared(hashtextextended({paperKey}, 0)) AS "Value" """).SingleAsync(ct);
        return await VenueRunningAsync(venueId, now, ct) + (paperReading ? 1 : 0) < settings.VenueReadConcurrency - headroom;
    }

    public async Task<bool> VenueAtCapacityAsync(string venueId, DateTimeOffset now, CancellationToken ct) =>
        await VenueRunningAsync(venueId, now, ct) >= settings.VenueReadConcurrency;

    private Task<long> VenueRunningAsync(string venueId, DateTimeOffset now, CancellationToken ct) =>
        db.Database.SqlQuery<long>($"""
            SELECT COUNT(*) AS "Value" FROM monitor_accounts m JOIN accounts a
                ON a."Id" = m."AccountId" AND a."OwnerId" = m."OwnerId"
            WHERE a."VenueId" = {venueId} AND m."ManualState" = 'running' AND m."LeaseUntilUtc" > {now}
            """).SingleAsync(ct);

    public async Task RecordCoverageAsync(FillCoverageRecord record, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        var latest = await db.FillCoverage.Where(r => r.AccountId == record.AccountId)
            .OrderByDescending(r => r.LastObservedAtUtc).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        if (latest is not null && latest.Continues(record)) latest.Extend(record);
        else db.FillCoverage.Add(record);
        if (record.GapFromUtc is { } from)
        {
            // The same capped window seen again, from the same last known execution, widens the open gap it already found
            // (Sol round 1); each import's own record keeps its evidence.
            var known = await db.HistoryGaps.Where(g => g.AccountId == record.AccountId && g.ClosedAtUtc == null && g.FromUtc == from)
                .OrderBy(g => g.OpenedAtUtc).FirstOrDefaultAsync(ct);
            // A span already shown beyond the venue's reach is not widened; the new finding is its own gap (6b).
            if (known is not null && !known.BeyondVenueReach) known.Widen(record.GapToUtc);
            else db.HistoryGaps.Add(new AccountHistoryGap
            {
                Id = Guid.CreateVersion7(), OwnerId = record.OwnerId, AccountId = record.AccountId, FromUtc = from, ToUtc = record.GapToUtc,
                OpenedAtUtc = record.LastObservedAtUtc, OpenedByCoverageId = record.Id
            });
        }
        // Verified complete history proves every open gap covered, as only a check clears the gap flag; a Refresh's
        // complete read is recorded but closes nothing (Sol round 1). A backfill settles the gaps it proves itself (6b).
        if (record.Complete && record.Source == FillCoverageRecord.Check)
            foreach (var gap in await db.HistoryGaps.Where(g => g.AccountId == record.AccountId && g.ClosedAtUtc == null).ToListAsync(ct))
                gap.Close(record.Id, record.LastObservedAtUtc > gap.OpenedAtUtc ? record.LastObservedAtUtc : gap.OpenedAtUtc);
    }

    public Task<bool> RenewAsync(MonitorLease lease, DateTimeOffset now, CancellationToken ct) =>
        lease.OwnerId != db.CurrentOwnerId ? Task.FromResult(false) : unitOfWork.ExecuteAsync(() => LockedAsync(lease.AccountId, (_, row) =>
        {
            if (!row.Owns(lease.Generation, lease.WorkerId, now)) return Task.FromResult(false);
            row.LeaseUntilUtc = now + MonitorOptions.Lease;
            return Task.FromResult(true);
        }, ct), ct);

    public async Task UpdateWatchesAsync(Guid accountId, VenueOrderReadResult? orders, DateTimeOffset now, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        var cutoff = now - settings.WatchLifetime;
        var links = await TerminalLinks.Where(x => x.Link.AccountId == accountId).ToListAsync(ct);
        var watches = await Exits.Where(e => e.AccountId == accountId).ToDictionaryAsync(e => e.LinkId, ct);
        foreach (var exit in links)
        {
            var (link, order, ended) = (exit.Link, exit.Order, exit.EndedAtUtc);
            var started = ended > link.UpdatedAtUtc ? ended.Value : link.UpdatedAtUtc;
            if (!watches.TryGetValue(link.Id, out var watch))
            {
                watch = new() { LinkId = link.Id, OwnerId = link.OwnerId, AccountId = accountId, PlayId = link.PlayId,
                    LinkRevisionAtUtc = link.UpdatedAtUtc, StartedAtUtc = started };
                db.Add(watch);
            }
            if (watch.LinkRevisionAtUtc < link.UpdatedAtUtc || ended > watch.StartedAtUtc)
            {
                // A relinked order is a new watch with its own lifetime, and so is a Play that ended again: a later
                // declaration of an Unresolved Play starts a new window from it.
                watch.LinkRevisionAtUtc = link.UpdatedAtUtc;
                watch.StartedAtUtc = started;
                watch.EndedAtUtc = null;
                watch.Outcome = null;
            }
            if (watch.Outcome == MonitorWatchOutcomes.Unverifiable) continue;
            // Closing during this import does not make an earlier order observation fresh after closure.
            if (orders is not null && orders.ObservedAtUtc > link.UpdatedAtUtc && !(ended >= orders.ObservedAtUtc))
            {
                var current = orders.Orders.FirstOrDefault(o => o.ContractId == order.ContractId && o.OrderId == order.ExternalOrderId);
                // Reads combine order history with the current book. Only a current-book row (observed with the read)
                // establishes a resting order; a historical Open row is not evidence that it still rests.
                var resting = current is { Status: VenueOrderStatus.Open } && current.StatusAtUtc == orders.ObservedAtUtc;
                if (resting)
                {
                    watch.EndedAtUtc = null;
                    watch.Outcome = null;
                }
                else if (current?.Status is VenueOrderStatus.Filled or VenueOrderStatus.Canceled or VenueOrderStatus.Rejected)
                {
                    // The read reports this specific order's end, whether or not it covers the whole book.
                    watch.EndedAtUtc = orders.ObservedAtUtc;
                    watch.Outcome = MonitorWatchOutcomes.Terminal;
                }
                else if ((current is null || current.Status == VenueOrderStatus.Open) &&
                         orders.OpenOrdersCompleteFor(order.ContractId, order.VenueContractId))
                {
                    // Absent from a complete current book; absence proves nothing on an incomplete read. #95: only this
                    // order's contract needs to be complete.
                    watch.EndedAtUtc = orders.ObservedAtUtc;
                    watch.Outcome = MonitorWatchOutcomes.Absent;
                }
            }
            if (watch.Outcome is null && watch.StartedAtUtc <= cutoff)
            {
                watch.EndedAtUtc = now;
                watch.Outcome = MonitorWatchOutcomes.Unverifiable;
            }
        }
    }

    public async Task SaveCoverageAsync(Guid accountId, IReadOnlyList<MonitorCoverage> rows, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        if (rows.Any(x => x.AccountId != accountId || x.OwnerId != db.CurrentOwnerId))
            throw new InvalidOperationException("Coverage rows must belong to the locked account and the current owner.");
        var stored = await db.Set<MonitorCoverage>().Where(x => x.AccountId == accountId).ToDictionaryAsync(x => x.PlayId, ct);
        foreach (var row in rows)
        {
            if (!stored.Remove(row.PlayId, out var current)) { db.Add(row); continue; }
            current.ContractId = row.ContractId;
            current.State = row.State;
            current.Covered = row.Covered;
            current.Reason = row.Reason;
            current.CheckedAtUtc = row.CheckedAtUtc;
            current.Stops = row.Stops;
        }
        // Plays the check no longer evaluated (closed, cancelled or moved) keep no stale outcome.
        db.RemoveRange(stored.Values);
    }

    public async Task<IReadOnlyList<MonitorCoverage>> CoverageAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken ct)
    {
        if (accountIds.Count == 0) return [];
        var ids = accountIds.Distinct().ToArray();
        var rows = await db.Set<MonitorCoverage>().AsNoTracking()
            .Where(x => ids.Contains(x.AccountId) && db.Plays.Any(p => p.Id == x.PlayId && p.Status == PlayStatus.Open))
            .OrderBy(x => x.AccountId).ThenBy(x => x.PlayId).ToListAsync(ct);
        return rows.GroupBy(x => x.AccountId).SelectMany(x => x.Take(500)).ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, int>> UncheckedPlaysAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken ct)
    {
        if (accountIds.Count == 0) return new Dictionary<Guid, int>();
        var ids = accountIds.Distinct().ToArray();
        var coverage = db.Set<MonitorCoverage>();
        return await ActivePlays.Where(p => ids.Contains(p.AccountId) && p.Status == PlayStatus.Open && !coverage.Any(c => c.PlayId == p.Id))
            .GroupBy(p => p.AccountId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
    }

    public async Task<IReadOnlyList<MonitorWatchDto>> WatchesAsync(Guid playId, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - settings.WatchLifetime;
        var links = await TerminalLinks.AsNoTracking().Where(x => x.Link.PlayId == playId).ToListAsync(ct);
        var ids = links.Select(x => x.Link.Id).ToArray();
        var watches = await Exits.AsNoTracking().Where(e => ids.Contains(e.LinkId)).ToDictionaryAsync(e => e.LinkId, ct);
        return links.OrderBy(x => x.Order.ExternalOrderId, StringComparer.Ordinal).Select(x =>
        {
            var started = x.EndedAtUtc > x.Link.UpdatedAtUtc ? x.EndedAtUtc.Value : x.Link.UpdatedAtUtc;
            var watch = watches.GetValueOrDefault(x.Link.Id);
            if (watch is not null && (watch.LinkRevisionAtUtc < x.Link.UpdatedAtUtc || x.EndedAtUtc > watch.StartedAtUtc)) watch = null;
            var state = watch?.Outcome switch
            {
                MonitorWatchOutcomes.Unverifiable => "unverifiable",
                MonitorWatchOutcomes.Terminal or MonitorWatchOutcomes.Absent => "resolved",
                // Past its lifetime but not yet recorded by a run: still never "resolved".
                _ => started <= cutoff ? "unverifiable" : "watching"
            };
            return new MonitorWatchDto(x.Link.Id, x.Link.PlayId, x.Order.ExternalOrderId, x.Link.Role.ToString().ToLowerInvariant(), state, watch?.StartedAtUtc ?? started, watch?.EndedAtUtc);
        }).ToArray();
    }
}
