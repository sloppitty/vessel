using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vessel.Application.Activity;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// Issue #182: API test hosts run no monitor worker, so an Activity part that is out of date would stay so and be served from
/// its last build. For tests about other behaviour, this page reader first does for the requested accounts what the worker's
/// Activity rebuild does (<see cref="ActivityReadModel.RefreshAsync"/>, a no-op for a current part), then reads through the
/// real read model. Tests of the rebuild and of out-of-date reads use <see cref="ActivityReadModel"/> directly.
/// </summary>
internal sealed class CaughtUpActivityPages(ActivityReadModel model) : IActivityPageReader
{
    public async Task<ActivityProjectedPage?> PageAsync(IReadOnlySet<Guid> accountIds, ActivityFilter filter, int page, int pageSize,
        CancellationToken ct)
    {
        foreach (var account in accountIds) await model.RefreshAsync(account, ct);
        return await model.PageAsync(accountIds, filter, page, pageSize, ct);
    }

    /// <summary>Replaces the host's page reader: the read model, with the worker caught up before every read.</summary>
    public static void Register(IServiceCollection services)
    {
        services.RemoveAll<IActivityPageReader>();
        services.AddScoped<IActivityPageReader>(sp => new CaughtUpActivityPages(sp.GetRequiredService<ActivityReadModel>()));
    }
}
