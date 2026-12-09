using Vessel.Application.Activity;
using Vessel.Application.Credentials;
using Vessel.Application.Evidence;
using Vessel.Application.MarketData;
using Vessel.Application.Overview;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Review;
using Vessel.Application.Sizing;
using Vessel.Application.Workspace;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vessel.Application.Monitoring;
using Vessel.Domain.Accounts;
using Vessel.Infrastructure.Monitoring;

namespace Vessel.Infrastructure;

/// <summary>
/// Application use-case registrations shared by both hosts (API and worker), so they resolve the same scoped
/// collaborators. Persistence registers only the DbContext and the stores behind their ports. Every dependency is
/// required: a host without a collaborator registers an explicit null object, never a constructor default.
/// </summary>
public static class ApplicationServices
{
    public static IServiceCollection AddVesselApplication(this IServiceCollection services, IConfiguration configuration)
    {
        AddSettings(services, configuration);
        services.TryAddSingleton<UserReadLimits>();
        services.TryAddScoped<AccountReadPolicy>();
        services.AddScoped<WorkspaceService>();
        services.AddScoped<ActivityService>();
        services.AddScoped<OverviewSummaryService>();
        services.AddScoped<AccountDiscoveryService>();
        services.AddScoped<AccountCredentialService>();
        services.AddScoped<AccountCredentialReader>();
        // The venue registry is also used by database-free system metadata. Delay DB resolution
        // until an adapter actually reads a credential, retaining the request's scoped context.
        services.AddScoped<IAccountCredentialReader>(sp =>
            new DeferredAccountCredentialReader(() => sp.GetRequiredService<AccountCredentialReader>()));
        services.AddScoped<EvidenceService>();
        services.AddScoped<PlayService>();
        services.AddScoped<DiaryService>();
        services.AddScoped<PlayExecutionQueries>();
        services.AddScoped<PlayLinkCommands>();
        services.AddScoped<FillAllocationService>();
        services.AddScoped<ExecutionReconciler>();
        services.AddScoped<SizingService>();
        services.AddScoped<Vessel.Application.Risk.OpenRiskService>();
        services.AddScoped<Vessel.Application.Risk.LossLimitService>();
        services.AddScoped<Vessel.Application.Reporting.ReportingService>();
        services.AddScoped<Vessel.Application.MarketSources.MarketSourceService>();
        services.AddScoped<Vessel.Application.Export.FactsExportService>();
        services.AddScoped<Vessel.Application.Export.PlayBundleService>();
        // Review resolves Activity (and the database) only when a report includes imported positions.
        services.AddScoped<ActivityReviewPositions>();
        services.AddScoped<IReviewPositionSource>(sp =>
            new DeferredReviewPositions(() => sp.GetRequiredService<ActivityReviewPositions>()));
        services.AddScoped<ReviewService>();
        services.AddScoped<CandleService>();
        services.AddScoped<MarketContextService>();
        services.AddScoped<MarketStreamService>();
        return services;
    }

    /// <summary>
    /// <c>Vessel:Monitor</c>, <c>Vessel:Plays</c> and funding settings, validated once. Every host binds them, with or
    /// without the monitor module: open risk, the monitor store and Play execution read them too.
    /// </summary>
    private static void AddSettings(IServiceCollection services, IConfiguration configuration)
    {
        var options = new MonitorOptions();
        configuration.GetSection(MonitorOptions.Section).Bind(options);
        options.Validate();
        services.TryAddSingleton(options);
        var plays = new PlayExecutionOptions();
        configuration.GetSection(PlayExecutionOptions.Section).Bind(plays);
        plays.Validate();
        services.TryAddSingleton(plays);
        var funding = new FundingOptions();
        configuration.GetSection(FundingOptions.Section).Bind(funding);
        funding.Validate();
        services.TryAddSingleton(funding);
    }

    /// <summary>
    /// The monitor use cases. The API always registers them (Check and Refresh); a worker only when it runs the monitor
    /// module. Their settings come from <see cref="AddVesselApplication"/>.
    /// </summary>
    public static IServiceCollection AddVesselMonitoring(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<UserReadLimits>();
        services.TryAddScoped<AccountReadPolicy>();
        services.AddScoped<MonitorDiscrepancyService>();
        services.AddScoped<IMonitorEvaluator>(sp => sp.GetRequiredService<MonitorDiscrepancyService>());
        services.AddScoped<IMonitorImporter>(sp => sp.GetRequiredService<ExecutionReconciler>());
        services.TryAddSingleton<IMonitorRunLog, MonitorRunLog>();
        services.AddScoped<MonitorCoordinator>();
        services.AddScoped<MonitorExecutionView>();
        services.AddScoped<MonitorRunExecutor>();
        return services;
    }
}

internal sealed class DeferredReviewPositions(Func<IReviewPositionSource> source) : IReviewPositionSource
{
    public Task<IReadOnlyList<ReviewPosition>> ReadAsync(IReadOnlySet<Guid> accountIds, CancellationToken ct) =>
        source().ReadAsync(accountIds, ct);
}

internal sealed class DeferredAccountCredentialReader(Func<AccountCredentialReader> reader) : IAccountCredentialReader
{
    public Task<string?> ReadAsync(Guid accountId, CancellationToken cancellationToken) =>
        reader().ReadAsync(accountId, cancellationToken);

    public Task<bool> IsUsableAsync(Account account, CancellationToken cancellationToken) =>
        reader().IsUsableAsync(account, cancellationToken);

    public Task<CredentialAttempt?> ReadAttemptAsync(Guid accountId, CancellationToken cancellationToken) =>
        reader().ReadAttemptAsync(accountId, cancellationToken);

    public Task MarkRefusedAsync(Guid accountId, string attemptedRevision, CancellationToken cancellationToken) =>
        reader().MarkRefusedAsync(accountId, attemptedRevision, cancellationToken);
}
