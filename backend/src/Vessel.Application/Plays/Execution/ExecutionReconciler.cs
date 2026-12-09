using Vessel.Application.Common;
using Vessel.Application.Venues;
using Vessel.Application.Monitoring;
using Vessel.Domain.Accounts;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using static Vessel.Application.Plays.Execution.PlaySettlement;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The monitor's import side (<see cref="IMonitorImporter"/>): retains observed venue orders, links them to Play levels
/// (automatically when unambiguous, otherwise as suggestions for the owner) and moves Plays between Planned, Open and Closed
/// from linked fills. Read-only at the venue.
/// </summary>
public sealed class ExecutionReconciler(IPlayStore plays, IPlayExecutionStore store, IVenueRegistry venues, TimeProvider time) : IMonitorImporter
{
    /// <summary>Retain an already-read order observation inside the caller's fenced account transaction. No linking or network reads.</summary>
    public Task RetainAsync(Account account, VenueOrderReadResult orders, CancellationToken ct) =>
        store.WithAccountLockAsync(account.Id, async () =>
        {
            account.RequireReal("Paper accounts cannot import actual orders.");
            await store.UpsertOrdersAsync(account, orders.Orders, orders.ObservedAtUtc, ct);
            return true;
        }, ct);

    /// <summary>Reuse execution matching and integrity checks with imported facts, without another venue/catalogue read.</summary>
    public Task ReconcileImportedAsync(Account account, VenueOrderReadResult orders,
        IReadOnlyList<VenueInstrument> instruments, CancellationToken ct) =>
        store.WithAccountLockAsync(account.Id, async () =>
        {
            account.RequireReal("Paper accounts cannot reconcile actual orders.");
            // A tick-size venue's tick, or a significant-figure venue's decimal cap (Phase 2, item 14b, F-11).
            var tickVenue = venues.Descriptor(account.VenueId)?.PriceRule == PriceRules.TickSize;
            var ticks = instruments.Select(i => (i.ContractId, Step: tickVenue ? i.PriceStep : PriceRules.DecimalStep(i.MaxPriceDecimals)))
                .Where(i => i.Step is > 0).GroupBy(i => i.ContractId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Step!.Value, StringComparer.Ordinal);
            await ReconcileAsync(account, orders, ticks, ct);
            return true;
        }, ct);

    Task IMonitorImporter.ReconcileAsync(Account account, VenueOrderReadResult orders,
        IReadOnlyList<VenueInstrument> instruments, CancellationToken ct) =>
        ReconcileImportedAsync(account, orders, instruments, ct);

    private async Task ReconcileAsync(Account account, VenueOrderReadResult read, IReadOnlyDictionary<string, decimal> ticks, CancellationToken ct)
    {
        // Unresolved Plays settle from their existing linked orders but never take new links or suggestions.
        var active = (await store.ActivePlaysAsync(account.Id, ct, settling: true))
            .Where(p => p.InstrumentSource == InstrumentSource.Venue && p.ContractId is not null).ToList();
        if (active.Count == 0) return;
        var since = active.GroupBy(p => p.ContractId!).ToDictionary(g => g.Key, g => g.Min(p => p.CreatedAtUtc), StringComparer.Ordinal);
        await store.UpsertOrdersAsync(account, read.Orders.Where(o => o.Status != VenueOrderStatus.Rejected &&
            since.TryGetValue(o.ContractId, out var from) && o.PlacedAtUtc >= from).ToList(), read.ObservedAtUtc, ct);

        // An entry fill opens a play, which can make its exit orders matchable, so repeat while statuses move.
        for (var pass = 0; pass < 3; pass++)
        {
            var before = active.Select(p => p.Status).ToList();
            await MatchAsync(account, active.Where(ExecutionMatcher.IsActive).ToList(), ticks, ct);
            await ApplyTransitionsAsync(plays, store, time, account.Id, active, ct);
            await store.SaveAsync(ct);
            if (before.SequenceEqual(active.Select(p => p.Status))) break;
        }
    }

