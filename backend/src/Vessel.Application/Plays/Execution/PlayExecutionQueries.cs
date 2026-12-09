using System.Numerics;
using Vessel.Application.Common;
using Vessel.Application.Sizing;
using Vessel.Application.Venues;
using Vessel.Application.Credentials;
using Vessel.Domain.Accounts;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Domain.Common;
using static Vessel.Application.Plays.Execution.PlaySettlement;

namespace Vessel.Application.Plays.Execution;

/// <summary>
/// The execution reads of a real Play: its execution view (linked and suggested orders, the orders offered to it, totals,
/// entry progress, the receipt, shared fills, venue position, risk and funding), further pages of its allocated fills and
/// its link record. Reads only; nothing is written and nothing is sent to the venue.
/// </summary>
public sealed class PlayExecutionQueries(IPlayStore plays, IPlayExecutionStore store, IVenueRegistry venues, TimeProvider time,
    IAccountCredentialReader credentials, PlayExecutionOptions executionOptions, Activity.ActivityService activity)
{
    private const int MaxUnlinkedOrders = 20;
    /// <summary>Earlier orders checked for compatibility, newest first, bounding the fills read for them.</summary>
    private const int MaxEarlierScan = 200;
    private static readonly OrderLinkRole[] OfferedRoles = [OrderLinkRole.Entry, OrderLinkRole.Stop, OrderLinkRole.Target, OrderLinkRole.Exit];
    private const string Notice = "Orders and fills come from the venue and link to this play by order ID. " +
        "Price touches are never treated as fills. Quantities are base units from linked fills; closed PnL and fees are as the venue reports them.";

    public async Task<PlayExecutionDto> GetAsync(Guid playId, CancellationToken ct)
    {
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual order linking.");
        var account = await store.AccountAsync(play.AccountId, ct);
        var mine = (await store.PlayLinksAsync(play.AccountId, play.Id, ct)).Where(l => l.State is not (OrderLinkState.Dismissed or OrderLinkState.Rejected)).ToList();
        // Linked to any Play of the account, also closed ones: such an order is never offered again.
        var linkedOrders = await store.LinkedOrderIdsAsync(play.AccountId, ct);
        var mineOrders = mine.Select(l => l.ImportedOrderId).ToHashSet();
        // This Play's linked and suggested orders (on any contract), plus its contract's orders placed since a bounded lookback
        // before it was created: the earlier ones are only offered to the owner (Phase 2, item 4), never matched.
        var earliest = play.CreatedAtUtc - executionOptions.EarlierOrderLookback;
        var loaded = await store.OrdersAsync(play.AccountId, mineOrders, play.ContractId is null
            ? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal) { [play.ContractId] = earliest }, ct);
        var orders = loaded.ToDictionary(o => o.Id);
        var mineLoaded = mineOrders.Where(orders.ContainsKey).Select(id => orders[id]).ToList();
        var fills = FillsByOrder(mineLoaded, await store.FillsAsync(play.AccountId, mineLoaded.Select(OrderKey.Of).ToList(), ct));
        var linked = mine.Where(l => l.State == OrderLinkState.Linked)
            .OrderBy(l => l.Role).ThenBy(l => l.EntryId).ThenBy(l => l.LevelId).ThenBy(l => External(orders, l)).ToList();
        // An Unresolved Play is never offered orders (1.3a); it takes a link only after a return to Open.
        var suggestions = play.Status == PlayStatus.Unresolved ? [] :
            mine.Where(l => l.State == OrderLinkState.Suggested && !linkedOrders.Contains(l.ImportedOrderId)).ToList();
        // Cancelled orders that never filled cannot be part of the play, so only live or filled ones are offered.
        var offered = play.ContractId is null ? [] : loaded
            .Where(o => o.ContractId == play.ContractId && o.PlacedAtUtc >= earliest && !linkedOrders.Contains(o.Id) &&
                o.Status is "open" or "filled" or "triggered").OrderByDescending(o => o.PlacedAtUtc).ToList();
        var plan = PlayDocuments.Read(play.Plan);
        // Each offered order states the roles the link endpoint would accept (Sol round 1 on #43), so the panel never offers
        // one that a retained fill contradicts. Sol round 1 on #37: an earlier order is offered only when some role accepts
        // it, checked before the cap, so unusable orders cannot crowd out the fast entry. Its price is not required to
        // match: a market entry rarely fills at the planned price, and the owner decides.
        var after = offered.Where(o => o.PlacedAtUtc >= play.CreatedAtUtc).Take(MaxUnlinkedOrders).ToList();
        var before = offered.Where(o => o.PlacedAtUtc < play.CreatedAtUtc).Take(MaxEarlierScan).ToList();
        var candidates = after.Concat(before).ToList();
        var candidateFills = (candidates.Count == 0 ? [] : await store.FillsAsync(play.AccountId, candidates.Select(OrderKey.Of).ToList(), ct))
            .ToLookup(OrderKey.Of);
        List<string> Roles(ImportedOrder o, IEnumerable<OrderLinkRole> roles) =>
            roles.Where(role => ExecutionIntegrity.RoleConflict(role, plan, o, candidateFills[OrderKey.Of(o)]) is null).Select(Name).ToList();
        var unlinked = after.Select(o => OrderDto(o) with { Roles = Roles(o, OfferedRoles) }).ToList();
        var earlier = before.Select(o => (Order: o, Roles: Roles(o, OfferedRoles))).Where(x => x.Roles.Any(role => role != "exit"))
            .Take(MaxUnlinkedOrders).Select(x => OrderDto(x.Order) with { Roles = x.Roles }).ToList();

        var revisions = await plays.RevisionsAsync(play.Id, ct);
        // Owner-confirmed allocations (Phase 2, item 11): an allocated fill counts only through this Play's own line.
        var allocations = await store.AllocationsAsync(play.AccountId, [play.Id], LinkedFillIds(linked, fills), ct);
        var own = PlayFills(play.Id, linked, fills, allocations);
        var settlement = Settle(plan, linked, orders, fills, own, FillAllocations.Incomplete(play.Id, allocations),
            play.Origin == PlayOrigin.Retrospective, FillAllocations.Unallocated(play.Id, allocations));
        var entered = settlement.Entered;
        var exited = settlement.Exited;
        var open = entered - exited;
        var all = settlement.Counted.Select(f => f.Fill).ToList();
        // The venue's average-cost P&L of a shared fill cannot be split, so a Play with an allocated fill has no venue result.
        var notAllocated = settlement.All.Any(f => f.Allocated);
        // The scored venue basis and the Play-local basis side by side. The local result reads the same facts sizing and
        // Review read: every linked fill and the orders known to be missing executions.
        var venueNet = PlayOutcomeCalculator.VenueNet(all);
        var local = PlayLocalResult.From(new ClosedPlayFacts(play, [], settlement.All, settlement.Incomplete),
            venues.Descriptor(play.VenueId)?.QuoteAsset);
        // A line of a fill whose fee is unknown carries no fee amount; it is left out rather than added as zero.
        var feeFills = settlement.Counted.Where(f => !f.Allocated || FillAllocation.FeeKnown(f.Fill)).Select(f => f.Fill).ToList();
        var totals = new ExecutionTotalsDto(entered.ToString(), exited.ToString(), open.Units.Sign > 0 ? open.ToString() : "0",
            // An allocated portion carries no venue closed P&L (FillAllocation.Portion), so a sum over it would read as complete.
            notAllocated ? null : all.Aggregate(default(ExactAmount), (sum, f) => sum + ExactAmount.From(f.ClosedPnlUsd)).ToString(), PnlBasis(all),
            feeFills.GroupBy(f => f.FeeToken).OrderBy(g => g.Key).Select(g => new FeeTotalDto(g.Key,
                g.Aggregate(default(ExactAmount), (sum, f) => sum + ExactAmount.From(f.Fee)).ToString())).ToList())
        {
            VenueNetUsd = !notAllocated && venueNet.FeesComplete ? venueNet.Net.ToString() : null,
            Local = local.ToDto(!notAllocated && venueNet.FeesComplete ? venueNet.Net : null),
            VenueNotAllocated = notAllocated,
        };
        var entries = plan.Entries.Select(entry =>
        {
            var entryLinks = linked.Where(l => l.Role == OrderLinkRole.Entry && l.EntryId == entry.Id).ToList();
            var filled = own.Where(f => f.Role == OrderLinkRole.Entry && f.EntryId == entry.Id).Select(f => f.Fill)
                .Where(f => !ExecutionIntegrity.Contradicts(OrderLinkRole.Entry, settlement.EntrySide, f)).ToList();
            var quantity = ExecutionIntegrity.Quantity(filled);
            var notional = filled.Aggregate(BigInteger.Zero, (sum, f) => sum + ExactAmount.Product(f.Price, f.Quantity));
            var planned = PlayReceipts.Planned(play, revisions, entry.Id, filled.Count == 0 ? null : filled.Min(f => f.OccurredAtUtc));
            return new EntryProgressDto(entry.Id, quantity.ToString(), quantity.Units.Sign > 0 ? ExactAmount.Average(notional, quantity) : null,
                entryLinks.Count(l => orders.TryGetValue(l.ImportedOrderId, out var o) && o.Status == "open") +
                // An order that opened this entry through an allocation and still rests counts as a resting entry order.
                allocations.Where(a => a.Order is { Status: "open" } && a.Allocation.Lines.Any(l => l.PlayId == play.Id && l.Role == AllocationRole.Entry &&
                    l.EntryId == entry.Id)).Select(a => a.Order!.Id).Distinct().Count())
            {
                PlannedPrice = planned.Price, PlannedQuantity = planned.Quantity, PlanRevision = planned.Revision,
            };
        }).ToList();
        // A suggestion says "another play" only when another active Play is offered the same order (1.6d).
        var elsewhere = await store.SuggestedElsewhereAsync(play.AccountId, play.Id, suggestions.Select(l => l.ImportedOrderId).ToHashSet(), ct);
        OrderLinkDto Link(PlayOrderLink link) => new(link.Id, Name(link.Role), link.EntryId, link.LevelId, Name(link.State), Name(link.Source),
            orders.TryGetValue(link.ImportedOrderId, out var order) ? OrderDto(order) : null, ExecutionIntegrity.Quantity(fills[link.ImportedOrderId]).ToString(),
            fills[link.ImportedOrderId].OrderBy(f => f.OccurredAtUtc).Select(FillDto).ToList());
        var reason = UntrackedReason(play, account, account is null ? null : venues.Descriptor(account.VenueId));
        if (reason is null && account is { IsEnabled: true } && play.Status is not (PlayStatus.Closed or PlayStatus.Cancelled))
            reason = await CredentialReasonAsync(account, ct);
        var risk = RiskScope(plan, own, settlement.EntrySide, open.Units.Sign <= 0 && exited.Units.Sign > 0);
        var shared = await SharedFillsAsync(play, linked, fills, own, allocations, settlement, 0, offer: true, ct);
        return new PlayExecutionDto(play.Id, PlayMapping.StatusName(play.Status), reason is null, reason, account?.LastSyncedAtUtc,
            totals, entries, linked.Select(Link).ToList(),
            suggestions.Select(l => Link(l) with { OtherPlay = elsewhere.Contains(l.ImportedOrderId) }).ToList(), unlinked, Notice, settlement.Problems)
        {
            Receipt = PlayReceipts.Build(new ClosedPlayFacts(play, revisions, settlement.All, settlement.Incomplete), time.GetUtcNow()),
            EarlierOrders = earlier,
            SharedFills = shared.Items,
            AllocationPlays = shared.Plays,
            SharedFillCount = shared.Total,
            SharedFillsNextOffset = shared.NextOffset,
            VenuePosition = play.ContractId is null || risk is not { } at ? null
                : await store.PositionAsync(play.AccountId, play.ContractId, at.Native, at.Direction, ct),
            RiskAtFirstFill = play.ContractId is not null && risk is { First: { } first } scope
                ? await store.RiskSinceAsync(play.AccountId, play.ContractId, scope.Native, scope.Direction, first, scope.Until, ct) : null,
            Funding = await FundingAsync(play, plan, settlement, account, ct),
        };
    }

    /// <summary>
    /// Phase 2, item 9b: settled funding beside the Play, shown only with proven sole exposure (<see cref="PlayFunding"/>).
    /// It reads the account's Activity aggregate and the store's evidence, never a venue, and changes no result.
    /// </summary>
    private async Task<PlayFundingDto?> FundingAsync(Play play, PlayPlanDocument plan, Settlement settlement, Account? account, CancellationToken ct)
    {
        if (!PlayFunding.Applies(play, plan, settlement.All)) return null;
        if (venues.Funding(play.VenueId) is null) return PlayFunding.NotRead;
        if (account is not { IsEnabled: true }) return PlayFunding.Disabled;
        // Phase 2, item 11: a Play with a part of an allocated fill shared that position, whatever Activity's links say. A
        // flip's entry Play has no linked fill in Activity at all, so this also answers it.
        if (settlement.All.Any(f => f.Allocated)) return PlayFunding.SplitFill;
        // The aggregate and the evidence must be at one facts revision (Sol round 1 on 9b); a change between them is read
        // once more, then reads as changing.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var summaries = await activity.ReadSummariesAsync(account.Id, TradingMode.Real, ct);
            if (PlayFunding.Request(play, summaries) is not { } request) continue;
            if (await store.FundingEvidenceAsync(request, ct) is not { } evidence) return PlayFunding.NoLedger;
            if (PlayFunding.Evaluate(play, plan, summaries, evidence) is var result && result != PlayFunding.Changing) return result;
        }
        return PlayFunding.Changing;
    }

    /// <summary>
    /// Which venue position is the Play's (Sol round 1 on #41): its direction, the one native market its linked fills name
    /// (null when they name none), its first entry fill and, once flat, its last fill. Null when the fills name several
    /// native markets, so attribution stays unknown.
    /// </summary>
    private static (int Direction, string? Native, DateTimeOffset? First, DateTimeOffset? Until)? RiskScope(PlayPlanDocument plan,
        List<PlayFill> own, string entrySide, bool closed)
    {
        var natives = own.Select(f => f.Fill.VenueContractId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (natives.Count > 1) return null;
        return (plan.Direction == "long" ? 1 : -1, natives.SingleOrDefault(), FirstEntryFill(own, entrySide),
            closed && own.Count > 0 ? own.Max(f => f.Fill.OccurredAtUtc) : null);
    }


    /// <summary>Allocated fills per page, and fills offered for a new allocation (the first page only).</summary>
    public const int MaxSharedFills = 20;
    /// <summary>Plays that may take a new line, listed with each page; the Plays already on the page's lines come too.</summary>
    public const int MaxCandidatePlays = 200;
    private const string SharedExit = "shared-exit", FlipSplit = "flip", EntrySplit = "entry";

    private sealed record SharedFillsPage(List<AllocatableFillDto> Items, List<AllocationPlayDto> Plays, int Total, int? NextOffset);

    /// <summary>
    /// The fills the owner may split from this Play's panel (Phase 2, item 11), and the Plays their lines may name. Its
    /// allocated fills come newest first, a page of <see cref="MaxSharedFills"/> from <paramref name="offset"/> with their total
    /// (Sol round 1: every one stays reachable). With <paramref name="offer"/> come the fills offered for a new allocation:
    /// while it is Open or Unresolved, the exit fills of its linked orders when its exits exceed its entries and the unallocated
    /// flips that close its direction after its first entry; while it can take an entry, the unallocated executions of an
    /// order that opened it through an allocation. Read-only.
    /// </summary>
    private async Task<SharedFillsPage> SharedFillsAsync(Play play, IReadOnlyCollection<PlayOrderLink> linked, ILookup<Guid, ImportedFill> fills,
        IReadOnlyCollection<PlayFill> own, IReadOnlyCollection<AllocatedFill> allocations, Settlement settlement, int offset, bool offer,
        CancellationToken ct)
    {
        if (play.InstrumentSource != InstrumentSource.Venue || play.ContractId is null || play.Origin != PlayOrigin.Planned ||
            play.Status == PlayStatus.Draft) return new([], [], 0, null);
        var mine = allocations.Where(a => a.Allocation.Lines.Count > 0 && (a.Allocation.Lines.Any(l => l.PlayId == play.Id) ||
            linked.Any(l => fills[l.ImportedOrderId].Any(f => f.Id == a.Fill.Id))))
            .OrderByDescending(a => a.Fill.OccurredAtUtc).ThenBy(a => a.Fill.Id).ToList();
        var page = mine.Skip(offset).Take(MaxSharedFills).ToList();
        var offered = new List<(ImportedFill Fill, string Kind)>();
        if (offer && play.Status is PlayStatus.Open or PlayStatus.Unresolved)
        {
            var taken = mine.Select(a => a.Fill.Id).ToHashSet();
            // Exits of its own linked orders that exceed its entries are the shared close a line can split.
            if (settlement.Exited.CompareTo(settlement.Entered) > 0)
                offered.AddRange(linked.Where(l => l.Role != OrderLinkRole.Entry).SelectMany(l => fills[l.ImportedOrderId])
                    .Where(f => f.Side != settlement.EntrySide && !taken.Contains(f.Id) && f.PositionEffect is ExecutionFacts.Close or ExecutionFacts.Unknown)
                    .Select(f => (f, SharedExit)));
            // A flip closes this Play and opens another: from its own linked orders, or any unallocated flip after its first entry.
            offered.AddRange(linked.Where(l => l.Role != OrderLinkRole.Entry).SelectMany(l => fills[l.ImportedOrderId])
                .Where(f => f.PositionEffect == ExecutionFacts.Flip && f.Side != settlement.EntrySide && !taken.Contains(f.Id)).Select(f => (f, FlipSplit)));
            if (FirstEntryFill(own, settlement.EntrySide) is { } first)
                offered.AddRange((await store.FlipFillsAsync(play.AccountId, play.ContractId, Opposite(settlement.EntrySide), first, MaxSharedFills, ct))
                    .Select(f => (f, FlipSplit)));
        }
        // Sol round 1 on item 11: an order that opened this Play through an allocation may execute again; that execution counts
        // for no Play until the owner allocates it, so it is offered here as an entry.
        var opening = allocations.Where(a => a.Splits && a.UnallocatedOrderFills > 0 && a.Order is not null &&
            a.Allocation.Lines.Any(l => l.PlayId == play.Id && l.Role == AllocationRole.Entry)).Select(a => a.Order!).DistinctBy(o => o.Id).ToList();
        if (offer && opening.Count > 0 && play.Status is PlayStatus.Planned or PlayStatus.Paused or PlayStatus.Open)
        {
            var later = await store.FillsAsync(play.AccountId, opening.Select(OrderKey.Of).ToList(), ct);
            var current = (await store.AllocationsAsync(play.AccountId, [], later.Select(f => f.Id).ToHashSet(), ct))
                .Where(a => a.Allocation.Lines.Count > 0).Select(a => a.Fill.Id).ToHashSet();
            offered.AddRange(later.Where(f => !current.Contains(f.Id) && f.Side == settlement.EntrySide &&
                f.PositionEffect is ExecutionFacts.Open or ExecutionFacts.Unknown).Select(f => (f, EntrySplit)));
        }
        offered = offered.DistinctBy(x => x.Fill.Id).OrderByDescending(x => x.Fill.OccurredAtUtc).ThenBy(x => x.Fill.Id).Take(MaxSharedFills).ToList();
        int? next = offset + page.Count < mine.Count ? offset + page.Count : null;
        if (page.Count == 0 && offered.Count == 0) return new([], [], mine.Count, next);
        // A removed allocation keeps its revision, which the next request expects.
        var removed = offered.Count == 0 ? [] : (await store.AllocationsAsync(play.AccountId, [], offered.Select(x => x.Fill.Id).ToHashSet(), ct))
            .ToDictionary(a => a.Fill.Id, a => a.Allocation.Revision);

        // Plays a line may name: the account's planned venue Plays on this contract that can take a part (at most
        // MaxCandidatePlays, oldest first), this Play, and every Play on the page's lines whatever its status.
        var named = page.SelectMany(a => a.Allocation.Lines.Select(l => l.PlayId)).Append(play.Id).ToHashSet();
        var found = await store.AllocationCandidatesAsync(play.AccountId, play.ContractId, named, ct);
        var candidates = found.Where(p => !named.Contains(p.Id)).OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id).Take(MaxCandidatePlays)
            .Concat(found.Where(p => named.Contains(p.Id))).OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id).ToList();
        var titles = candidates.ToDictionary(p => p.Id, p => p.Title);
        // Each fill's open quantities are for the Plays that may close part of it: of the direction it closes and open or
        // unresolved, or already on its exit lines.
        List<Play> Closers(ImportedFill fill, FillAllocation? allocation) => candidates.Where(p =>
            p.Direction == (fill.Side == ExecutionFacts.Sell ? "long" : "short") && p.Status is PlayStatus.Open or PlayStatus.Unresolved ||
            allocation?.Lines.Any(l => l.PlayId == p.Id && l.Role == AllocationRole.Exit) == true).ToList();
        var rows = page.Select(a => (a.Fill, Kind: a.Splits ? a.Allocation.Lines.Any(l => l.Role == AllocationRole.Exit) ? FlipSplit : EntrySplit : SharedExit,
                Allocation: (FillAllocation?)a.Allocation, a.Allocation.Revision))
            .Concat(offered.Select(x => (x.Fill, x.Kind, Allocation: (FillAllocation?)null, Revision: removed.GetValueOrDefault(x.Fill.Id)))).ToList();
        var ledgers = await LedgersAsync(store, play.AccountId, rows.SelectMany(r => Closers(r.Fill, r.Allocation)).Select(p => p.Id).Distinct().ToList(), ct);
        AllocatableFillDto Dto(ImportedFill fill, string kind, FillAllocation? allocation, int revision) =>
            new(fill.Id, kind, FillDto(fill), fill.ExternalOrderId, revision, allocation is null ? null : FillAllocations.ReasonName(allocation.Reason),
                allocation?.Note, allocation?.UpdatedAtUtc, allocation?.Lines.OrderBy(l => l.Role).ThenBy(l => l.PlayId.ToString("D"), StringComparer.Ordinal)
                    .Select(l => new FillAllocationLineDto(l.PlayId, titles.GetValueOrDefault(l.PlayId, ""), FillAllocations.RoleName(l.Role), l.EntryId,
                        ExactDecimal.Format(l.Quantity), ExactDecimal.Format(l.Fee),
                        l.TookRemainder ? ExactDecimal.Format(allocation!.FeeRemainder) : null)).ToList() ?? [],
                Closers(fill, allocation).Select(p => new AllocationOpenDto(p.Id, OpenWithout(ledgers[p.Id], p, fill.Id).ToString())).ToList());
        return new(rows.Select(r => Dto(r.Fill, r.Kind, r.Allocation, r.Revision)).ToList(),
            candidates.Select(p => new AllocationPlayDto(p.Id, p.Title, p.Direction, PlayMapping.StatusName(p.Status), p.Version,
                PlayDocuments.Read(p.Plan).Entries.Select(e => e.Id).ToList())).ToList(), mine.Count, next);
    }

    /// <summary>
    /// A further page of this Play's allocated fills (Sol round 1 on item 11), newest first from <paramref name="offset"/>,
    /// with the Plays their lines name and may name: every allocation stays reachable for editing however many there are.
    /// Real-only; nothing is offered here.
    /// </summary>
    public async Task<SharedFillsPageDto> SharedFillsAsync(Guid playId, int offset, CancellationToken ct)
    {
        if (offset < 0) throw new ProblemException(400, "The offset is a whole number from 0.");
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        play.RequireReal("Paper Plays use explicit simulated executions, not actual fills.");
        var links = (await store.PlayLinksAsync(play.AccountId, play.Id, ct)).Where(l => l.State == OrderLinkState.Linked).ToList();
        var orders = (await store.OrdersAsync(play.AccountId, links.Select(l => l.ImportedOrderId).ToHashSet(), NoContracts, ct)).ToDictionary(o => o.Id);
        var fills = FillsByOrder(orders.Values, await store.FillsAsync(play.AccountId, orders.Values.Select(OrderKey.Of).ToList(), ct));
        var allocations = await store.AllocationsAsync(play.AccountId, [play.Id], LinkedFillIds(links, fills), ct);
        var own = PlayFills(play.Id, links, fills, allocations);
        var settlement = Settle(PlayDocuments.Read(play.Plan), links, orders, fills, own, FillAllocations.Incomplete(play.Id, allocations),
            play.Origin == PlayOrigin.Retrospective, FillAllocations.Unallocated(play.Id, allocations));
        var page = await SharedFillsAsync(play, links, fills, own, allocations, settlement, offset, offer: false, ct);
        return new(page.Items, page.Plays, page.Total, offset, page.NextOffset);
    }

    private static string Opposite(string side) => side == ExecutionFacts.Buy ? ExecutionFacts.Sell : ExecutionFacts.Buy;

    /// <summary>Why the play cannot be tracked at the venue, or null when it can.</summary>
    public static string? UntrackedReason(Play play, Account? account, VenueDescriptor? venue) =>
        play.Status == PlayStatus.Draft ? "Plan the play to start tracking venue orders."
        : play.Status is PlayStatus.Closed or PlayStatus.Cancelled ? null
        : play.InstrumentSource != InstrumentSource.Venue || play.ContractId is null ? "Manual instruments are not tracked at a venue."
        : account is null || venue is not { Capabilities.Orders: true } ? "Orders are only tracked at venues that provide them."
        : !account.IsEnabled ? "Enable the account to track its orders."
        : account.SourceId is null ? "The account needs a source identity to track its orders."
        : null;

    /// <summary>The status path checks credential metadata only, without the account lock or decryption.</summary>
    private async Task<string?> CredentialReasonAsync(Account account, CancellationToken ct) =>
        venues.Descriptor(account.VenueId)?.Capabilities.ReadOnlyCredential == true &&
        !await credentials.IsUsableAsync(account, ct)
            ? "Add or renew a read-only token to track orders." : null;

    /// <summary>The basis shared by every fill, "mixed" if they differ, or gross when there are none.</summary>
    private static string PnlBasis(List<ImportedFill> fills) =>
        fills.Select(f => f.PnlBasis).Distinct().ToList() is [var only] ? only : fills.Count == 0 ? ExecutionFacts.PnlGross : "mixed";

    /// <summary>Every retained link of a real Play, in any state, in creation order (Phase 2, item 5c).</summary>
    public async Task<IReadOnlyList<LinkRecordDto>> LinkRecordAsync(Guid playId, CancellationToken ct)
    {
        var play = await plays.FindAsync(playId, ct) ?? throw new ProblemException(404, "Play not found.");
        if (play.TradingMode != TradingMode.Real) throw new ProblemException(404, "Play not found.");
        var links = await store.PlayLinksAsync(play.AccountId, play.Id, ct);
        var orders = (await store.OrdersAsync(play.AccountId, links.Select(l => l.ImportedOrderId).ToHashSet(),
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal), ct)).ToDictionary(o => o.Id);
        return links.OrderBy(l => l.CreatedAtUtc).ThenBy(l => l.Id).Select(l => new LinkRecordDto(l.Id, Name(l.Role), l.EntryId, l.LevelId,
            Name(l.State), Name(l.Source), orders.GetValueOrDefault(l.ImportedOrderId)?.ExternalOrderId,
            orders.GetValueOrDefault(l.ImportedOrderId)?.ContractId, l.CreatedAtUtc, l.UpdatedAtUtc)).ToList();
    }
}
