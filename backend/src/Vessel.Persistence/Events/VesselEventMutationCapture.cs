using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Vessel.Application.Events;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Persistence.Events;

/// <summary>
/// Capture writes before EF accepts their original values, including intermediate saves. It records which changes a unit
/// saved; <see cref="VesselEventDrafter"/> decides the events they become.
/// </summary>
public sealed class VesselEventMutationCapture : SaveChangesInterceptor
{
    internal List<PlayStatusChange> StatusChanges { get; } = [];
    internal List<OrderLinkChange> Links { get; } = [];
    /// <summary>Orders with added fills, by external identity: a fill carries no order reference.</summary>
    internal HashSet<(Guid AccountId, string ContractId, string ExternalOrderId)> FillOrders { get; } = [];
    /// <summary>Orders of changed links, by internal ID; resolved to their external identity at capture.</summary>
    internal HashSet<(Guid AccountId, Guid ImportedOrderId)> LinkOrders { get; } = [];

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Capture((VesselDbContext)eventData.Context!);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Capture((VesselDbContext)eventData.Context!);
        return result;
    }

    private void Capture(VesselDbContext db)
    {
        if (db.Database.CurrentTransaction is null) return;
        // Unrelated stores (for example evidence metadata) keep their own short transactions.
        // Require the event boundary only when a mutation is actually going to be captured.
        // The change tracker's order is not the order of the changes (issue #208): status changes are ordered at capture
        // (VesselEventDrafter.StatusChangeOrder), and one save's link changes by the link's last update time (a removed link's is the update before its
        // removal), then link ID.
        foreach (var entry in db.ChangeTracker.Entries<PlayStatusChange>().Where(e => e.State == EntityState.Added))
        {
            VesselEventSql.RequireTransaction(db);
            if (entry.Entity.OwnerId != db.CurrentOwnerId) throw new UnauthorizedAccessException();
            if (StatusChanges.All(x => x.Id != entry.Entity.Id)) StatusChanges.Add(entry.Entity);
        }
        foreach (var entry in db.ChangeTracker.Entries<PlayOrderLink>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .OrderBy(e => e.Entity.UpdatedAtUtc).ThenBy(e => e.Entity.Id))
        {
            var link = entry.Entity;
            if (link.OwnerId != db.CurrentOwnerId) throw new UnauthorizedAccessException();
            var previous = entry.State == EntityState.Added ? null :
                entry.OriginalValues.GetValue<OrderLinkState>(nameof(link.State)).ToString().ToLowerInvariant();
            var current = entry.State == EntityState.Deleted ? "unlinked" : link.State.ToString().ToLowerInvariant();
            if (entry.State == EntityState.Modified && previous == current &&
                entry.OriginalValues.GetValue<OrderLinkSource>(nameof(link.Source)) == link.Source) continue;
            VesselEventSql.RequireTransaction(db);
            Links.Add(new(Guid.CreateVersion7(), link.Id, link.AccountId, link.PlayId, link.ImportedOrderId, link.Role,
                link.EntryId, link.LevelId, previous, current, link.Source, link.UpdatedAtUtc));
            LinkOrders.Add((link.AccountId, link.ImportedOrderId));
        }
        foreach (var entry in db.ChangeTracker.Entries<ImportedFill>().Where(e => e.State == EntityState.Added))
        {
            VesselEventSql.RequireTransaction(db);
            if (entry.Entity.OwnerId != db.CurrentOwnerId) throw new UnauthorizedAccessException();
            FillOrders.Add((entry.Entity.AccountId, entry.Entity.ContractId, entry.Entity.ExternalOrderId));
        }
        // v1 observes venue fills. Manual P1 facts/corrections emit their resulting status changes only.
    }

    internal void Clear()
    {
        StatusChanges.Clear(); Links.Clear(); FillOrders.Clear(); LinkOrders.Clear();
    }
}
