using Microsoft.EntityFrameworkCore;
using Vessel.Application.Common;
using Vessel.Application.Events;
using Vessel.Application.Plays.Execution;
using Vessel.Domain.Accounts;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Persistence.Events;

public sealed partial class VesselEventStore
{
    /// <summary>
    /// Drafts for this unit's captured mutations in causal order: link changes, then the fills they claim, then the status
    /// changes those facts caused. The store reads the facts and claims fill identities; <see cref="VesselEventDrafter"/>
    /// decides every event.
    /// </summary>
    private async Task<List<VesselEventDraft>> CaptureMutationsAsync(CancellationToken ct)
    {
        var drafts = new List<VesselEventDraft>();
        var context = new VesselEventDraftContext(runId, trigger, DateTimeOffset.UtcNow, settings.Value.Timeliness);
        // Cached for this capture only; tracked entities already resolve to one instance per key.
        var lookups = new CaptureLookups(db);
        var linkIds = mutations.Links.Select(l => l.LinkId).Distinct().ToList();
        var finalStates = linkIds.Count == 0 ? [] : await db.OrderLinks.Where(l => linkIds.Contains(l.Id))
            .Select(l => new { l.Id, l.State }).ToDictionaryAsync(l => l.Id, l => l.State, ct);
        // A link's order is immutable and always retained; payloads keep its external ID.
        var linkOrderIds = mutations.LinkOrders.Select(x => x.ImportedOrderId).Distinct().ToArray();
        var linkOrders = linkOrderIds.Length == 0 ? [] : await db.Orders.Where(o => linkOrderIds.Contains(o.Id))
            .AsNoTracking().ToDictionaryAsync(o => o.Id, ct);
        foreach (var link in mutations.Links)
        {
            var order = linkOrders.GetValueOrDefault(link.ImportedOrderId)
                ?? throw new InvalidOperationException("Captured link order not found.");
            var account = await lookups.AccountAsync(link.AccountId, ct);
            var play = await lookups.PlayAsync(link.PlayId, ct)
                ?? throw new InvalidOperationException("Captured link Play not found.");
            OrderLinkState? finalState = finalStates.TryGetValue(link.LinkId, out var state) ? state : null;
            drafts.Add(VesselEventDrafter.LinkChanged(link, order, account.VenueId, play.ContractId, finalState, context));
        }
        drafts.AddRange(await CaptureFillsAsync(lookups, linkOrders, context, ct));
        drafts.AddRange(await CaptureStatusChangesAsync(lookups, context, ct));
        return drafts;
    }

    /// <summary>
    /// The status-change drafts, in the order the changes happened (<see cref="VesselEventDrafter.StatusChangeOrder"/>),
    /// never the change tracker's. The facts behind them are read once for the unit: one ledger read
    /// (<see cref="PlayLedgerReader"/>) for every Play whose change needs its fills, and one read of manual executions.
    /// </summary>
    private async Task<List<VesselEventDraft>> CaptureStatusChangesAsync(CaptureLookups lookups, VesselEventDraftContext context,
        CancellationToken ct)
    {
        var changes = new List<(PlayStatusChange Change, Play Play)>();
        foreach (var change in VesselEventDrafter.StatusChangeOrder(mutations.StatusChanges))
            if (await lookups.PlayAsync(change.PlayId, ct) is { } play && VesselEventDrafter.Drafts(play))
                changes.Add((change, play));
        if (changes.Count == 0) return [];
        var ledgerPlays = changes.Where(x => VesselEventDrafter.NeedsLedger(x.Play, x.Change)).Select(x => x.Play.Id).Distinct().ToList();
        var ledgers = ledgerPlays.Count == 0 ? []
            : PlayLedgerBuilder.Build(ledgerPlays, await PlayLedgerReader.ReadAsync(db, ledgerPlays, ct));
        var manualPlays = changes.Where(x => VesselEventDrafter.NeedsManualExecutions(x.Play, x.Change)).Select(x => x.Play.Id).Distinct().ToList();
        var manual = manualPlays.Count == 0 ? Enumerable.Empty<ManualExecution>().ToLookup(r => r.PlayId)
            : (await db.ManualExecutions.Where(r => manualPlays.Contains(r.PlayId)).ToListAsync(ct)).ToLookup(r => r.PlayId);
        var drafts = new List<VesselEventDraft>();
        foreach (var (change, play) in changes)
        {
            var account = await lookups.AccountAsync(play.AccountId, ct);
            drafts.Add(VesselEventDrafter.StatusChanged(play, change, account.VenueId, ledgers.GetValueOrDefault(play.Id),
                manual[play.Id].ToList(), context));
        }
        return drafts;
    }

