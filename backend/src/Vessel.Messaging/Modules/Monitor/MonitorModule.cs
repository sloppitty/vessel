using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vessel.Application.Activity;
using Vessel.Application.Monitoring;
using Vessel.Persistence.Events.Subscriptions;

namespace Vessel.Messaging.Modules.Monitor;

/// <summary>
/// The account monitor. Any host can request a run: the pending request is written to <c>monitor_accounts</c> and a
/// payload-less <c>monitor.wake</c> notification is staged in the same transaction. A host that runs the module listens
/// for it and wakes its scheduler; the worker adds the scheduler and run executor. It owns no event subscription.
/// Issue #182: the module also rebuilds the Activity read model; an <c>activity.rebuild</c> notification wakes that loop.
/// </summary>
public sealed class MonitorModule : IVesselModule
{
    public const string ModuleName = "monitor";
    public string Name => ModuleName;
    public IReadOnlyList<EventSubscription> Subscriptions { get; } = [];

    public void AddRunningServices(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton<IMonitorWakeup, NoMonitorWakeup>();
        services.TryAddSingleton<IActivityRebuildWakeup, NoActivityRebuildWakeup>();
    }
}

/// <summary>
/// Wakes the scheduler for a <c>monitor.wake</c> notification. It reads nothing: the scheduler pass finds the pending
/// request in <c>monitor_accounts</c> and rechecks the owner's status, so duplicates and late wakes cost one pass.
/// </summary>
internal sealed class MonitorWakeListener(IMonitorWakeup wakeup) : INotificationHandler
{
    public Task HandleAsync(string payload, CancellationToken cancellationToken)
    {
        wakeup.Wake();
        return Task.CompletedTask;
    }
}

/// <summary>Issue #182: wakes the Activity rebuild loop for an <c>activity.rebuild</c> notification. It reads nothing.</summary>
internal sealed class ActivityRebuildWakeListener(IActivityRebuildWakeup wakeup) : INotificationHandler
{
    public Task HandleAsync(string payload, CancellationToken cancellationToken)
    {
        wakeup.Wake();
        return Task.CompletedTask;
    }
}