    private async Task MatchAsync(Account account, List<Play> active, IReadOnlyDictionary<string, decimal> ticks, CancellationToken ct)
    {
        // An order can only be a candidate of an active venue Play on its contract placed at or after the Play was created
        // (ExecutionMatcher.Candidates), so other orders are not read. The matcher still applies each Play's own rule.
        var since = active.Where(p => p.InstrumentSource == InstrumentSource.Venue && p.ContractId is not null)
            .GroupBy(p => p.ContractId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(p => p.CreatedAtUtc), StringComparer.Ordinal);
        var orders = await store.OrdersAsync(account.Id, new HashSet<Guid>(), since, ct);
        var candidateIds = orders.Select(o => o.Id).ToHashSet();
        var activeIds = active.Select(p => p.Id).ToHashSet();
        // Links on the candidate orders for any Play (one linked to a closed Play still counts as linked), plus the active Plays' own.
        var links = await store.LinksAsync(account.Id, candidateIds, activeIds, ct);
        // A linked entry may predate its Play; its retained order's fills still date the first entry fill.
        var earlier = links.Where(l => activeIds.Contains(l.PlayId) && l.State == OrderLinkState.Linked && l.Role == OrderLinkRole.Entry &&
            !candidateIds.Contains(l.ImportedOrderId)).Select(l => l.ImportedOrderId).ToHashSet();
        var retained = earlier.Count == 0 ? [] : await store.OrdersAsync(account.Id, earlier, NoContracts, ct);
        var known = orders.Concat(retained).ToList();
        var fills = FillsByOrder(known, await store.FillsAsync(account.Id, known.Select(OrderKey.Of).ToList(), ct));
        var candidatesPlays = active.Select(p => (Play: p, Plan: PlayDocuments.Read(p.Plan))).ToList();
        // The matcher's rules are unchanged; its input, the first entry fill, follows the allocation read rule (Phase 2,
        // item 11), so a flip's entry line opens a Play for its later exits as a linked entry fill does.
        var entryLinks = links.Where(l => activeIds.Contains(l.PlayId) && l.State == OrderLinkState.Linked && l.Role == OrderLinkRole.Entry).ToList();
        var allocations = await store.AllocationsAsync(account.Id, activeIds, LinkedFillIds(entryLinks, fills), ct);
        var firstEntryFill = candidatesPlays.ToDictionary(p => p.Play.Id, p => FirstEntryFill(
            PlayFills(p.Play.Id, entryLinks.Where(l => l.PlayId == p.Play.Id), fills, allocations), ExecutionIntegrity.EntrySide(p.Plan)));
        var index = new LinkIndex(links);
        var now = time.GetUtcNow();
        foreach (var order in orders.OrderBy(o => o.PlacedAtUtc))
        {
            if (order.Status == "rejected") continue;
            if (index.IsLinked(order.Id)) continue;
            // A cancelled order that never filled cannot affect a play.
            if (order.Status == "canceled" && !fills[order.Id].Any()) continue;
            var closes = fills[order.Id].Any(f => ExecutionFacts.Closes(f.PositionEffect));
            var candidates = ExecutionMatcher.Candidates(order, candidatesPlays,
                (play, key) => index.IsDismissed(play.Id, order.Id, key),
                closes, play => firstEntryFill.GetValueOrDefault(play.Id),
                ticks.TryGetValue(order.ContractId, out var tick) ? tick : null, fills[order.Id].ToList());
            if (candidates.Count == 1)
            {
                var (play, level) = (candidates[0].Play, candidates[0].Level);
                var existing = index.Existing(play.Id, order.Id, level.Key);
                if (existing is not null)
                {
                    existing.LinkAutomatically(now);
                    index.MarkLinked(existing);
                }
                else
                {
                    var link = new PlayOrderLink(play, order, level.Role, level.EntryId, level.LevelId, OrderLinkState.Linked, OrderLinkSource.Automatic, now);
                    store.Add(link);
                    index.Add(link);
                }
                continue;
            }
            foreach (var candidate in candidates)
            {
                if (index.Existing(candidate.Play.Id, order.Id, candidate.Level.Key) is not null) continue;
                var link = new PlayOrderLink(candidate.Play, order, candidate.Level.Role, candidate.Level.EntryId, candidate.Level.LevelId,
                    OrderLinkState.Suggested, OrderLinkSource.Automatic, now);
                store.Add(link);
                index.Add(link);
            }
        }
        await store.SaveAsync(ct);
    }

    /// <summary>
    /// Hash lookups over the loaded links, kept in step as links are added or become linked. Rows are not unique per
    /// (Play, order, level): <see cref="Existing"/> is the first in load order, and a level is dismissed if any of its rows is.
    /// </summary>
    private sealed class LinkIndex
    {
        private readonly HashSet<Guid> linked = [];
        private readonly Dictionary<(Guid PlayId, Guid ImportedOrderId, string LevelKey), PlayOrderLink> first = [];
        private readonly HashSet<(Guid PlayId, Guid ImportedOrderId, string LevelKey)> dismissed = [];
        private readonly HashSet<(Guid PlayId, Guid ImportedOrderId)> rejected = [];

        public LinkIndex(IEnumerable<PlayOrderLink> links)
        {
            foreach (var link in links) Add(link);
        }

        public void Add(PlayOrderLink link)
        {
            var key = (link.PlayId, link.ImportedOrderId, link.LevelKey);
            first.TryAdd(key, link);
            if (link.State == OrderLinkState.Linked) linked.Add(link.ImportedOrderId);
            if (link.State == OrderLinkState.Dismissed) dismissed.Add(key);
            if (link.State == OrderLinkState.Rejected) rejected.Add((link.PlayId, link.ImportedOrderId));
        }

        public void MarkLinked(PlayOrderLink link) => linked.Add(link.ImportedOrderId);
        public bool IsLinked(Guid orderId) => linked.Contains(orderId);
        /// <summary>Declined for that level, or rejected for the whole Play.</summary>
        public bool IsDismissed(Guid playId, Guid orderId, string levelKey) =>
            dismissed.Contains((playId, orderId, levelKey)) || rejected.Contains((playId, orderId));
        public PlayOrderLink? Existing(Guid playId, Guid orderId, string levelKey) => first.GetValueOrDefault((playId, orderId, levelKey));
    }
}
