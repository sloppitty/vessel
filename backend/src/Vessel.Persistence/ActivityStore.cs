using System.Data;
using Microsoft.EntityFrameworkCore;
using Vessel.Application.Activity;
using Vessel.Application.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Common;
using Vessel.Domain.Workspace;

namespace Vessel.Persistence;

public sealed class ActivityStore(VesselDbContext db) : IActivityStore
{
    public async Task<ActivityFacts> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct, IReadOnlySet<Guid>? accountIds = null)
    {
        tradingMode = TradingModes.Validate(tradingMode);
        if (accountIds is { Count: 0 }) return new([], [], [], new Dictionary<Guid, Guid>());
        // A shared aggregate reader supplies its own repeatable-read snapshot.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var observed = await ObservationsAsync(db, accountId, tradingMode, ct, accountIds);
        var accounts = observed.Accounts;
        var ids = accounts.Select(a => a.Id).ToArray();
        if (tradingMode == TradingMode.Paper)
        {
            var plays = await db.Plays.Where(p => p.TradingMode == tradingMode && ids.Contains(p.AccountId))
                .AsNoTracking().ToListAsync(ct);
            var paper = await SizingStore.PaperFactsAsync(db, plays, ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return new(accounts, [], [], new Dictionary<Guid, Guid>()) { PaperPlays = paper };
        }
        var fills = await db.Fills.Where(f => ids.Contains(f.AccountId)).AsNoTracking().ToListAsync(ct);
        var funding = await db.FundingPayments.Where(p => ids.Contains(p.AccountId)).AsNoTracking().ToListAsync(ct);
        var leverage = await db.LeverageObservations.Where(o => ids.Contains(o.AccountId)).AsNoTracking().ToListAsync(ct);
        Share(fills, funding, leverage);
        // Phase 2, item 7b: what imports left out, so Activity never anchors or walks across it.
        var omissions = await OmissionsAsync(db, ids, ct);
        var (forced, forcedCounts) = await ForcedAsync(db, ids, ct);
        // Phase 2, item 9b: the revision these facts belong to, read in their snapshot, so a later read can be fenced to it.
        var revision = await RevisionAsync(db, db.CurrentOwnerId, ct);
        var playIds = await PlayIdsAsync(ids, fills, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new(accounts, fills, observed.Snapshots, playIds)
        {
            FundingPayments = funding, FundingStates = observed.FundingStates, LeverageObservations = leverage, Omissions = omissions,
            ForcedEvents = forced, ForcedEventCounts = forcedCounts, Revision = revision
        };
    }

    public async Task<ActivityFacts> ReadContractAsync(Guid accountId, string contractId, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var observed = await ObservationsAsync(db, accountId, TradingMode.Real, ct);
        var ids = observed.Accounts.Select(a => a.Id).ToArray();
        // The markets the account's facts pair. This scans every retained fill, funding payment and leverage observation of
        // the account (only their two market columns, not the facts) and returns a few distinct pairs.
        var pairs = (await db.Fills.Where(f => ids.Contains(f.AccountId)).Select(f => new { f.ContractId, f.VenueContractId }).Distinct().ToListAsync(ct))
            .Select(p => (p.ContractId, p.VenueContractId))
            .Concat((await db.FundingPayments.Where(p => ids.Contains(p.AccountId)).Select(p => new { p.ContractId, p.VenueContractId })
                .Distinct().ToListAsync(ct)).Select(p => (p.ContractId, p.VenueContractId)))
            .Concat((await db.LeverageObservations.Where(o => ids.Contains(o.AccountId)).Select(o => new { o.ContractId, o.VenueContractId })
                .Distinct().ToListAsync(ct)).Select(o => (o.ContractId, o.VenueContractId)))
            .Concat(observed.Snapshots.SelectMany(s => s.Positions).Select(p => (p.ContractId, p.VenueContractId)));
        var (contractSet, nativeSet) = ActivitySlice.Component(pairs, contractId);
        var contracts = contractSet.ToArray();
        var natives = nativeSet.ToArray();
        var fills = await db.Fills.Where(f => ids.Contains(f.AccountId) &&
            (contracts.Contains(f.ContractId) || f.VenueContractId != null && natives.Contains(f.VenueContractId))).AsNoTracking().ToListAsync(ct);
        var funding = await db.FundingPayments.Where(p => ids.Contains(p.AccountId) &&
            (contracts.Contains(p.ContractId) || p.VenueContractId != null && natives.Contains(p.VenueContractId))).AsNoTracking().ToListAsync(ct);
        var leverage = await db.LeverageObservations.Where(o => ids.Contains(o.AccountId) &&
            (contracts.Contains(o.ContractId) || o.VenueContractId != null && natives.Contains(o.VenueContractId))).AsNoTracking().ToListAsync(ct);
        var omissions = await OmissionsAsync(db, ids, ct);
        var revision = await RevisionAsync(db, db.CurrentOwnerId, ct);
        var playIds = await PlayIdsAsync(ids, fills, ct);
        if (transaction is not null) await transaction.CommitAsync(ct);
        return new(observed.Accounts, fills, observed.Snapshots, playIds)
        {
            FundingPayments = funding, FundingStates = observed.FundingStates, LeverageObservations = leverage, Omissions = omissions,
            Revision = revision
        };
    }

    // A fill belongs to the linked order (of a real Play) with its account, contract and external ID.
    private async Task<Dictionary<Guid, Guid>> PlayIdsAsync(Guid[] ids, List<ImportedFill> fills, CancellationToken ct)
    {
        var links = await db.LinkedOrders(db.OrderLinks.Where(l => ids.Contains(l.AccountId) && l.State == OrderLinkState.Linked &&
            db.Plays.Any(p => p.Id == l.PlayId && p.TradingMode == TradingMode.Real)))
            .Select(x => new { x.Order.AccountId, x.Order.ContractId, x.Order.ExternalOrderId, x.Link.PlayId }).AsNoTracking().ToListAsync(ct);
        var byOrder = links.ToDictionary(l => new OrderKey(l.AccountId, l.ContractId, l.ExternalOrderId), l => l.PlayId);
        return fills.Where(f => byOrder.ContainsKey(OrderKey.Of(f))).ToDictionary(f => f.Id, f => byOrder[OrderKey.Of(f)]);
    }

    /// <summary>
    /// Only the forced events Activity shows are read; the rest are counted in SQL when there are more (Sol round 1 on 7b).
    /// The counts are null when every retained one was read.
    /// </summary>
    internal static async Task<(List<ForcedEvent> Rows, Dictionary<Guid, int>? Counts)> ForcedAsync(VesselDbContext db, Guid[] ids,
        CancellationToken ct)
    {
        var forced = await db.ForcedEvents.Where(e => ids.Contains(e.AccountId)).OrderByDescending(e => e.OccurredAtUtc).ThenBy(e => e.Id)
            .Take(ActivityService.MaxForcedEventRows + 1).AsNoTracking().ToListAsync(ct);
        Dictionary<Guid, int>? forcedCounts = null;
        if (forced.Count > ActivityService.MaxForcedEventRows)
        {
            forced.RemoveAt(forced.Count - 1);
            forcedCounts = await db.ForcedEvents.Where(e => ids.Contains(e.AccountId)).GroupBy(e => e.AccountId)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        }
        return (forced, forcedCounts);
    }

    /// <summary>
    /// Issue #107: the cached facts hold one copy of each low-cardinality string (markets, sides, venue wording, fee tokens
    /// and bases) instead of one per row; <see cref="ActivitySummaryCache"/> charges these once. Values are unchanged.
    /// </summary>
    internal static void Share(List<ImportedFill> fills, List<FundingPayment> funding, List<LeverageObservation> leverage)
    {
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        string? One(string? text) => text is null ? null : pool.TryGetValue(text, out var shared) ? shared : pool[text] = text;
        foreach (var f in fills)
        {
            f.ContractId = One(f.ContractId)!; f.VenueContractId = One(f.VenueContractId); f.Side = One(f.Side)!;
            f.Direction = One(f.Direction)!; f.PositionEffect = One(f.PositionEffect)!; f.FeeToken = One(f.FeeToken)!;
            f.FeeBasis = One(f.FeeBasis)!; f.PnlBasis = One(f.PnlBasis)!;
        }
        foreach (var p in funding) { p.ContractId = One(p.ContractId)!; p.VenueContractId = One(p.VenueContractId); p.Asset = One(p.Asset)!; }
        foreach (var o in leverage) { o.ContractId = One(o.ContractId)!; o.VenueContractId = One(o.VenueContractId); }
    }

    /// <summary>
    /// Issue #107: the scoped enabled accounts with their latest snapshots and funding coverage, as <see cref="ReadAsync(Guid?, TradingMode, CancellationToken, IReadOnlySet{Guid}?)"/>
    /// reads them; a missing or foreign account is 404. Paper accounts have no snapshots or funding here.
    /// </summary>
    internal static async Task<ActivityObservations> ObservationsAsync(VesselDbContext db, Guid? accountId, TradingMode tradingMode,
        CancellationToken ct, IReadOnlySet<Guid>? accountIds = null)
    {
        if (accountIds is { Count: 0 }) return new([], [], []);
        if (accountId is { } id && !await db.Accounts.AnyAsync(a => a.Id == id && a.TradingMode == tradingMode, ct))
            throw new ProblemException(404, "Account not found.");
        var query = db.Accounts.Where(a => a.TradingMode == tradingMode && a.IsEnabled && (accountId == null || a.Id == accountId));
        if (accountIds is not null)
        {
            var selectedIds = accountIds.ToArray();
            query = query.Where(a => selectedIds.Contains(a.Id));
        }
        var accounts = await query.AsNoTracking().ToListAsync(ct);
        if (tradingMode == TradingMode.Paper) return new(accounts, [], []);
        var ids = accounts.Select(a => a.Id).ToArray();
        var snapshots = await db.Snapshots.Where(s => ids.Contains(s.AccountId)).Include(s => s.Positions).AsNoTracking().ToListAsync(ct);
        var fundingStates = await db.FundingStates.Where(s => ids.Contains(s.AccountId)).AsNoTracking().ToListAsync(ct);
        return new(accounts, snapshots, fundingStates);
    }

    /// <summary>
    /// Issue #107: the owner's facts revision and execution revision, read together (0 before any fact). Equal execution
    /// revisions mean equal retained history, account scope and links; only observations can differ between them.
    /// </summary>
    internal static Task<ActivityRevisions> RevisionsAsync(VesselDbContext db, Guid ownerId, CancellationToken ct) =>
        db.Database.SqlQuery<ActivityRevisions>($"""
            SELECT COALESCE(r.revision, 0) AS "Revision", COALESCE(r.execution_revision, 0) AS "ExecutionRevision"
            FROM (SELECT 1) one LEFT JOIN activity_facts_revisions r ON r.owner_id = {ownerId}
            """).SingleAsync(ct);

    /// <summary>
    /// The owner's Activity facts revision (0 before any fact): the cached aggregate's key, and since Phase 2, item 9b the
    /// fence between the aggregate and the funding evidence read.
    /// </summary>
    internal static Task<long> RevisionAsync(VesselDbContext db, Guid ownerId, CancellationToken ct) => db.Database.SqlQuery<long>($"""
        SELECT COALESCE((SELECT revision FROM activity_facts_revisions WHERE owner_id = {ownerId}), 0) AS "Value"
        """).SingleAsync(ct);

    /// <summary>
    /// Phase 2, item 7b: every omission marker of these accounts, with only the columns the walk reads (time or window and
    /// market). Activity and the retrospective preview share this read, so both aggregate the same gaps.
    /// </summary>
    internal static Task<List<ActivityOmission>> OmissionsAsync(VesselDbContext db, Guid[] accountIds, CancellationToken ct) =>
        db.ExecutionOmissions.Where(m => accountIds.Contains(m.AccountId))
            .Select(m => new ActivityOmission(m.Id, m.AccountId, m.ContractId, m.VenueContractId, m.OccurredAtUtc, m.UncertainFromUtc, m.UncertainToUtc))
            .ToListAsync(ct);

    public async Task<IReadOnlyDictionary<Guid, string>> PlayTitlesAsync(IReadOnlyCollection<Guid> playIds, CancellationToken ct)
    {
        if (playIds.Count == 0) return new Dictionary<Guid, string>();
        var ids = playIds.ToArray();
        // The owner filter leaves other owners' Plays out. Only the two columns are read, never plans, drawings or reviews.
        return await db.Plays.Where(p => ids.Contains(p.Id)).Select(p => new { p.Id, p.Title })
            .ToDictionaryAsync(p => p.Id, p => p.Title, ct);
    }
}

internal sealed class ActivityRevisions
{
    public long Revision { get; set; }
    public long ExecutionRevision { get; set; }
}
