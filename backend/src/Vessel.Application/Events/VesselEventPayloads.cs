using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Sizing;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Application.Events;

// The data of the lifecycle events that mutation capture produces. Property order is the wire order, and every value is an
// exact decimal string or an explicit null; the store serializes these with the one event policy (web casing, nulls kept).

/// <summary><c>link.needs-confirmation</c> and <c>execution.link-changed</c>: a link's state change.</summary>
public sealed record LinkChangedData(Guid LinkId, string? Previous, string Current, string Role, string Source);

/// <summary><c>play.opened</c> and <c>play.status-changed</c>: the statuses on each side, who changed it and why.</summary>
public sealed record StatusChangedData(string Previous, string Current, string Source, string? Reason);

/// <summary><c>execution.filled</c>: newly claimed fill quantity of one linked order.</summary>
public sealed record ExecutionFilledData(string Role, string Side, string FilledQuantity, string CumulativeQuantity,
    string? RemainingQuantity, string? AveragePrice, int SourceFillCount, bool SourceFillIdsComplete, bool Complete);

/// <summary>
/// <c>play.closed</c>: the counted quantities, the venue closed P&amp;L (null when an allocated fill makes it unknown), its basis,
/// and the known fees by token. A fill whose fee is unknown is left out of <see cref="Fees"/>, never added as zero, and then
/// <see cref="FeesComplete"/> is false, so the listed fees are not the whole cost.
/// </summary>
public sealed record PlayClosedData(string EnteredQuantity, string ExitedQuantity, string? ClosedPnlUsd, string ClosedPnlBasis,
    IReadOnlyList<FeeAmountData> Fees, bool FeesComplete);

public sealed record FeeAmountData(string Token, string Amount);

/// <summary>Builds the typed event data from Vessel's facts; the business rules live here, not in the store.</summary>
public static class VesselEventPayloads
{
    public static LinkChangedData LinkChanged(Guid linkId, string? previous, string current, OrderLinkRole role, OrderLinkSource source) =>
        new(linkId, previous, current, role.ToString().ToLowerInvariant(), source.ToString().ToLowerInvariant());

    /// <summary>
    /// A declaration as Unresolved, and the return to Open that undoes it, carry the declared reason; a cancellation carries
    /// the API's reason name (<c>changed-mind</c>), the same one the Play read returns.
    /// </summary>
    public static StatusChangedData StatusChanged(PlayStatusChange change) => new(
        change.From.ToString().ToLowerInvariant(), change.To.ToString().ToLowerInvariant(), change.Source.ToString().ToLowerInvariant(),
        change.UnresolvedReason is { } declared ? PlayUnresolved.ReasonName(declared)
            : change.Reason is { } reason ? PlayService.ReasonName(reason) : null);

    /// <summary>
    /// <paramref name="newlyClaimed"/> are the fills this event announces (not empty), <paramref name="counted"/> every fill of
    /// the order that counts for its link's role.
    /// </summary>
    public static ExecutionFilledData Filled(OrderLinkRole role, ImportedOrder order, IReadOnlyList<ImportedFill> newlyClaimed,
        IReadOnlyCollection<ImportedFill> counted) => new(
        role.ToString().ToLowerInvariant(), newlyClaimed[0].Side,
        VesselEventValues.Sum(newlyClaimed.Select(f => f.Quantity)), CumulativeQuantity(counted),
        // An unreported remaining size (a percentage TP/SL) stays null, never zero.
        ExactDecimal.Format(order.RemainingSize),
        VesselEventValues.AveragePrice(counted.Select(f => (f.Price, f.Quantity))),
        newlyClaimed.Count, newlyClaimed.Count <= MaxSourceFillIds,
        // A venue's "filled" status alone does not prove all executions are retained.
        order.Status == "filled" && !ExecutionIntegrity.MissingExecutions(order, counted));

    /// <summary>The cumulative quantity the <c>execution.filled</c> dedup key names.</summary>
    public static string CumulativeQuantity(IEnumerable<ImportedFill> counted) => VesselEventValues.Sum(counted.Select(f => f.Quantity));

    /// <summary>At most this many source fill IDs travel with an event.</summary>
    public const int MaxSourceFillIds = 200;

    /// <summary>
    /// The close of a Play from its counted fills (<paramref name="counted"/>: not contradicting their role).
    /// <paramref name="allocated"/>: a fill is allocated between Plays, so the venue closed P&amp;L cannot be split and is null.
    /// </summary>
    public static PlayClosedData Closed(IReadOnlyCollection<LinkedFill> counted, bool allocated)
    {
        var basis = counted.Select(f => f.Fill.PnlBasis).Distinct(StringComparer.Ordinal).ToList();
        var known = counted.Where(f => FeeKnown(f.Fill)).ToList();
        return new(
            VesselEventValues.Sum(counted.Where(f => f.Role == OrderLinkRole.Entry).Select(f => f.Fill.Quantity)),
            VesselEventValues.Sum(counted.Where(f => f.Role != OrderLinkRole.Entry).Select(f => f.Fill.Quantity)),
            allocated ? null : VesselEventValues.Sum(counted.Select(f => f.Fill.ClosedPnlUsd)),
            basis.Count == 1 ? basis[0] : basis.Count == 0 ? ExecutionFacts.PnlGross : "mixed",
            known.GroupBy(f => f.Fill.FeeToken).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new FeeAmountData(g.Key, VesselEventValues.Sum(g.Select(f => f.Fill.Fee)))).ToArray(),
            known.Count == counted.Count);
    }

    /// <summary>
    /// A fill's fee is known when it has a fee basis. A manual fact without a fee, and an allocated line of a fill whose fee
    /// basis is unknown, carry a placeholder zero that is not a fee.
    /// </summary>
    private static bool FeeKnown(ImportedFill fill) => ExecutionFacts.IsFeeBasis(fill.FeeBasis);
}
