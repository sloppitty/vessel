using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vessel.Persistence.Events.Subscriptions;

namespace Vessel.Messaging.Modules;

/// <summary>
/// A feature module's messaging declaration. Only a host that runs the module listens for its subscriptions (and,
/// for the monitor, its wake-ups) and adds its handlers and hosted services. Provisioning
/// registers every known module's subscriptions, whichever modules a deployment runs.
/// </summary>
public interface IVesselModule
{
    /// <summary>Module name; also the default logical deployment of a worker that runs it.</summary>
    string Name { get; }
    /// <summary>Event subscriptions this module owns. Their handlers are registered by <see cref="AddRunningServices"/>.</summary>
    IReadOnlyList<EventSubscription> Subscriptions { get; }
    /// <summary>Services needed only by a host that runs this module, such as keyed subscription handlers.</summary>
    void AddRunningServices(IServiceCollection services, IConfiguration configuration);
}

/// <summary>Handles the payloads of one notification channel, one at a time. It must not throw for a bad payload.</summary>
public interface INotificationHandler
{
    Task HandleAsync(string payload, CancellationToken cancellationToken);
}
