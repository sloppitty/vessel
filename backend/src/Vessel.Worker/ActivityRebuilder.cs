using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vessel.Application.Activity;
using Vessel.Application.Ownership;
using Vessel.Persistence;

namespace Vessel.Worker;

/// <summary>
/// Issue #182: <c>Vessel:Activity</c> settings of the worker's Activity rebuild. It runs only while
/// <c>Vessel:Activity:ReadModel</c> is <c>Projection</c> (the default); <c>RebuildInterval</c> (default 15 seconds, 1 second
/// to 10 minutes) is the period of its safety-net sweep.
/// </summary>
public sealed class ActivityRebuildOptions
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);
    public bool Enabled { get; init; }
    public TimeSpan Interval { get; init; } = DefaultInterval;

    public static ActivityRebuildOptions From(IConfiguration configuration)
    {
        var interval = configuration.GetValue<TimeSpan?>("Vessel:Activity:RebuildInterval") ?? DefaultInterval;
        if (interval < TimeSpan.FromSeconds(1) || interval > TimeSpan.FromMinutes(10))
            throw new InvalidOperationException("Vessel:Activity:RebuildInterval must be between 1 second and 10 minutes.");
        return new() { Enabled = (configuration["Vessel:Activity:ReadModel"] ?? "Projection") == "Projection", Interval = interval };
    }
}

/// <summary>Issue #182: coalesces <c>activity.rebuild</c> notifications into at most one early sweep.</summary>
public sealed class ActivityRebuildWakeup : WakeSignal, IActivityRebuildWakeup;

/// <summary>
/// Issue #182: rebuilds the Activity read model ahead of reads. One sweep at start, then one per
/// <see cref="ActivityRebuildOptions.Interval"/>, and one early when an <c>activity.rebuild</c> notification arrives (an API
/// read served an out-of-date part). A sweep walks the active owners, finds each one's enabled real accounts whose part is
/// not current (history revision, observation key or snapshot window) and rebuilds each through
/// <see cref="ActivityReadModel.TryRefreshAsync"/>, whose claim is a PostgreSQL advisory lock: replicas and the API skip or
/// wait for an account another one is building, never build it twice at once. An account whose build fails is logged and
/// left to the next sweep while the owner's other accounts are still rebuilt; progress advances per owner swept, also when
/// some of its accounts failed. A database outage (a transient connection error) fails the owner and is not progress.
/// </summary>
public sealed class ActivityRebuilder(IOwnerScopeFactory scopes, IJournalOwnerDirectory owners, TimeProvider time,
    ActivityRebuildOptions options, ActivityRebuildWakeup wakeup, WorkerProgress progress, ILogger<ActivityRebuilder> logger)
    : BackgroundService
{
    /// <summary>The <see cref="WorkerProgress"/> name the watchdog watches when the monitor module runs this loop.</summary>
    public const string ProgressName = "activity";

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => !options.Enabled ? Task.CompletedTask
        : MonitorSchedulerLoop.RunAsync(time, options.Interval, wakeup, SweepAsync,
            error => logger.LogWarning("The Activity rebuild sweep failed with {ErrorType}. It will retry on the next one.",
                error.GetType().Name), stoppingToken);

    /// <summary>One sweep; returns how many accounts it rebuilt. An account another refresh holds is left to the next sweep.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        var rebuilt = 0;
        var swept = false;
        var failed = false;
        Guid? after = null;
        while (true)
        {
            var page = await owners.ActiveOwnersAsync(after, 100, ct);
            if (page.Count == 0) break;
            foreach (var owner in page)
            {
                after = owner;
                try
                {
                    if (await owners.StatusAsync(owner, ct) != JournalOwnerStatus.Active) continue;
                    await using var scope = scopes.Create(owner);
                    var model = scope.Services.GetRequiredService<ActivityReadModel>();
                    var (_, stale) = await model.StaleAsync(ct);
                    foreach (var account in stale)
                    {
                        try
                        {
                            if (await model.TryRefreshAsync(account, ct) == ActivityRefreshOutcome.Rebuilt) rebuilt++;
                        }
                        catch (Exception error) when (error is not OperationCanceledException && !Outage(error))
                        {
                            Failures++;
                            logger.LogWarning("The Activity rebuild of account {AccountId} failed with {ErrorType}. " +
                                "It is retried on the next sweep; the owner's other accounts are still rebuilt.", account, error.GetType().Name);
                        }
                    }
                    swept = true;
                    progress.Advance(ProgressName);
                }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed = true;
                    logger.LogWarning("The Activity rebuild for owner {OwnerId} failed with {ErrorType}. Later owners are still swept.",
                        owner, error.GetType().Name);
                }
            }
            if (page.Count < 100) break;
        }
        // No active owner is a healthy sweep; a sweep in which every owner failed is not progress.
        if (!swept && !failed) progress.Advance(ProgressName);
        return rebuilt;
    }

    /// <summary>Accounts whose rebuild failed since this rebuilder started (diagnostics and tests).</summary>
    public int Failures { get; private set; }

    /// <summary>A database outage rather than one account's failure: a transient database or connection error, at any depth.</summary>
    private static bool Outage(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
            if (e is DbException { IsTransient: true } or TimeoutException or System.Net.Sockets.SocketException or IOException) return true;
        return false;
    }
}
