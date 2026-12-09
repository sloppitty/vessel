using Vessel.Application.Common;
using Vessel.Application.Ownership;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;
using Vessel.Domain.Common;
using static Vessel.Application.Plays.Execution.PlaySettlement;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The owner's commands on a real Play's order links and on its Unresolved lifecycle: link an order (or confirm a
/// suggestion), reject an order, unlink, rebind a linked level to an observed order, declare the Play unresolved and return
/// it to Open. Each runs in one unit of work under the account or Play lock. Nothing is sent to the venue.
/// </summary>
public sealed class PlayLinkCommands(IPlayStore plays, IPlayExecutionStore store, TimeProvider time, IUnitOfWork unitOfWork,
    PlayExecutionQueries queries)
{
    private const string NotLinkable = "Only planned, paused or open plays link orders.";

    /// <summary>The owner links an order (or confirms a suggestion). It must not belong to another level already.</summary>
    public async Task<PlayExecutionDto> LinkAsync(Guid playId, LinkOrderRequest request, CancellationToken ct)
    {
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual order linking.");
        if (play.Status == PlayStatus.Unresolved) throw new ProblemException(409, "Return this Play to Open before linking another order.");
        if (!ExecutionMatcher.IsActive(play)) throw new ProblemException(409, NotLinkable);
        var role = request.Role switch
        {
            "entry" => OrderLinkRole.Entry, "stop" => OrderLinkRole.Stop, "target" => OrderLinkRole.Target, "exit" => OrderLinkRole.Exit,
            _ => throw new ProblemException(400, "Role must be entry, stop, target or exit.")
        };
        await unitOfWork.ExecuteAsync(() => store.WithAccountLockAsync(play.AccountId, async () =>
        {
            await RequireActiveAsync(store, play, NotLinkable, ct);
            // The committed plan decides, not the one this request read first.
            var plan = PlayDocuments.Read(play.Plan);
            var entry = role == OrderLinkRole.Exit ? null : plan.Entries.FirstOrDefault(e => e.Id == request.EntryId)
                ?? throw new ProblemException(400, "Choose an entry of this play.");
            var levelId = role switch
            {
                OrderLinkRole.Stop => entry!.Stops.FirstOrDefault(s => s.Id == request.LevelId)?.Id ?? throw new ProblemException(400, "Choose a stop of this entry."),
                OrderLinkRole.Target => entry!.Targets.FirstOrDefault(t => t.Id == request.LevelId)?.Id ?? throw new ProblemException(400, "Choose a target of this entry."),
                _ => null
            };
            // The venue ID resolves within the Play's account and contract; another contract's order is not this one.
            var order = (play.ContractId is null ? null : await store.OrderAsync(play.AccountId, play.ContractId, request.OrderId, ct))
                ?? throw new ProblemException(404, "This order is not known for the play's instrument. Check the venue first.");
            // Every link on this order, for any Play and in any state.
            var links = await store.LinksAsync(play.AccountId, [order.Id], [], ct);
            if (links.Any(l => l.ImportedOrderId == order.Id && l.State == OrderLinkState.Linked))
                throw new ProblemException(409, "This order is already linked. Unlink it first.");
            if (ExecutionIntegrity.RoleConflict(role, plan, order, await store.FillsAsync(play.AccountId, [OrderKey.Of(order)], ct)) is { } conflict)
                throw new ProblemException(409, conflict);
            var now = time.GetUtcNow();
            var key = PlayOrderLink.Key(role, entry?.Id, levelId);
            var existing = links.FirstOrDefault(l => l.PlayId == play.Id && l.ImportedOrderId == order.Id && l.LevelKey == key &&
                l.State != OrderLinkState.Rejected);
            if (existing is not null) existing.Confirm(now);
            else store.Add(new PlayOrderLink(play, order, role, entry?.Id, levelId, OrderLinkState.Linked, OrderLinkSource.Owner, now));
            // Other suggestions for this order stay hidden while it is linked and return if it is unlinked.
            await store.SaveAsync(ct);
            await ApplyTransitionsAsync(plays, store, time, play.AccountId, [play], ct);
            await store.SaveAsync(ct);
            return true;
        }, ct), ct);
        return await queries.GetAsync(playId, ct);
    }

    /// <summary>
    /// The owner says an order is not this Play's (phase 1, 1.6d): in one step under the account lock, every suggestion of
    /// it to this Play is declined and one <see cref="OrderLinkState.Rejected"/> record is kept, so no reconciliation offers
    /// it to this Play again, at a level of any plan revision or as an unplanned exit. Other Plays keep their suggestions.
    /// </summary>
    public async Task<PlayExecutionDto> RejectOrderAsync(Guid playId, RejectOrderRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.OrderId)) throw new ProblemException(400, "Choose an order.");
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual order linking.");
        await unitOfWork.ExecuteAsync(() => store.WithAccountLockAsync(play.AccountId, async () =>
        {
            // A Play's instrument is fixed once planned; the rejection does not read its plan, so a revision cannot escape it.
            var order = (play.ContractId is null ? null : await store.OrderAsync(play.AccountId, play.ContractId, request.OrderId, ct))
                ?? throw new ProblemException(404, "This order is not known for the play's instrument. Check the venue first.");
            var links = (await store.LinksAsync(play.AccountId, [order.Id], [], ct)).Where(l => l.PlayId == play.Id).ToList();
            if (links.Any(l => l.State == OrderLinkState.Linked))
                throw new ProblemException(409, "This order is linked to this play. Unlink it instead.");
            var now = time.GetUtcNow();
            foreach (var link in links.Where(l => l.State == OrderLinkState.Suggested)) link.Dismiss(now);
            if (!links.Any(l => l.State == OrderLinkState.Rejected))
                store.Add(new PlayOrderLink(play, order, OrderLinkRole.Exit, null, null, OrderLinkState.Rejected, OrderLinkSource.Owner, now));
            await store.SaveAsync(ct);
            return true;
        }, ct), ct);
        return await queries.GetAsync(playId, ct);
    }

    /// <summary>
    /// Removes a link or declines a suggestion. It is never proposed for that level again. Closed, Cancelled and Unresolved
    /// are final, so their links stay: removing one would leave a final status its fills no longer support.
    /// </summary>
    public async Task<PlayExecutionDto> UnlinkAsync(Guid playId, Guid linkId, CancellationToken ct)
    {
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual order linking.");
        await unitOfWork.ExecuteAsync(() => store.WithAccountLockAsync(play.AccountId, async () =>
        {
            var link = await store.LinkAsync(play.AccountId, play.Id, linkId, ct) is { State: not (OrderLinkState.Dismissed or OrderLinkState.Rejected) } found
                ? found : throw new ProblemException(404, "Link not found.");
            if (link.State == OrderLinkState.Linked) await RequireActiveAsync(store, play, "Closed, cancelled and unresolved plays keep their linked orders.", ct);
            link.Dismiss(time.GetUtcNow());
            await store.SaveAsync(ct);
            return true;
        }, ct), ct);
        return await queries.GetAsync(playId, ct);
    }

    /// <summary>
    /// Answers <c>level.drift</c>: the linked stop or target takes the observed order's acting price as a price level, in
    /// one plan revision with the owner's reason. When the observed order is another order, it replaces the link: the old
    /// link is dismissed and the order is linked to the level. Under the account and Play locks, the Play must still be at
    /// the expected version and the retained order resting at the observed price; otherwise nothing changes (409).
    /// Nothing is sent to the venue, and an order's price is never treated as a fill.
    /// </summary>
    public Task<PlayDto> RebindAsync(Guid playId, Guid linkId, RebindLevelRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Reason)) throw new ProblemException(400, "Say why the level moves. The reason is kept with the revision.");
        if (!ExactDecimal.IsPlanText(request.ObservedPrice) || !ExactDecimal.TryParseVenue(request.ObservedPrice, out var observed) || observed <= 0)
            throw new ProblemException(400, $"Observed price: {PlayDocuments.PlainDecimalRule}");
        if (string.IsNullOrEmpty(request.OrderId)) throw new ProblemException(400, "Name the observed order.");
        return unitOfWork.ExecuteAsync(() => plays.WithPlayLockAsync(playId, async () =>
        {
            var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
            play.RequireReal("Paper Plays use explicit simulated executions, not actual order linking.");
            if (play.Version != request.ExpectedVersion) throw new ProblemException(409, StalePlay);
            if (!ExecutionMatcher.IsActive(play) || play.Origin == PlayOrigin.Retrospective || play.ContractId is null)
                throw new ProblemException(409, "Only planned, paused or open plays rebind their levels.");
            var link = await store.LinkAsync(play.AccountId, play.Id, linkId, ct) is { State: OrderLinkState.Linked, Role: OrderLinkRole.Stop or OrderLinkRole.Target } found
                ? found : throw new ProblemException(404, "Linked stop or target not found.");
            // The venue ID resolves within the Play's account and contract; another contract's order is not this one.
            var order = await store.OrderAsync(play.AccountId, play.ContractId, request.OrderId, ct)
                ?? throw new ProblemException(404, "This order is not known for the play's instrument. Check the venue first.");
            if (order.Status != "open") throw new ProblemException(409, "This order no longer rests at the venue. Check again before rebinding.");
            // A trigger order acts at its trigger price, a limit order at its limit price, as the matcher compares them.
            var acting = order.TriggerPrice ?? order.LimitPrice;
            if (acting != observed) throw new ProblemException(409, "The order's price changed since it was observed. Check again before rebinding.");
            var plan = PlayDocuments.Read(play.Plan);
            var entry = plan.Entries.FirstOrDefault(e => e.Id == link.EntryId);
            var level = (link.Role == OrderLinkRole.Stop ? entry?.Stops : entry?.Targets)?.FirstOrDefault(l => l.Id == link.LevelId)
                ?? throw new ProblemException(409, "The linked level is no longer in the plan. Review the link first.");
            // As in a save: another order linked to this level still references its price.
            if ((await plays.LinkedPlanReferencesAsync(play.Id, ct)).FirstOrDefault(r => r.Link.Id != link.Id && r.Link.LevelKey == link.LevelKey) is { } other)
                throw new ProblemException(409, $"Order {other.ExternalOrderId} still references this plan level. Unlink it before changing or removing the level.");
            var replacing = order.Id != link.ImportedOrderId;
            if (replacing)
            {
                if ((await store.LinksAsync(play.AccountId, [order.Id], [], ct)).Any(l => l.State == OrderLinkState.Linked))
                    throw new ProblemException(409, "This order is already linked. Unlink it first.");
                // Dismissing a link with fills would drop executed exits from the Play.
                var previous = (await store.OrdersAsync(play.AccountId, [link.ImportedOrderId], NoContracts, ct)).FirstOrDefault();
                if (previous is not null && (await store.FillsAsync(play.AccountId, [OrderKey.Of(previous)], ct)).Count > 0)
                    throw new ProblemException(409, $"Order {previous.ExternalOrderId} has fills that count for this play, so its link cannot be replaced.");
                if (ExecutionIntegrity.RoleConflict(link.Role, plan, order, await store.FillsAsync(play.AccountId, [OrderKey.Of(order)], ct)) is { } conflict)
                    throw new ProblemException(409, conflict);
            }
            var rebound = level with { Unit = "price", Value = ExactDecimal.Format(acting) };
            var next = plan with
            {
                Entries = plan.Entries.Select(e => e.Id != entry!.Id ? e : link.Role == OrderLinkRole.Stop
                    ? e with { Stops = e.Stops.Select(s => s.Id == level.Id ? rebound : s).ToList() }
                    : e with { Targets = e.Targets.Select(t => t.Id == level.Id ? rebound : t).ToList() }).ToList()
            };
            var now = time.GetUtcNow();
            // The same plan rules as a save: a stop of a filled entry may sit at or beyond it, everything else keeps its side.
            var revision = play.ChangePlan(PlayDocuments.Serialize(PlayDocuments.Normalize(next, plan, await ExecutedEntriesAsync(plays, play, ct))),
                request.Reason, now) ?? throw new ProblemException(409, "This level already sits at the order's price.");
            plays.Add(revision);
            if (replacing)
            {
                link.Dismiss(now);
                store.Add(new PlayOrderLink(play, order, link.Role, link.EntryId, link.LevelId, OrderLinkState.Linked, OrderLinkSource.Owner, now));
                // As with an owner link, fills the new order already has count toward the Play's status at once.
                await store.SaveAsync(ct);
                await ApplyTransitionsAsync(plays, store, time, play.AccountId, [play], ct);
            }
            return await PlayMapping.ToDtoAsync(plays, play, ct);
        }, ct), ct);
    }


    /// <summary>
    /// The owner declares an Open venue Play unresolved: its executions can never settle it (phase 1, 1.3a, decision 4).
    /// Under the account and Play locks that imports hold, the Play must still be Open at the expected version and have
    /// imported executions; the declaration keeps a snapshot of its execution facts. Its result stays null. Nothing is
    /// sent to the venue, and nothing here reads account flatness or the monitor.
    /// </summary>
    public Task<PlayDto> DeclareUnresolvedAsync(Guid playId, DeclareUnresolvedRequest request, CancellationToken ct)
    {
        var reason = PlayUnresolved.ParseReason(request.Reason) ?? throw new ProblemException(400, PlayUnresolved.ReasonRule);
        if (string.IsNullOrWhiteSpace(request.Note)) throw new ProblemException(400, "Say what happened. The note is kept with the declaration.");
        return unitOfWork.ExecuteAsync(() => plays.WithPlayLockAsync(playId, async () =>
        {
            var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
            if (play.TradingMode != TradingMode.Real)
                throw new ProblemException(409, "A paper Play's simulation holds what it cannot settle; it is never declared unresolved.");
            if (play.Version != request.ExpectedVersion) throw new ProblemException(409, StalePlay);
            if (play.Status != PlayStatus.Open) throw new ProblemException(409, "Only an open Play can be declared unresolved.");
            var evidence = await EvidenceAsync(play, ct)
                ?? throw new ProblemException(409, "Only a Play with imported executions can be declared unresolved.");
            plays.Add(play.DeclareUnresolved(reason, request.Note, PlayUnresolved.Serialize(evidence), time.GetUtcNow()));
            return await PlayMapping.ToDtoAsync(plays, play, ct);
        }, ct), ct);
    }

    /// <summary>
    /// The owner returns an Unresolved Play to Open, with a reason. It can take new links again, and a completed review is
    /// needed again once it ends; text and answers stay.
    /// </summary>
    public Task<PlayDto> ReturnToOpenAsync(Guid playId, ReturnToOpenRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Note)) throw new ProblemException(400, "Say why the Play returns to open. The reason is kept with the change.");
        return unitOfWork.ExecuteAsync(() => plays.WithPlayLockAsync(playId, async () =>
        {
            var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
            if (play.Version != request.ExpectedVersion) throw new ProblemException(409, StalePlay);
            if (play.Status != PlayStatus.Unresolved) throw new ProblemException(409, "Only an unresolved Play returns to open.");
            // The return keeps the reason of the declaration it undoes, bound here under the Play lock.
            var undone = PlayUnresolved.Current(await plays.StatusChangesAsync(play.Id, ct), play.EndedAtUtc)?.UnresolvedReason;
            var (change, cleared) = play.ReturnToOpen(request.Note, time.GetUtcNow(), undone);
            plays.Add(change);
            if (cleared is not null) plays.Add(cleared);
            // Its linked orders are watched again from its next end, never under the declaration it leaves.
            await store.ForgetWatchesAsync(play.Id, ct);
            return await PlayMapping.ToDtoAsync(plays, play, ct);
        }, ct), ct);
    }

    /// <summary>
    /// The Play's execution facts as the execution view reads them: entered, exited, the signed difference, its linked
    /// orders with their filled quantity, and the integrity problems. Null when it has no imported execution.
    /// </summary>
    private async Task<UnresolvedEvidenceDto?> EvidenceAsync(Play play, CancellationToken ct)
    {
        var links = (await store.LinksAsync(play.AccountId, new HashSet<Guid>(), new HashSet<Guid> { play.Id }, ct))
            .Where(l => l.PlayId == play.Id && l.State == OrderLinkState.Linked).ToList();
        var orders = (await store.OrdersAsync(play.AccountId, links.Select(l => l.ImportedOrderId).ToHashSet(), NoContracts, ct)).ToDictionary(o => o.Id);
        var fills = FillsByOrder(orders.Values, await store.FillsAsync(play.AccountId, orders.Values.Select(OrderKey.Of).ToList(), ct));
        var allocations = await store.AllocationsAsync(play.AccountId, [play.Id], LinkedFillIds(links, fills), ct);
        var settlement = Settle(PlayDocuments.Read(play.Plan), links, orders, fills, PlayFills(play.Id, links, fills, allocations),
            FillAllocations.Incomplete(play.Id, allocations), unallocated: FillAllocations.Unallocated(play.Id, allocations));
        if (settlement.All.Count == 0) return null;
        return new(settlement.Entered.ToString(), settlement.Exited.ToString(), (settlement.Entered - settlement.Exited).ToString(), links.Count,
            links.OrderBy(l => l.Role).ThenBy(l => l.EntryId).ThenBy(l => l.LevelId).ThenBy(l => External(orders, l), StringComparer.Ordinal)
                .Take(PlayUnresolved.MaxEvidenceOrders).Select(l => new UnresolvedOrderDto(External(orders, l), Name(l.Role), l.EntryId, l.LevelId,
                    orders.TryGetValue(l.ImportedOrderId, out var order) ? order.Status : "unknown",
                    ExecutionIntegrity.Quantity(fills[l.ImportedOrderId]).ToString())).ToList(),
            settlement.Problems.Take(PlayUnresolved.MaxEvidenceProblems).ToList());
    }
}
