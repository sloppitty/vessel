using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vessel.Application.Common;
using Vessel.Application.Ownership;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Domain.Common;
using static Vessel.Application.Plays.Execution.PlaySettlement;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The owner's allocation of one imported fill between Plays (Phase 2, item 11): a shared exit or a flip, its
/// replacement or removal. Real-only; nothing is sent to the venue and no order link changes.
/// </summary>
public sealed class FillAllocationService(IPlayStore plays, IPlayExecutionStore store, TimeProvider time, IUnitOfWork unitOfWork,
    IDiaryStore diary, PlayExecutionQueries queries)
{
    /// <summary>
    /// The owner splits one imported fill between Plays, replaces the split or removes it (Phase 2, item 11). Real-only. One
    /// unit of work under the request lock, then the account lock every Play write takes first: the allocation revision must
    /// still be <see cref="AllocateFillRequest.ExpectedRevision"/> and every Play on the current or new lines at its expected
    /// version, or nothing changes (409). The lines conserve the fill's quantity exactly; the final ledger is checked as a
    /// whole: a Closed Play keeps its line, a flip's exit closes its Play exactly, and no Open or Unresolved Play is left
    /// without an entry. The existing transitions then run. A retry with the same request ID writes nothing again. Nothing
    /// is sent to the venue, no order link changes, and the venue's closed P&amp;L is never split.
    /// </summary>
    public async Task<PlayExecutionDto> AllocateAsync(Guid playId, AllocateFillRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw new ProblemException(400, "A nonempty requestId is required.");
        var reason = FillAllocations.ParseReason(request.Reason) ?? throw new ProblemException(400, FillAllocation.ReasonRule);
        if (request.Plays is null || request.Lines is null || request.Plays.Any(p => p is null) || request.Lines.Any(l => l is null))
            throw new ProblemException(400, "List the Plays with their versions and the lines.");
        if (request.Lines.Count > FillAllocation.MaxLines) throw new ProblemException(400, $"An allocation has at most {FillAllocation.MaxLines} lines.");
        var lines = request.Lines.Select(l =>
        {
            var role = l.Role switch
            {
                "exit" => AllocationRole.Exit, "entry" => AllocationRole.Entry,
                _ => throw new ProblemException(400, "Each line's role is exit or entry."),
            };
            if (!ExactDecimal.IsPlanText(l.Quantity) || l.Quantity.Length == 0 || !ExactDecimal.TryParseVenue(l.Quantity, out var quantity) || quantity <= 0)
                throw new ProblemException(400, $"Quantity: {PlayDocuments.PlainDecimalRule} It is above zero.");
            return (l.PlayId, Role: role, EntryId: string.IsNullOrWhiteSpace(l.EntryId) ? null : l.EntryId.Trim(), Quantity: quantity);
        }).ToList();
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual fills.");
        var requests = diary;
        await unitOfWork.ExecuteAsync(() => requests.WithRequestLockAsync(request.RequestId, async () =>
        {
            var hash = Hash(new { playId, request });
            if (await requests.RequestAsync(request.RequestId, ct) is { } existing)
            {
                if (existing.PayloadHash != hash) throw new ProblemException(409, "This requestId was already used with a different payload.");
                return true;
            }
            var allocation = await store.WithAccountLockAsync(play.AccountId, () => AllocateLockedAsync(play, request, reason, lines, ct), ct);
            requests.Add(new DiaryRequest
            {
                Id = request.RequestId, OwnerId = play.OwnerId, PayloadHash = hash,
                Response = JsonSerializer.Serialize(new { allocation.Id, allocation.FillId, allocation.Revision }, HashJson),
            });
            await store.SaveAsync(ct);
            return true;
        }, ct), ct);
        return await queries.GetAsync(playId, ct);
    }

    private async Task<FillAllocation> AllocateLockedAsync(Play routePlay, AllocateFillRequest request, AllocationReason reason,
        List<(Guid PlayId, AllocationRole Role, string? EntryId, decimal Quantity)> lines, CancellationToken ct)
    {
        var accountId = routePlay.AccountId;
        var account = await store.AccountAsync(accountId, ct) ?? throw new ProblemException(404, "Account not found.");
        account.RequireReal("Paper accounts use simulated executions, not actual fills.");
        if (!account.IsEnabled) throw new ProblemException(409, "Enable the account before allocating its fills.");
        var fill = await store.FillAsync(accountId, request.FillId, ct) ?? throw new ProblemException(404, "Fill not found.");
        // Every active Play of the account is held until the commit, so no status or plan change lands in between.
        var active = await store.ActivePlaysAsync(accountId, ct, settling: true);
        var head = await store.AllocationForUpdateAsync(accountId, fill.Id, ct);
        if (request.ExpectedRevision != (head?.Revision ?? 0))
            throw new ProblemException(409, "This fill's allocation changed elsewhere. Reload it before allocating again.");
        var before = head?.Lines.Select(l => l.Copy()).ToList() ?? [];
        var involved = before.Select(l => l.PlayId).Concat(lines.Select(l => l.PlayId)).ToHashSet();
        if (request.Plays.Select(p => p.PlayId).Distinct().Count() != request.Plays.Count || !request.Plays.Select(p => p.PlayId).ToHashSet().SetEquals(involved))
            throw new ProblemException(400, "List every Play on the current and the new lines once, with its version.");
        var found = (await store.PlaysAsync(accountId, involved, ct)).ToDictionary(p => p.Id);
        if (!involved.All(found.ContainsKey)) throw new ProblemException(404, "Play not found.");
        if (request.Plays.Any(p => found[p.PlayId].Version != p.ExpectedVersion)) throw new ProblemException(409, StalePlay);
        if (lines.Count == 0 && head is not { Lines.Count: > 0 }) throw new ProblemException(409, "This fill has no allocation to remove.");

        foreach (var line in lines)
        {
            var target = found[line.PlayId];
            if (target.TradingMode != TradingMode.Real || target.InstrumentSource != InstrumentSource.Venue || target.Origin != PlayOrigin.Planned ||
                target.ContractId != fill.ContractId || target.AccountId != fill.AccountId)
                throw new ProblemException(409, "Only planned venue Plays on the fill's account and instrument take a part of it.");
            if (line.Role == AllocationRole.Entry && !PlayDocuments.Read(target.Plan).Entries.Any(e => e.Id == line.EntryId))
                throw new ProblemException(400, $"Choose an entry of {Title(target)}'s plan.");
        }
        var requested = lines.Select(l => new AllocationLineRequest(l.PlayId, found[l.PlayId].Direction, l.Role, l.EntryId, l.Quantity)).ToList();
        var after = lines.Count == 0 ? [] : FillAllocation.Preview(fill, reason, request.Note, requested);
        foreach (var line in after)
        {
            var target = found[line.PlayId];
            // A Closed Play keeps its line exactly, so it stays closed; any other Play takes a part only while it can.
            if (before.FirstOrDefault(b => b.PlayId == line.PlayId) is { } kept && kept.SameAs(line) && target.Status == PlayStatus.Closed) continue;
            var allowed = line.Role == AllocationRole.Exit ? target.Status is PlayStatus.Open or PlayStatus.Unresolved
                : target.Status is PlayStatus.Planned or PlayStatus.Paused or PlayStatus.Open;
            if (!allowed) throw new ProblemException(409, line.Role == AllocationRole.Exit
                ? $"{Title(target)} is {PlayMapping.StatusName(target.Status)}; only an open or unresolved Play takes an exit part."
                : $"{Title(target)} is {PlayMapping.StatusName(target.Status)}; only a planned, paused or open Play takes an entry part.");
        }
        foreach (var line in before.Where(b => found[b.PlayId].Status is PlayStatus.Closed or PlayStatus.Cancelled))
            if (after.FirstOrDefault(a => a.PlayId == line.PlayId) is not { } kept || !kept.SameAs(line))
                throw new ProblemException(409, $"{Title(found[line.PlayId])} is closed, so its part of this fill stays as it is.");

        // The order: retained, and linked (if at all) to a Play on the lines in a matching role.
        var order = await store.OrderAsync(accountId, fill.ContractId, fill.ExternalOrderId, ct)
            ?? throw new ProblemException(409, "This fill's order is not retained, so the fill cannot be allocated. Check the venue first.");
        var holder = (await store.LinksAsync(accountId, [order.Id], [], ct)).FirstOrDefault(l => l.State == OrderLinkState.Linked);
        // Sol round 1: an order another of whose fills opened a Play through an allocation is split. Its fills count only
        // through allocations, so its link decides nothing, and only its later opening executions may take entries alone.
        var siblings = await store.FillsAsync(accountId, [OrderKey.Of(order)], ct);
        var siblingAllocations = await store.AllocationsAsync(accountId, [], siblings.Where(f => f.Id != fill.Id).Select(f => f.Id).ToHashSet(), ct);
        var split = siblingAllocations.Any(a => a.Allocation.Lines.Any(l => l.Role == AllocationRole.Entry) &&
            a.Allocation.Lines.Any(l => l.Role == AllocationRole.Exit));
        // Later entry-only allocations depend on a flip splitting this order. Removing its last split would leave those
        // entries counted without the condition that allowed them and make the order's linked fills ambiguous again.
        if (head is { Lines.Count: > 0 } && head.Lines.Any(l => l.Role == AllocationRole.Entry) &&
            head.Lines.Any(l => l.Role == AllocationRole.Exit) &&
            after.All(l => l.Role != AllocationRole.Entry) && !split &&
            siblingAllocations.Any(a => a.Allocation.Lines.Count > 0 && a.Allocation.Lines.All(l => l.Role == AllocationRole.Entry)))
            throw new ProblemException(409, "This flip still has later allocated entries on its order. Remove those allocations first.");
        if (after.Count > 0 && after.All(l => l.Role == AllocationRole.Entry) && !split)
            throw new ProblemException(409, "Entries alone are only for a later execution of an order a flip split; split a flip into an exit and an entry.");
        if (holder is not null && after.Count > 0 && !split)
        {
            var line = after.FirstOrDefault(l => l.PlayId == holder.PlayId) ?? throw new ProblemException(409,
                $"Order {order.ExternalOrderId} is linked to a Play that is not on the lines. Put that Play on the lines, or unlink the order first.");
            if ((line.Role == AllocationRole.Entry) != (holder.Role == OrderLinkRole.Entry))
                throw new ProblemException(409, $"Order {order.ExternalOrderId} is linked as {(holder.Role == OrderLinkRole.Entry ? "an entry" : "an exit")}, so its Play's line is {(holder.Role == OrderLinkRole.Entry ? "an entry" : "an exit")}.");
        }
        if (!involved.Contains(routePlay.Id) && holder?.PlayId != routePlay.Id)
            throw new ProblemException(409, "This fill is not this Play's. Allocate it from a Play on its lines.");

        // A flip's exit closes its Play exactly: what its other counted fills entered minus what they exited.
        var flipExit = after.FirstOrDefault(l => l.Role == AllocationRole.Exit && after.Any(a => a.Role == AllocationRole.Entry));
        if (flipExit is not null)
        {
            var exitPlay = found[flipExit.PlayId];
            var open = OpenWithout((await LedgersAsync(store, accountId, [exitPlay.Id], ct))[exitPlay.Id], exitPlay, fill.Id);
            if (open != ExactAmount.From(flipExit.Quantity))
                throw new ProblemException(409, $"A flip's exit closes {Title(exitPlay)} exactly: its open quantity without this fill is {open}.");
        }

        var now = time.GetUtcNow();
        if (head is null)
        {
            (head, var first) = FillAllocation.Create(fill, reason, request.Note, requested, now);
            store.Add(head);
            store.Add(first);
        }
        else store.Add(lines.Count == 0 ? head.Remove(reason, request.Note, now) : head.Replace(fill, reason, request.Note, requested, now));
        // A Play whose part changed has new facts, so a new version; a Play whose line stays (a Closed one) keeps its own.
        foreach (var id in involved)
        {
            var was = before.FirstOrDefault(l => l.PlayId == id);
            var current = head.Lines.FirstOrDefault(l => l.PlayId == id);
            if (was is null || current is null || !was.SameAs(current)) found[id].RecordFillAllocation(now);
        }
        await store.SaveAsync(ct);

        // The final ledger: no Open or Unresolved Play is left without a counted entry (a removed flip entry would strand it).
        var ledgers = await LedgersAsync(store, accountId, involved, ct);
        foreach (var id in involved.Where(id => found[id].Status is PlayStatus.Open or PlayStatus.Unresolved))
        {
            var side = found[id].Direction == "short" ? ExecutionFacts.Sell : ExecutionFacts.Buy;
            if (!ledgers[id].Any(f => f.Role == OrderLinkRole.Entry && !ExecutionIntegrity.Contradicts(OrderLinkRole.Entry, side, f.Fill)))
                throw new ProblemException(409, $"This would leave {Title(found[id])} open without an entry fill.");
        }
        // The existing settlement path: Planned or Paused → Open from an entry line, Open or Unresolved → Closed once settled.
        await ApplyTransitionsAsync(plays, store, time, accountId, active.Where(p => involved.Contains(p.Id)).ToList(), ct);
        await store.SaveAsync(ct);
        return head;
    }

    private static readonly JsonSerializerOptions HashJson = new(JsonSerializerDefaults.Web);

    private static string Hash(object payload) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, HashJson))));
}
