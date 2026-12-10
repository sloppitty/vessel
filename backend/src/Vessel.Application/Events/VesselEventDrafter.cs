using System.Text.Json;
using System.Text.Json.Serialization;
using Vessel.Application.Common;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Domain.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Application.Events;

/// <summary>The one event serialization policy: web casing, and an absent value is an explicit null.</summary>
public static class VesselEventSerialization
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}

/// <summary>
/// The unit's run as its drafts carry it: the run ID, its trigger (<c>owner</c> or <c>monitor</c>), when the unit
/// detected the changes, and the timeliness rule (late when detection lags the source time by more than the monitor allows).
/// </summary>
public sealed record VesselEventDraftContext(Guid RunId, string Trigger, DateTimeOffset DetectedAt,
    Func<DateTimeOffset, DateTimeOffset, string> Timeliness);

/// <summary>
/// One state change of a Play order link in this unit (added, modified in state or source, or deleted): the link as it was
/// saved, its state on each side (<c>unlinked</c> once deleted) and when it changed.
/// </summary>
public sealed record OrderLinkChange(Guid ChangeId, Guid LinkId, Guid AccountId, Guid PlayId, Guid ImportedOrderId,
    OrderLinkRole Role, string? EntryId, string? LevelId, string? Previous, string Current,
    OrderLinkSource Source, DateTimeOffset OccurredAt);

/// <summary>A linked order whose fills this unit may announce: its linked link, the order, the Play and the order's fills.</summary>
public sealed record LinkedOrderFills(PlayOrderLink Link, ImportedOrder Order, Play Play, IReadOnlyList<ImportedFill> Fills);

/// <summary>
/// The event rules of mutation capture: from the changes a unit saved (link changes, fills of linked orders, Play status
/// changes) and the facts behind them, which event each one is, its severity, dedup key, source time, relevance and data.
/// Pure: the store reads the facts, claims fill identities and persists the drafts in the order it is given them.
/// </summary>
public static class VesselEventDrafter
{
    /// <summary>
    /// <c>link.needs-confirmation</c> for a suggestion, else <c>execution.link-changed</c>. <paramref name="finalState"/> is the
    /// link's state at the end of the unit (null once deleted): a change it no longer shows is superseded.
    /// </summary>
    public static VesselEventDraft LinkChanged(OrderLinkChange link, ImportedOrder order, string venueId, string? contractId,
        OrderLinkState? finalState, VesselEventDraftContext context)
    {
        var subject = new VesselEventSubject(link.AccountId, venueId, contractId, link.PlayId, link.EntryId, link.LevelId);
        var source = new VesselEventSource(link.Source == OrderLinkSource.Owner ? "owner" : context.Trigger, [order.ExternalOrderId]);
        var data = VesselEventSerialization.Element(VesselEventPayloads.LinkChanged(link.LinkId, link.Previous, link.Current, link.Role, link.Source));
        var relevance = (finalState?.ToString().ToLowerInvariant() ?? "unlinked") == link.Current ? "current" : "superseded";
        var timeliness = context.Timeliness(link.OccurredAt, context.DetectedAt);
        return link.Current == "suggested"
            ? new("link.needs-confirmation", context.RunId, $"link:{link.LinkId}:suggested", "warning",
                link.OccurredAt, context.DetectedAt, subject, source, data, timeliness, relevance)
            : new("execution.link-changed", context.RunId, $"link-change:{link.ChangeId}", "info",
                link.OccurredAt, context.DetectedAt, subject, source, data, timeliness, relevance);
    }

