using Vessel.Application.Common;
using Vessel.Application.Sizing;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The linked fills that count for a Play, with the reasons they cannot settle it yet. <see cref="All"/> keeps every
/// linked fill and <see cref="Incomplete"/> the orders known to be missing executions, as sizing and Review read them.
/// </summary>
internal sealed record Settlement(string EntrySide, List<LinkedFill> Counted, List<string> Problems)
{
    public List<LinkedFill> All { get; init; } = [];
    public List<string> Incomplete { get; init; } = [];
    public ExactAmount Entered => ExecutionIntegrity.Quantity(Counted.Where(f => f.Role == OrderLinkRole.Entry).Select(f => f.Fill));
    public ExactAmount Exited => ExecutionIntegrity.Quantity(Counted.Where(f => f.Role != OrderLinkRole.Entry).Select(f => f.Fill));
}

/// <summary>
/// The settlement rules the execution services share: a Play's fills by the allocation read rule, what settles it, and the
/// status transitions linked fills drive (Planned or Paused → Open, Open or Unresolved → Closed). They read through
/// <see cref="IPlayExecutionStore"/> inside the caller's unit of work and account lock, and never save or commit.
/// </summary>
/// <remarks>
/// These keep their own reads rather than <see cref="PlayLedgerBuilder"/>: the execution view loads the linked orders with
/// the orders it offers in one read, the narrowed-read tests count these store reads, and <see cref="Settle"/> names only a
/// stored order as missing executions (the builder also names a linked order that is not stored).
/// </remarks>
internal static class PlaySettlement
{
    public static readonly IReadOnlyDictionary<string, DateTimeOffset> NoContracts = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

    public const string StalePlay = "This Play changed elsewhere. Reload it before saving again.";

    /// <summary>
    /// Planned or paused → Open on the first linked entry fill; Open or Unresolved → Closed once linked exits equal the
    /// entries and nothing is known missing, contradictory or out of order. Closed is final, so it waits until the fills
    /// settle the play. An Unresolved Play closes by the same rule and keeps its declaration in history.
    /// </summary>
    public static async Task ApplyTransitionsAsync(IPlayStore plays, IPlayExecutionStore store, TimeProvider time, Guid accountId,
        IReadOnlyList<Play> targets, CancellationToken ct)
    {
        // Only the targets' linked orders and their fills settle them.
        var links = (await store.LinksAsync(accountId, new HashSet<Guid>(), targets.Select(p => p.Id).ToHashSet(), ct))
            .Where(l => l.State == OrderLinkState.Linked).ToList();
        var linkedIds = links.Select(l => l.ImportedOrderId).ToHashSet();
        var orders = (await store.OrdersAsync(accountId, linkedIds, NoContracts, ct)).ToDictionary(o => o.Id);
        var fills = FillsByOrder(orders.Values, await store.FillsAsync(accountId, orders.Values.Select(OrderKey.Of).ToList(), ct));
        // Owner-confirmed allocations count by the read rule (Phase 2, item 11), so lines settle a Play as linked fills do.
        var allocations = await store.AllocationsAsync(accountId, targets.Select(p => p.Id).ToHashSet(), LinkedFillIds(links, fills), ct);
        var now = time.GetUtcNow();
        foreach (var play in targets)
        {
            var own = links.Where(l => l.PlayId == play.Id).ToList();
            var settlement = Settle(PlayDocuments.Read(play.Plan), own, orders, fills, PlayFills(play.Id, own, fills, allocations),
                FillAllocations.Incomplete(play.Id, allocations), unallocated: FillAllocations.Unallocated(play.Id, allocations));
            var entryFills = settlement.Counted.Where(f => f.Role == OrderLinkRole.Entry).OrderBy(f => f.Fill.OccurredAtUtc).ToList();
            var entered = settlement.Entered;
            if (play.Status is PlayStatus.Planned or PlayStatus.Paused && entered.Units.Sign > 0)
            {
                var first = entryFills[0];
                store.Add(play.MarkOpen($"Entry fill of {ExactDecimal.Format(first.Fill.Quantity)} at {ExactDecimal.Format(first.Fill.Price)} " +
                    $"on order {first.Fill.ExternalOrderId}{(first.Allocated ? ", allocated from a shared fill" : "")}.", now));
            }
            // A resting order that opened the Play through an allocation keeps it from closing, as a resting linked entry does
            // (Sol round 1 on item 11): more of it may still open the Play.
            var resting = own.Any(l => l.Role == OrderLinkRole.Entry && orders.TryGetValue(l.ImportedOrderId, out var o) && o.Status == "open") ||
                FillAllocations.EntryResting(play.Id, allocations);
            var settled = entered.Units.Sign > 0 && settlement.Exited == entered && settlement.Problems.Count == 0 && !resting;
            var covered = settlement.All.Any(f => f.Allocated) ? $"Linked and allocated exits covered the {entered} entered." : $"Linked exits covered the {entered} entered.";
            if (play.Status == PlayStatus.Open && settled)
                store.Add(play.MarkClosed(covered, now));
            else if (play.Status == PlayStatus.Unresolved && settled)
            {
                var (change, cleared) = play.SettleUnresolved(covered, now);
                store.Add(change);
                if (cleared is not null) plays.Add(cleared);
            }
        }
    }

