using Vessel.Application.Common;
using Vessel.Application.MarketData;

namespace Vessel.Application.Venues;

/// <summary>The one rule for "the venue read failed", shared by every use case that degrades instead of failing.</summary>
public static class VenueFailures
{
    /// <summary>
    /// A venue or transport failure, or the read's own deadline. A cancellation the caller asked for is not a venue
    /// failure and must keep propagating.
    /// </summary>
    public static bool IsReadFailure(Exception error, CancellationToken ct) =>
        error is VenueReadException or HttpRequestException ||
        error is OperationCanceledException && !ct.IsCancellationRequested;

    /// <summary>
    /// trk #185: the owner's wait notice (429 with Retry-After) for an interactive read refused by the venue's deadline or by
    /// the shared request budget, instead of a venue failure.
    /// </summary>
    public static ProblemException Busy(VenueRateLimitException limited)
    {
        var wait = limited.ObservedAtUtc is { } at ? VenueRateLimitException.Clamp(limited.RetryAtUtc, at) - at : TimeSpan.FromMinutes(1);
        return UserReadLimits.Busy(Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));
    }
}