    /// <summary>
    /// The orders whose fills this unit may announce, once each, ordered by (account, external ID, contract): the orders of
    /// added fills, by their external identity, and the orders of changed links.
    /// </summary>
    public static List<OrderKey> AffectedOrders(IEnumerable<OrderKey> fillOrders, IEnumerable<ImportedOrder> linkOrders) =>
        fillOrders.Concat(linkOrders.Select(OrderKey.Of))
            .Distinct().OrderBy(x => x.AccountId).ThenBy(x => x.ExternalOrderId, StringComparer.Ordinal)
            .ThenBy(x => x.ContractId, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The fills an <c>execution.filled</c> event announces, in the order's fill order: those this unit newly claimed
    /// (<paramref name="claimed"/>, by reference) that occurred at or after the account's monitoring baseline and do not
    /// contradict the link's role. A retrospective Play links history, not a new watched execution, so it announces none.
    /// </summary>
    public static List<ImportedFill> AnnouncedFills(LinkedOrderFills order, IReadOnlySet<ImportedFill> claimed, DateTimeOffset baseline)
    {
        if (order.Play.Origin == PlayOrigin.Retrospective) return [];
        var announced = order.Fills.Where(f => claimed.Contains(f) && f.OccurredAtUtc >= baseline).ToList();
        if (announced.Count == 0) return announced;
        // Integrity rules match the existing lifecycle, not the venue's raw side vocabulary.
        var side = ExecutionIntegrity.EntrySide(PlayDocuments.Read(order.Play.Plan));
        announced.RemoveAll(f => ExecutionIntegrity.Contradicts(order.Link.Role, side, f));
        return announced;
    }

    /// <summary>
    /// <c>execution.filled</c> for <paramref name="announced"/> (not empty, from <see cref="AnnouncedFills"/>). Its dedup key
    /// names the order by internal ID (the external ID alone collides across contracts) and the cumulative counted quantity.
    /// </summary>
    public static VesselEventDraft Filled(LinkedOrderFills order, IReadOnlyList<ImportedFill> announced, string venueId,
        VesselEventDraftContext context)
    {
        var (link, imported, play, fills) = order;
        var side = ExecutionIntegrity.EntrySide(PlayDocuments.Read(play.Plan));
        var counted = fills.Where(f => !ExecutionIntegrity.Contradicts(link.Role, side, f)).ToList();
        var cumulative = VesselEventPayloads.CumulativeQuantity(counted);
        var occurred = announced.Max(f => f.OccurredAtUtc);
        var data = VesselEventSerialization.Element(VesselEventPayloads.Filled(link.Role, imported, announced, counted));
        return new("execution.filled", context.RunId, $"order:{link.AccountId}:{imported.Id}:filled:{cumulative}",
            link.Role == OrderLinkRole.Stop ? "warning" : "info", occurred, context.DetectedAt,
            new(link.AccountId, venueId, play.ContractId, play.Id, link.EntryId, link.LevelId),
            new(context.Trigger, [imported.ExternalOrderId],
                announced.Take(VesselEventPayloads.MaxSourceFillIds).Select(f => f.SourceFillId).ToArray()), data,
            context.Timeliness(occurred, context.DetectedAt), play.Status is PlayStatus.Closed or PlayStatus.Cancelled ? "superseded" : "current");
    }

    /// <summary>
    /// Issue #208: a unit's status changes in the order they happened, whatever order the save reported them in. Each
    /// Play's own changes follow its version, the strict order of its transitions (phase 1, 1.3a), so a Play that opens and
    /// closes in one unit opens first. Across Plays the earlier change comes first, ties broken by Play ID, so the order is
    /// deterministic. Each Play keeps the places that time order gives its changes and fills them in version order.
    /// </summary>
    public static List<PlayStatusChange> StatusChangeOrder(IEnumerable<PlayStatusChange> changes)
    {
        var byTime = changes.OrderBy(c => c.OccurredAtUtc).ThenBy(c => c.PlayId).ThenBy(c => c.PlayVersion ?? long.MinValue)
            .ThenBy(c => c.Id).ToList();
        var byVersion = byTime.GroupBy(c => c.PlayId).ToDictionary(g => g.Key,
            g => new Queue<PlayStatusChange>(g.OrderBy(c => c.PlayVersion ?? long.MinValue)));
        return byTime.Select(c => byVersion[c.PlayId].Dequeue()).ToList();
    }

    /// <summary>
    /// Whether a status change is drafted: Paper lifecycle and status history are retained, but actual-account events and
    /// notifications are not their transport.
    /// </summary>
    public static bool Drafts(Play play) => play.TradingMode == TradingMode.Real;

    /// <summary>The event type of a status change. An Unresolved Play that its fills settle closes like an Open one (1.3a).</summary>
    public static string StatusType(PlayStatusChange change) =>
        change.To == PlayStatus.Open && change.From is PlayStatus.Planned or PlayStatus.Paused ? "play.opened"
            : change.From is PlayStatus.Open or PlayStatus.Unresolved && change.To == PlayStatus.Closed ? "play.closed"
            : "play.status-changed";

    /// <summary>Whether drafting the change needs the Play's fill ledger: for its source time or for its closed result.</summary>
    public static bool NeedsLedger(Play play, PlayStatusChange change) =>
        LinkedSourceTime(play, change) || StatusType(change) == "play.closed" && play.InstrumentSource != InstrumentSource.Manual;

    /// <summary>Whether drafting the change needs the Play's manual executions: the closed result of a manual Play.</summary>
    public static bool NeedsManualExecutions(Play play, PlayStatusChange change) =>
        StatusType(change) == "play.closed" && play.InstrumentSource == InstrumentSource.Manual;

    /// <summary>
    /// <c>play.opened</c>, <c>play.closed</c> or <c>play.status-changed</c> for a Real Play's status change (see
    /// <see cref="Drafts"/>). <paramref name="ledger"/> is the Play's ledger when <see cref="NeedsLedger"/> holds, and
    /// <paramref name="manual"/> its manual executions when <see cref="NeedsManualExecutions"/> holds.
    /// </summary>
    public static VesselEventDraft StatusChanged(Play play, PlayStatusChange change, string venueId, PlayLedgerResult? ledger,
        IReadOnlyCollection<ManualExecution>? manual, VesselEventDraftContext context)
    {
        if (!Drafts(play)) throw new ArgumentException("Paper status changes are not drafted.", nameof(play));
        var type = StatusType(change);
        var key = type == "play.opened" ? $"play:{play.Id}:opened" : type == "play.closed"
            ? $"play:{play.Id}:closed" : $"status-change:{change.Id}";
        var (occurred, historical) = SourceTime(play, change, ledger);
        var data = type == "play.closed"
            ? VesselEventSerialization.Element(Closed(play, ledger, manual))
            : VesselEventSerialization.Element(VesselEventPayloads.StatusChanged(change));
        return new(type, context.RunId, key, change.From == PlayStatus.Paused && change.To == PlayStatus.Open ? "warning" : "info",
            occurred, context.DetectedAt, new(play.AccountId, venueId, play.ContractId, play.Id),
            new(historical ? VesselEventSources.History : context.Trigger), data,
            context.Timeliness(occurred, context.DetectedAt), play.Status == change.To ? "current" : "superseded");
    }

    private static bool LinkedSourceTime(Play play, PlayStatusChange change) =>
        play.InstrumentSource == InstrumentSource.Venue && change.Source == StatusChangeSource.Venue &&
        change.To is PlayStatus.Open or PlayStatus.Closed;

    /// <summary>
    /// The source time of a status change, and whether it is history. Mutations decide whether an event exists; linked facts
    /// only supply its source timestamp. Manual facts and owner lifecycle actions keep their action time, even when facts are
    /// backdated. Phase 2, item 6b: a change decided by a backfilled fill (the first entry for Open, the latest exit for
    /// Closed) happened in the past; its event is history, which no notification announces.
    /// </summary>
    public static (DateTimeOffset At, bool Historical) SourceTime(Play play, PlayStatusChange change, PlayLedgerResult? ledger)
    {
        var fallback = change.OccurredAtUtc;
        if (!LinkedSourceTime(play, change)) return (fallback, false);
        if (ledger is null) throw new ArgumentNullException(nameof(ledger), "A venue status change needs the Play's ledger.");
        var facts = ledger.Ledger.All;
        if (facts.Any(f => f.Fill.Quantity <= 0)) return (fallback, false);
        var side = ExecutionIntegrity.EntrySide(PlayDocuments.Read(play.Plan));
        var counted = ledger.Ledger.Counted(side);
        var entries = counted.Where(f => f.Role == OrderLinkRole.Entry).ToList();
        if (entries.Count == 0) return (fallback, false);
        if (change.To == PlayStatus.Open)
        {
            // A partial resting order is valid evidence. Known missing executions cannot establish the first fill.
            if (ledger.Orders.Any(o => o.Link.Role == OrderLinkRole.Entry && o.MissingExecutions)) return (fallback, false);
            var opened = entries.Min(f => f.Fill.OccurredAtUtc);
            var historical = entries.Where(f => f.Fill.OccurredAtUtc == opened).All(f => f.Fill.Backfilled);
            // An implausible future source timestamp is not evidence that a mutation happened in the future.
            return (opened <= fallback ? opened : fallback, historical);
        }
        if (ledger.Orders.Any(o => o.Link.Role == OrderLinkRole.Entry && o.Order is { Status: "open" })) return (fallback, false);
        // The same latest valid exit the outcome calculator scores, clamped to the detection time.
        var incomplete = ledger.IncompleteOrders.ToHashSet(StringComparer.Ordinal);
        if (PlayExitTime.LatestValidExit(new(play, [], facts, incomplete), fallback) is not { } exit) return (fallback, false);
        var deciding = counted.Where(f => f.Role != OrderLinkRole.Entry && f.Fill.OccurredAtUtc == exit).ToList();
        return (exit, deciding.Count > 0 && deciding.All(f => f.Fill.Backfilled));
    }

    /// <summary>
    /// The closed result of a Play from its counted fills: a venue Play's ledger by the allocation read rule (Phase 2, item 11:
    /// the Play's lines count, and the venue's closed P&amp;L of a split fill is unknown), or a manual Play's projected facts.
    /// </summary>
    public static PlayClosedData Closed(Play play, PlayLedgerResult? ledger, IReadOnlyCollection<ManualExecution>? manual)
    {
        var side = ExecutionIntegrity.EntrySide(PlayDocuments.Read(play.Plan));
        if (play.InstrumentSource == InstrumentSource.Manual)
        {
            if (manual is null) throw new ArgumentNullException(nameof(manual), "A manual Play's close needs its executions.");
            // A manual Play allocates nothing, so its closed P&L is its own.
            return VesselEventPayloads.Closed(FillAllocations.Counted(ManualLedger.Calculate(play, manual).Projection, side), false);
        }
        if (ledger is null) throw new ArgumentNullException(nameof(ledger), "A venue Play's close needs its ledger.");
        return VesselEventPayloads.Closed(ledger.Ledger.Counted(side), ledger.Ledger.Allocated);
    }
}
