using Vessel.Domain.Plays;

namespace Vessel.Application.Plays;

/// <summary>
/// The API names and DTOs of a Play, shared by every service that returns one: its status, cancel reason, instrument source
/// and review completion names, its summary and the editor DTO with its drawings.
/// </summary>
public static class PlayMapping
{
    public static string StatusName(PlayStatus status) => status.ToString().ToLowerInvariant();
    internal static string SourceName(InstrumentSource source) => source == InstrumentSource.Venue ? "venue" : "manual";
    /// <summary>The API name of a cancel reason; the status-changed event carries the same one.</summary>
    internal static string ReasonName(CancelReason reason) => reason == CancelReason.ChangedMind ? "changed-mind" : reason.ToString().ToLowerInvariant();

    public static PlaySummaryDto Summary(Play play) => Summary(play, PlayDocuments.Read(play.Plan).Direction);

    private static PlaySummaryDto Summary(Play play, string direction) => new(play.Id, play.Title, StatusName(play.Status), play.AccountId, play.VenueId,
        play.ContractId, SourceName(play.InstrumentSource), direction, play.PlanRevision, play.Version,
        play.CancelReason is { } reason ? ReasonName(reason) : null, play.CreatedAtUtc, play.UpdatedAtUtc, play.PlannedAtUtc, play.EndedAtUtc,
        play.HasReview, play.Origin == PlayOrigin.Retrospective ? "retrospective" : "planned", play.ReviewedAtUtc, play.TradingMode)
    {
        ReviewCompletion = CompletionName(play.ReviewCompletion), ReviewCompletedAtUtc = play.ReviewCompletedAtUtc,
    };

    internal static PlaySummaryDto Summary(PlayListRow play) => new(play.Id, play.Title, StatusName(play.Status), play.AccountId, play.VenueId,
        play.ContractId, SourceName(play.InstrumentSource), play.Direction, play.PlanRevision, play.Version,
        play.CancelReason is { } reason ? ReasonName(reason) : null, play.CreatedAtUtc, play.UpdatedAtUtc, play.PlannedAtUtc, play.EndedAtUtc,
        play.HasReview, play.Origin == PlayOrigin.Retrospective ? "retrospective" : "planned", play.ReviewedAtUtc, play.TradingMode)
    {
        ReviewCompletion = CompletionName(play.ReviewCompletion), ReviewCompletedAtUtc = play.ReviewCompletedAtUtc,
        // F-07: from the projection, never the plan. A row without one is not indexed yet, which is not "no result".
        Outcome = JournalSearch.Dto(play.Outcome),
    };

    public static string? CompletionName(ReviewCompletionKind? kind) => kind switch
    {
        ReviewCompletionKind.Completed => "completed", ReviewCompletionKind.NotNeeded => "not-needed", ReviewCompletionKind.Legacy => "legacy",
        _ => null,
    };

    /// <summary>The Play for the editor, with its drawings read from their own row (issue #110).</summary>
    public static async Task<PlayDto> ToDtoAsync(IPlayStore store, Play play, CancellationToken ct) =>
        ToDto(play, (await store.DrawingsAsync(play.Id, ct))?.Document ?? PlayDrawings.Empty);

    public static PlayDto ToDto(Play play, string drawings)
    {
        var plan = PlayDocuments.Read(play.Plan);
        return new(Summary(play, plan.Direction), plan, PlayDocuments.ReadDrawings(drawings), play.Review, play.Answers)
        {
            Rule = play.RuleVersion is { } version ? new PlayRuleSeenDto(version, play.RuleIf!, play.RuleThen!) : null,
        };
    }
}