    /// <summary>
    /// The Play may have closed, been cancelled or revised since this request read it. Membership in the committed
    /// active set decides, under the account lock that fill-driven changes hold; it also reloads the Play and holds it
    /// until the transaction ends, so the owner's status and plan changes wait rather than commit in between.
    /// </summary>
    public static async Task RequireActiveAsync(IPlayExecutionStore store, Play play, string message, CancellationToken ct)
    {
        if (!(await store.ActivePlaysAsync(play.AccountId, ct)).Any(p => p.Id == play.Id)) throw new ProblemException(409, message);
    }

    private static readonly IReadOnlySet<string> NoEntries = new HashSet<string>();

    /// <summary>
    /// Entries that have filled: a fill of a linked entry order that does not contradict the entry side, or a manual
    /// entry execution. Their stops may sit at or beyond the entry. A Draft has none.
    /// </summary>
    public static async Task<IReadOnlySet<string>> ExecutedEntriesAsync(IPlayStore store, Play play, CancellationToken ct)
    {
        if (play.Status == PlayStatus.Draft || play.Origin == PlayOrigin.Retrospective) return NoEntries;
        // Fills keep the direction fixed, so the stored plan's entry side is the one they were checked against.
        var side = ExecutionIntegrity.EntrySide(PlayDocuments.Read(play.Plan));
        return (await store.EntryExecutionsAsync(play.Id, ct))
            .Where(e => e.Fill is null || !ExecutionIntegrity.Contradicts(OrderLinkRole.Entry, side, e.Fill))
            .Select(e => e.EntryId).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Each Play's fills by the allocation read rule, from its linked orders and the allocations on them.</summary>
    public static async Task<Dictionary<Guid, List<PlayFill>>> LedgersAsync(IPlayExecutionStore store, Guid accountId,
        IReadOnlyCollection<Guid> playIds, CancellationToken ct)
    {
        var ids = playIds.ToHashSet();
        var links = (await store.LinksAsync(accountId, new HashSet<Guid>(), ids, ct)).Where(l => l.State == OrderLinkState.Linked && ids.Contains(l.PlayId)).ToList();
        var orders = await store.OrdersAsync(accountId, links.Select(l => l.ImportedOrderId).ToHashSet(), NoContracts, ct);
        var fills = FillsByOrder(orders, await store.FillsAsync(accountId, orders.Select(OrderKey.Of).ToList(), ct));
        var allocations = await store.AllocationsAsync(accountId, ids, LinkedFillIds(links, fills), ct);
        return ids.ToDictionary(id => id, id => PlayFills(id, links, fills, allocations));
    }

    /// <summary>
    /// Fills that contradict their role stay visible on their links but count toward neither side. <paramref name="own"/> is
    /// the Play's fills by the allocation read rule; <paramref name="allocatedIncomplete"/> names the orders of its lines that
    /// are known to miss executions.
    /// </summary>
    public static Settlement Settle(PlayPlanDocument plan, IReadOnlyCollection<PlayOrderLink> linked,
        Dictionary<Guid, ImportedOrder> orders, ILookup<Guid, ImportedFill> fills, IReadOnlyCollection<PlayFill> own,
        IEnumerable<string> allocatedIncomplete, bool retrospective = false, IEnumerable<string>? unallocated = null)
    {
        var side = ExecutionIntegrity.EntrySide(plan);
        var all = own.Select(f => f.Linked).ToList();
        var incomplete = linked.Where(l => orders.TryGetValue(l.ImportedOrderId, out var order) &&
            ExecutionIntegrity.MissingExecutions(order, fills[l.ImportedOrderId])).Select(l => orders[l.ImportedOrderId].ExternalOrderId)
            .Concat(allocatedIncomplete).Distinct(StringComparer.Ordinal).ToList();
        var problems = ExecutionIntegrity.Problems(side, all, incomplete);
        // Sol round 1 on item 11: a split order's unallocated execution counts for no Play, so the Play cannot settle yet.
        problems.AddRange((unallocated ?? []).Select(FillAllocations.UnallocatedProblem));
        if (!retrospective)
        {
            var levels = ExecutionMatcher.Levels(plan).Select(l => l.Key).ToHashSet(StringComparer.Ordinal);
            problems.AddRange(linked.Where(l => l.Role != OrderLinkRole.Exit && !levels.Contains(l.LevelKey))
                .Select(l => $"Order {External(orders, l)} references a plan entry or level that no longer exists; review its association."));
        }
        return new(side, FillAllocations.Counted(all, side), problems)
        {
            All = all, Incomplete = incomplete
        };
    }

    /// <summary>The earliest linked entry fill that does not contradict the entry side, or null before any.</summary>
    public static DateTimeOffset? FirstEntryFill(IEnumerable<PlayFill> own, string entrySide) =>
        own.Where(f => f.Role == OrderLinkRole.Entry && !ExecutionIntegrity.Contradicts(OrderLinkRole.Entry, entrySide, f.Fill))
            .Select(f => (DateTimeOffset?)f.Fill.OccurredAtUtc).Min();

    /// <summary>A Play's open quantity without one fill: its other counted fills' entries minus their exits.</summary>
    public static ExactAmount OpenWithout(List<PlayFill> own, Play play, Guid fillId)
    {
        var side = play.Direction == "short" ? ExecutionFacts.Sell : ExecutionFacts.Buy;
        var counted = own.Where(f => f.Fill.Id != fillId && !ExecutionIntegrity.Contradicts(f.Role, side, f.Fill)).ToList();
        return ExecutionIntegrity.Quantity(counted.Where(f => f.Role == OrderLinkRole.Entry).Select(f => f.Fill)) -
            ExecutionIntegrity.Quantity(counted.Where(f => f.Role != OrderLinkRole.Entry).Select(f => f.Fill));
    }

    /// <summary>The internal IDs of the fills of these links' orders, to find allocations on them.</summary>
    public static HashSet<Guid> LinkedFillIds(IEnumerable<PlayOrderLink> links, ILookup<Guid, ImportedFill> fills) =>
        links.SelectMany(l => fills[l.ImportedOrderId]).Select(f => f.Id).ToHashSet();

    /// <summary>One Play's fills by the allocation read rule, from its linked orders' fills and the allocations read.</summary>
    public static List<PlayFill> PlayFills(Guid playId, IEnumerable<PlayOrderLink> links, ILookup<Guid, ImportedFill> fills,
        IReadOnlyCollection<AllocatedFill> allocations) =>
        FillAllocations.For(playId, links.Where(l => l.PlayId == playId && l.State == OrderLinkState.Linked)
            .SelectMany(l => fills[l.ImportedOrderId].Select(f => (l, f))), allocations);

    /// <summary>Each order's fills by its internal ID, through the shared <see cref="OrderKey"/> rule.</summary>
    public static ILookup<Guid, ImportedFill> FillsByOrder(IEnumerable<ImportedOrder> orders, IEnumerable<ImportedFill> fills)
    {
        var byKey = fills.ToLookup(OrderKey.Of);
        return orders.DistinctBy(o => o.Id).SelectMany(o => byKey[OrderKey.Of(o)].Select(f => (o.Id, Fill: f))).ToLookup(x => x.Id, x => x.Fill);
    }

    /// <summary>The venue's order ID of a link, for ordering and the owner's messages; empty if the order was not loaded.</summary>
    public static string External(Dictionary<Guid, ImportedOrder> orders, PlayOrderLink link) =>
        orders.TryGetValue(link.ImportedOrderId, out var order) ? order.ExternalOrderId : "";

    /// <summary>The Play's title for the owner's messages.</summary>
    public static string Title(Play play) => string.IsNullOrWhiteSpace(play.Title) ? "This Play" : play.Title.Trim();

    public static string Name<T>(T value) where T : Enum => value.ToString().ToLowerInvariant();

    public static ExecutionOrderDto OrderDto(ImportedOrder o) => new(o.ExternalOrderId, o.Side, o.OrderType, ExactDecimal.Format(o.LimitPrice),
        ExactDecimal.Format(o.TriggerPrice), o.ReduceOnly, o.IsPositionTpsl, ExactDecimal.Format(o.OriginalSize),
        ExactDecimal.Format(o.RemainingSize), o.PlacedAtUtc, o.Status, o.VenueStatus, o.StatusAtUtc);

    public static ExecutionFillDto FillDto(ImportedFill f) => new(f.SourceFillId, f.Direction, ExactDecimal.Format(f.Price),
        ExactDecimal.Format(f.Quantity), ExactDecimal.Format(f.Fee), f.FeeToken, ExactDecimal.Format(f.ClosedPnlUsd), f.OccurredAtUtc, f.Side,
        f.PositionEffect, f.PnlBasis);
}
