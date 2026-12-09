using Microsoft.EntityFrameworkCore;
using Vessel.Application.Plays.Execution;
using Vessel.Domain.Plays;

namespace Vessel.Persistence;

/// <summary>
/// Reads the stored facts behind Play fill ledgers (<see cref="IPlayLedgerReader"/>): data access only. The ledger and its
/// completeness are built in Application by <see cref="PlayLedgerBuilder"/>.
/// </summary>
public sealed class PlayLedgerReader(VesselDbContext db) : IPlayLedgerReader
{
    public Task<PlayLedgerFacts> ReadAsync(IReadOnlyCollection<Guid> playIds, CancellationToken ct) => ReadAsync(db, playIds, ct);

    /// <summary>
    /// Links, linked orders, their retained fills and the allocations on these Plays or fills, in at most eight queries
    /// (three here, the rest in <see cref="AllocatedFills.ForAsync"/>). Owner-filtered like every query.
    /// </summary>
    internal static async Task<PlayLedgerFacts> ReadAsync(VesselDbContext db, IReadOnlyCollection<Guid> playIds, CancellationToken ct)
    {
        var ids = playIds.Distinct().ToList();
        if (ids.Count == 0) return PlayLedgerFacts.Empty;
        var links = await db.OrderLinks.Where(l => ids.Contains(l.PlayId) && l.State == OrderLinkState.Linked).AsNoTracking().ToListAsync(ct);
        var orderIds = links.Select(l => l.ImportedOrderId).Distinct().ToList();
        var linkedOrders = db.Orders.Where(o => orderIds.Contains(o.Id));
        // Balanced fills alone cannot prove completeness: the builder also needs each order to know what it still misses.
        var orders = orderIds.Count == 0 ? [] : await linkedOrders.AsNoTracking().ToListAsync(ct);
        var fills = orders.Count == 0 ? [] : await db.FillsOf(linkedOrders).AsNoTracking().ToListAsync(ct);
        // Owner-confirmed allocations (Phase 2, item 11): an allocated fill counts only through the Play's own line.
        var allocations = await AllocatedFills.ForAsync(db, ids, fills.Select(f => f.Id).ToList(), ct);
        return new(links, orders, fills, allocations);
    }
}