    /// <summary>
    /// One draft per affected order with newly claimed fills, ordered by (account, order). Set-based: one baseline
    /// read, one linked-order read, one fill read and one identity claim for the unit, so an unlinked order costs no
    /// round trip. Claims cover exactly what per-order capture claimed (baselined accounts, linked orders, fills on
    /// the Play's contract), including historical, pre-baseline and contradictory fills whose events are suppressed.
    /// </summary>
    private async Task<List<VesselEventDraft>> CaptureFillsAsync(CaptureLookups lookups, IReadOnlyDictionary<Guid, ImportedOrder> linkOrders,
        VesselEventDraftContext context, CancellationToken ct)
    {
        var drafts = new List<VesselEventDraft>();
        // Orders are identified by account, contract and external ID; a changed link contributes its order's identity.
        var affected = VesselEventDrafter.AffectedOrders(
            mutations.FillOrders.Select(x => new OrderKey(x.AccountId, x.ContractId, x.ExternalOrderId)),
            mutations.LinkOrders.Select(x => linkOrders.GetValueOrDefault(x.ImportedOrderId)).OfType<ImportedOrder>());
        if (affected.Count == 0) return drafts;
        var baselines = new Dictionary<Guid, DateTimeOffset>();
        await using (var command = VesselEventSql.TransactionCommand(db, """
            SELECT account_id, started_at FROM event_baselines WHERE owner_id=@owner AND account_id = ANY(@accounts)
            """, ("owner", db.CurrentOwnerId), ("accounts", affected.Select(x => x.AccountId).Distinct().ToArray())))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                baselines[reader.GetGuid(0)] = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc));
        affected.RemoveAll(x => !baselines.ContainsKey(x.AccountId));
        if (affected.Count == 0) return drafts;

        var accountIds = affected.Select(x => x.AccountId).Distinct().ToArray();
        var externalIds = affected.Select(x => x.ExternalOrderId).Distinct(StringComparer.Ordinal).ToArray();
        var wanted = affected.ToHashSet();
        // The candidate read may over-fetch across accounts and contracts; the OrderKey rule keeps the wanted orders.
        var retained = (await db.Orders.Where(o => accountIds.Contains(o.AccountId) && externalIds.Contains(o.ExternalOrderId))
                .ToListAsync(ct)).Where(o => wanted.Contains(OrderKey.Of(o))).ToDictionary(OrderKey.Of);
        var retainedIds = retained.Values.Select(o => o.Id).ToArray();
        // A linked link is unique per (owner, order).
        var links = retainedIds.Length == 0 ? [] : (await db.OrderLinks.Where(l => retainedIds.Contains(l.ImportedOrderId) &&
                l.State == OrderLinkState.Linked).ToListAsync(ct))
            .GroupBy(l => l.ImportedOrderId).ToDictionary(g => g.Key, g => g.Single());
        var linked = affected.Where(x => retained.TryGetValue(x, out var order) && links.ContainsKey(order.Id)).ToList();
        if (linked.Count == 0) return drafts;

        await lookups.LoadPlaysAsync(linked.Select(x => links[retained[x].Id].PlayId), ct);
        var linkedAccounts = linked.Select(x => x.AccountId).Distinct().ToArray();
        var linkedOrders = linked.Select(x => x.ExternalOrderId).Distinct(StringComparer.Ordinal).ToArray();
        // Within each order the database order is the per-order read's (occurred, source fill id) order.
        var candidates = await db.Fills.Where(f => linkedAccounts.Contains(f.AccountId) && linkedOrders.Contains(f.ExternalOrderId))
            .OrderBy(f => f.AccountId).ThenBy(f => f.ExternalOrderId).ThenBy(f => f.OccurredAtUtc).ThenBy(f => f.SourceFillId)
            .ToListAsync(ct);
        var byOrder = candidates.GroupBy(OrderKey.Of).ToDictionary(g => g.Key, g => g.ToList());
        var orders = new List<LinkedOrderFills>();
        foreach (var key in linked)
        {
            var order = retained[key];
            var link = links[order.Id];
            var play = await lookups.PlayAsync(link.PlayId, ct)
                ?? throw new InvalidOperationException("Linked Play not found.");
            var fills = byOrder.TryGetValue(key, out var rows) ? rows.Where(f => f.ContractId == play.ContractId).ToList() : [];
            if (fills.Count != 0) orders.Add(new(link, order, play, fills));
        }
        if (orders.Count == 0) return drafts;

        var claimed = await ClaimFillsAsync(orders.SelectMany(o => o.Fills), ct);
        var emitting = orders.Select(o => (Order: o, Announced: VesselEventDrafter.AnnouncedFills(o, claimed, baselines[o.Link.AccountId])))
            .Where(x => x.Announced.Count != 0).ToList();
        foreach (var (order, announced) in emitting)
        {
            var account = await lookups.AccountAsync(order.Link.AccountId, ct);
            drafts.Add(VesselEventDrafter.Filled(order, announced, account.VenueId, context));
        }
        return drafts;
    }

    /// <summary>
    /// Claims every fill identity in one statement, in sequence order, and returns the fills it newly claimed.
    /// RETURNING is unordered, so rows map back by identity; a repeated identity counts only at its first position,
    /// as the sequential claims did. Issue #207: a claim is the stored fill's own identity, the trade ID on the
    /// venue-native market within the account (<see cref="FillIdentity"/>), so one RISEx trade ID on two markets that
    /// share a contract name is two claims, as it is two fills.
    /// </summary>
    private async Task<HashSet<ImportedFill>> ClaimFillsAsync(IEnumerable<ImportedFill> sequence, CancellationToken ct)
    {
        var first = new Dictionary<(Guid Account, string Native, string Fill), ImportedFill>();
        var keys = new List<(Guid Account, string Native, string Fill)>();
        foreach (var fill in sequence)
        {
            var key = (fill.AccountId, FillIdentity.NativeContract(fill.ContractId, fill.VenueContractId), fill.SourceFillId);
            if (first.TryAdd(key, fill)) keys.Add(key);
        }
        var claimed = new HashSet<ImportedFill>(ReferenceEqualityComparer.Instance);
        if (keys.Count == 0) return claimed;
        await using var command = VesselEventSql.TransactionCommand(db, """
            INSERT INTO event_fills(owner_id,account_id,native_contract_id,source_fill_id)
            SELECT @owner, t.account_id, t.native_contract_id, t.source_fill_id
            FROM unnest(@accounts, @natives, @fills) WITH ORDINALITY AS t(account_id, native_contract_id, source_fill_id, position)
            ORDER BY t.position
            ON CONFLICT DO NOTHING RETURNING account_id, native_contract_id, source_fill_id
            """, ("owner", db.CurrentOwnerId), ("accounts", keys.Select(k => k.Account).ToArray()),
            ("natives", keys.Select(k => k.Native).ToArray()), ("fills", keys.Select(k => k.Fill).ToArray()));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            claimed.Add(first[(reader.GetGuid(0), reader.GetString(1), reader.GetString(2))]);
        return claimed;
    }

    /// <summary>Account and Play reads shared by one capture; a missing Play stays missing.</summary>
    private sealed class CaptureLookups(VesselDbContext db)
    {
        private readonly Dictionary<Guid, Account> accounts = [];
        private readonly Dictionary<Guid, Play?> plays = [];

        public async Task<Account> AccountAsync(Guid id, CancellationToken ct)
        {
            if (!accounts.TryGetValue(id, out var account))
                accounts[id] = account = await db.Accounts.SingleAsync(a => a.Id == id, ct);
            return account;
        }

        public async Task<Play?> PlayAsync(Guid id, CancellationToken ct)
        {
            if (!plays.TryGetValue(id, out var play))
                plays[id] = play = await db.Plays.SingleOrDefaultAsync(p => p.Id == id, ct);
            return play;
        }

        public async Task LoadPlaysAsync(IEnumerable<Guid> ids, CancellationToken ct)
        {
            var missing = ids.Where(id => !plays.ContainsKey(id)).Distinct().ToArray();
            if (missing.Length == 0) return;
            var found = await db.Plays.Where(p => missing.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
            foreach (var id in missing) plays[id] = found.GetValueOrDefault(id);
        }
    }
}
