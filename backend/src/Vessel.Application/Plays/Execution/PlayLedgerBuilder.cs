using Vessel.Application.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The stored facts behind the fill ledgers of a set of Plays, as read: their linked order links, the orders those links
/// name, the retained fills of those orders, and the owner-confirmed allocations that name one of the Plays or one of the
/// fills. No rule has been applied; <see cref="PlayLedgerBuilder"/> applies them.
/// </summary>
public sealed record PlayLedgerFacts(IReadOnlyList<PlayOrderLink> Links, IReadOnlyCollection<ImportedOrder> Orders,
    IReadOnlyCollection<ImportedFill> Fills, IReadOnlyCollection<AllocatedFill> Allocations)
{
    public static readonly PlayLedgerFacts Empty = new([], [], [], []);
}

// Application owns this bounded port; EF details stay in Persistence. Reads are owner-filtered.
public interface IPlayLedgerReader
{
    /// <summary>
    /// The ledger facts of the owner's Plays named by <paramref name="playIds"/>, in a bounded number of queries whatever
    /// the number of Plays: their links in the <see cref="OrderLinkState.Linked"/> state, the linked orders, the orders'
    /// retained fills (by the shared <see cref="OrderKey"/> rule) and the allocations on those Plays or fills.
    /// </summary>
    Task<PlayLedgerFacts> ReadAsync(IReadOnlyCollection<Guid> playIds, CancellationToken ct);
}

/// <summary>
/// One linked order of a Play: the link, the stored order (null when it is not stored) and the order's retained fills.
/// </summary>
public sealed record PlayLinkedOrder(PlayOrderLink Link, ImportedOrder? Order, IReadOnlyList<ImportedFill> Fills)
{
    /// <summary>
    /// The order's executions are not all known: it is not stored, so neither are its fills, or it is stored and known to
    /// miss executions (<see cref="ExecutionIntegrity.MissingExecutions(ImportedOrder, IEnumerable{ImportedFill})"/>).
    /// </summary>
    public bool MissingExecutions => Order is null || ExecutionIntegrity.MissingExecutions(Order, Fills);

    /// <summary>The order as the owner knows it: the venue order ID, or the internal ID of an order that is not stored.</summary>
    public string OrderId => Order?.ExternalOrderId ?? Link.ImportedOrderId.ToString("D");
}

/// <summary>
/// One Play's ledger and whether it is complete: its linked orders, its fills by the allocation read rule, the orders whose
/// executions are not all known (a linked order that is not stored, one known to miss executions, or one an allocation line
/// of the Play rests on that misses executions), and the split orders the Play has a line on whose other fills are not
/// allocated yet.
/// </summary>
public sealed record PlayLedgerResult(Guid PlayId, IReadOnlyList<PlayLinkedOrder> Orders, PlayLedger Ledger,
    IReadOnlyList<string> IncompleteOrders, IReadOnlyList<string> UnallocatedOrders)
{
    /// <summary>Every execution behind the ledger is known: nothing is missing.</summary>
    public bool Complete => IncompleteOrders.Count == 0;
}

/// <summary>
/// Builds a Play's fill ledger from stored facts (<see cref="IPlayLedgerReader"/>), in one place for every reader: Open risk,
/// sizing, Review and the journal search projection. The fills are the Play's by <see cref="FillAllocations.Ledger"/>; a
/// linked order that is not stored leaves the result incomplete, never an empty fill list that looks settled. (The
/// database keeps a linked order: <c>play_order_links</c> references it with a restricting foreign key of the same owner
/// and account, so this is a guard, not an expected state.)
/// </summary>
public static class PlayLedgerBuilder
{
    /// <summary>The ledger of each Play in <paramref name="playIds"/>, by Play ID; a Play without links has an empty one.</summary>
    public static Dictionary<Guid, PlayLedgerResult> Build(IEnumerable<Guid> playIds, PlayLedgerFacts facts)
    {
        var orders = facts.Orders.ToDictionary(o => o.Id);
        var fills = facts.Fills.ToLookup(OrderKey.Of);
        var links = facts.Links.Where(l => l.State == OrderLinkState.Linked).ToLookup(l => l.PlayId);
        var result = new Dictionary<Guid, PlayLedgerResult>();
        foreach (var playId in playIds)
            result.TryAdd(playId, Build(playId, links[playId], orders, fills, facts.Allocations));
        return result;
    }

    /// <summary>The ledger of one Play.</summary>
    public static PlayLedgerResult Build(Guid playId, PlayLedgerFacts facts) => Build([playId], facts)[playId];

    private static PlayLedgerResult Build(Guid playId, IEnumerable<PlayOrderLink> links, Dictionary<Guid, ImportedOrder> orders,
        ILookup<OrderKey, ImportedFill> fills, IReadOnlyCollection<AllocatedFill> allocations)
    {
        var linked = links.Select(link => orders.TryGetValue(link.ImportedOrderId, out var order)
            ? new PlayLinkedOrder(link, order, fills[OrderKey.Of(order)].ToList())
            : new PlayLinkedOrder(link, null, [])).ToList();
        var ledger = FillAllocations.Ledger(playId, linked.SelectMany(l => l.Fills.Select(f => (l.Link, f))), allocations);
        var incomplete = linked.Where(l => l.MissingExecutions).Select(l => l.OrderId)
            .Concat(FillAllocations.Incomplete(playId, allocations)).Distinct(StringComparer.Ordinal).ToList();
        return new(playId, linked, ledger, incomplete, FillAllocations.Unallocated(playId, allocations).ToList());
    }
}
