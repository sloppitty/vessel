using System.Globalization;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Sizing;
using Vessel.Domain.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Sizing;
using Vessel.Domain.Workspace;

namespace Vessel.Application.Review;

/// <summary>
/// Review's verdict on one closed Play, shared by Review, the Play's receipt and the journal search projection: its scored
/// outcome, or why it is excluded.
/// </summary>
public static class ReviewScoring
{
    /// <summary>Review's verdict on one Play: placed at <paramref name="ClosedAt"/>, scored, or excluded with a reason code.</summary>
    public sealed record PlayScore(DateTimeOffset ClosedAt, PlayOutcome? Result, string? Exclusion);

    /// <summary>The exclusion code of a settled Play with an allocated fill: its venue result is not allocated (Phase 2, item 11).</summary>
    public const string NotAllocated = "not-allocated";

    /// <summary>
    /// Review's verdict on one Play, shared with the Play's own receipt: its scored outcome, whose R is known only with a
    /// complete initial stop, or why it is excluded (<c>executions</c> or <c>fees</c>). <paramref name="incompleteOrders"/>
    /// says a linked order is known to miss executions. A paper Play is scored from its simulated executions only.
    /// </summary>
    public static PlayScore Score(ClosedPlayFacts facts, DateTimeOffset now, bool incompleteOrders)
    {
        if (facts.Play.TradingMode == TradingMode.Paper)
        {
            var paper = facts.Paper;
            var outcome = paper?.Outcome(now, out _);
            if (outcome is not null && !HasCompleteInitialRisk(facts, default, ""))
                outcome = outcome with { PlannedRisk = null };
            return new PlayScore(paper?.ClosedAt ?? facts.Play.EndedAtUtc ?? facts.Play.UpdatedAtUtc, outcome,
                outcome is null ? "executions" : null);
        }
        var fills = facts.Fills;
        var entries = fills.Where(f => f.Role == OrderLinkRole.Entry).ToList();
        var exits = fills.Where(f => f.Role != OrderLinkRole.Entry).ToList();
        // EndedAtUtc records when sync detected closure, not necessarily when it happened. Review places every Play, excluded
        // ones too, at its unvalidated latest exit without the detection clamp sizing applies (PlayExitTime.LatestValidExit).
        var close = PlayExitTime.LatestExit(fills) ?? facts.Play.EndedAtUtc ?? facts.Play.UpdatedAtUtc;
        var incomplete = new PlayScore(close, null, "executions");
        if (incompleteOrders || facts.Play.Status != PlayStatus.Closed || facts.Play.ContractId is null || entries.Count == 0 || exits.Count == 0 ||
            fills.Select(f => f.Fill.Id).Distinct().Count() != fills.Count ||
            fills.Any(f => f.Fill.AccountId != facts.Play.AccountId || f.Fill.ContractId != facts.Play.ContractId ||
                f.Fill.OccurredAtUtc > now || f.Fill.Quantity <= 0 || f.Fill.Price <= 0) ||
            entries.Any(f => f.Fill.PositionEffect != ExecutionFacts.Open) ||
            exits.Any(f => f.Fill.PositionEffect != ExecutionFacts.Close) ||
            !ExecutionIntegrity.Settled(facts))
            return incomplete;
        // Phase 2, item 11: the venue's average-cost P&L of a fill allocated between Plays cannot be split, so a Play with
        // one has no venue result to score (decision 1). Its Play-local result is still shown.
        if (fills.Any(f => f.Allocated)) return new PlayScore(close, null, NotAllocated);
        var side = ExecutionIntegrity.EntrySide(facts.CurrentPlan);
        var result = PlayOutcomeCalculator.Outcome(facts);
        if (result is not null && !HasCompleteInitialRisk(facts, entries.Min(f => f.Fill.OccurredAtUtc), side))
            result = result with { PlannedRisk = null };
        return result is null ? incomplete : !result.FeesComplete ? incomplete with { Exclusion = "fees" } : new PlayScore(close, result, null);
    }

    private static bool HasCompleteInitialRisk(ClosedPlayFacts facts, DateTimeOffset entryAt, string side)
    {
        // Review never treats a retrospective or partially specified plan as known initial risk.
        // The sizing assistant retains its existing fallback/partial-plan estimate.
        var revision = facts.Revisions.Where(r => r.CreatedAtUtc <= entryAt).OrderBy(r => r.Number).LastOrDefault();
        if (facts.Play.Origin == PlayOrigin.Retrospective || facts.Paper is null && revision is null) return false;
        var plan = facts.Paper?.InitialPlan ?? (revision is null ? null : facts.ParsedPlan(revision.Plan));
        if (plan is null || facts.Paper is null && (plan.Direction == "long" ? ExecutionFacts.Buy : ExecutionFacts.Sell) != side) return false;
        static decimal Positive(string value) =>
            decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number > 0 ? number : 0;
        if (plan.Entries.Count == 0 || plan.Entries.Sum(e => Positive(e.Share)) != 100) return false;
        var levels = ExecutionMatcher.Levels(plan).Where(l => l.Role == OrderLinkRole.Stop).ToLookup(l => l.EntryId);
        return plan.Entries.All(e => Positive(e.Share) > 0 && Positive(e.Price) > 0 && e.Stops.Count > 0 &&
            e.Stops.Sum(s => Positive(s.Share)) == 100 && e.Stops.All(s => Positive(s.Share) > 0 &&
                levels[e.Id].FirstOrDefault(l => l.LevelId == s.Id)?.Price is > 0 and var stop &&
                (plan.Direction == "long" ? stop < Positive(e.Price) : stop > Positive(e.Price))));
    }
}
