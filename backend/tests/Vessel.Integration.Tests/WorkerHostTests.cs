using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vessel.Application.Events;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Domain.Accounts;
using Vessel.Domain.Monitoring;
using Vessel.Messaging;
using Vessel.Messaging.Modules.Monitor;
using Vessel.Messaging.Modules.Verification;
using Vessel.Persistence;
using Vessel.Persistence.Events;
using Vessel.Worker;
using Vessel.Domain.Common;

namespace Vessel.Tests;

public sealed class WorkerHostTests
{
    [Fact]
    public void Worker_runs_the_monitor_module_by_default_in_its_own_deployment()
    {
        var settings = WorkerSettings.From(new ConfigurationBuilder().Build());
        Assert.Equal([MonitorModule.ModuleName], settings.Modules);
        Assert.Equal(MonitorModule.ModuleName, settings.Deployment);
        var configured = WorkerSettings.From(Configuration(new()
        {
            ["Vessel:Worker:Modules:0"] = "verification", ["Vessel:Worker:Deployment"] = "checks"
        }));
        Assert.Equal(["verification"], configured.Modules);
        Assert.Equal("checks", configured.Deployment);
        Assert.Throws<InvalidOperationException>(() => WorkerSettings.From(Configuration(new() { ["Vessel:Worker:Deployment"] = "api" })));
    }

    [Fact]
    public void An_unknown_worker_module_stops_startup()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddConfiguration(Configuration(new()
        {
            ["Vessel:Worker:Modules:0"] = "nonexistent",
            ["ConnectionStrings:Vessel"] = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused"
        }));
        var error = Assert.Throws<InvalidOperationException>(() => WorkerHost.Configure(builder));
        Assert.Contains("Unknown messaging module", error.Message);
    }

    [VesselEventPostgresFact]
    public async Task Monitor_worker_starts_with_only_postgresql_and_listens_on_its_own_connection()
    {
        await using var scope = await DeliveryScope.CreateAsync();
        // Neither provisioning nor a broker is needed to start: the worker's only dependency is PostgreSQL.
        using var worker = Worker(scope, MonitorModule.ModuleName);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await worker.StartAsync();
        var listener = DeliveryScope.Listener(worker)!;
        await scope.EventuallyAsync(() => Task.FromResult(listener.Connections == 1));
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal(1, await scope.CountAsync(
            $"SELECT count(*) FROM pg_stat_activity WHERE pid={listener.ProcessId} AND application_name='vessel-listen-monitor'"));
        await worker.StopAsync();
        // The API listens to nothing.
        Assert.Null(DeliveryScope.Listener(scope.Build(MessagingHosting.ApiDeployment, [])));
    }

    [VesselEventPostgresFact]
    public async Task A_monitor_wake_reaches_the_scheduler_only_when_its_pending_row_commits()
    {
        await using var scope = await DeliveryScope.CreateAsync();
        var api = await scope.StartAsync(MessagingHosting.ApiDeployment);
        var wakeups = new RecordingWakeup();
        using var worker = Worker(scope, MonitorModule.ModuleName, wakeups: wakeups);
        await worker.StartAsync();
        await scope.EventuallyAsync(() => Task.FromResult(DeliveryScope.Listener(worker)!.Connections == 1));
        async Task WakeAsync(IHost host, bool commit)
        {
            await using var owned = host.Services.GetRequiredService<IOwnerScopeFactory>().Create(scope.Owner);
            var signal = owned.Services.GetRequiredService<IMonitorWakeSignal>();
            var error = await Record.ExceptionAsync(() => owned.Services.GetRequiredService<IUnitOfWork>().ExecuteAsync(async () =>
            {
                await signal.WakeOnCommitAsync(default);
                if (!commit) throw new InvalidOperationException("Synthetic rollback.");
                return true;
            }, default));
            Assert.Equal(commit, error is null);
        }
        await WakeAsync(api, commit: false);
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Equal(0, wakeups.Count);
        await WakeAsync(api, commit: true);
        await scope.EventuallyAsync(() => Task.FromResult(wakeups.Count == 1));
        // The worker may request work too: there is no route that only the API may use.
        await WakeAsync(worker, commit: true);
        await scope.EventuallyAsync(() => Task.FromResult(wakeups.Count == 2));
        // A wake carries nothing to trust or parse: any payload only wakes the scheduler, whose pass rechecks owners.
        await scope.NotifyAsync(VesselNotifications.MonitorWake, "{\"requestId\":");
        await scope.EventuallyAsync(() => Task.FromResult(wakeups.Count == 3));
    }

    [PostgresFact]
    public async Task Review_M2_heartbeat_advances_only_after_a_productive_scheduling_pass()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid();
        var file = Path.Combine(Path.GetTempPath(), "vessel-heartbeat-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var healthy = Scheduler(database.ConnectionString, owner, file, out var scheduler))
            {
                await scheduler.TickAsync(default);
                var parts = (await File.ReadAllTextAsync(file)).Split(' ');
                Assert.Equal(2, parts.Length);
                Assert.Equal("90", parts[1]);
                await using var db = database.Context(owner);
                Assert.NotNull(await MonitorTestPaths.Store(db, TestUnitOfWork.For(db)).HeartbeatAsync(default));
            }
            // Discovery cannot run: the pass is not productive, so neither heartbeat advances.
            await File.WriteAllTextAsync(file, "1 90");
            using (var broken = Scheduler("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused", owner, file, out var scheduler))
                await Assert.ThrowsAnyAsync<Exception>(() => scheduler.TickAsync(default));
            Assert.Equal("1 90", await File.ReadAllTextAsync(file));
            // The heartbeat file cannot be written: the database heartbeat is not recorded either.
            var other = Guid.NewGuid();
            var missing = Path.Combine(Path.GetTempPath(), "vessel-missing-" + Guid.NewGuid().ToString("N"), "heartbeat");
            await using var beforeContext = database.Context(owner);
            var before = await MonitorServerState.For(beforeContext).HeartbeatAsync(default);
            using (var unwritable = Scheduler(database.ConnectionString, other, missing, out var scheduler))
                await Assert.ThrowsAnyAsync<IOException>(() => scheduler.TickAsync(default));
            await using var foreign = database.Context(other);
            Assert.Equal(before, await MonitorServerState.For(foreign).HeartbeatAsync(default));
        }
        finally { File.Delete(file); }
    }

    private static IHost Scheduler(string connection, Guid owner, string file, out MonitorScheduler scheduler)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddConfiguration(Configuration(new()
        {
            ["ConnectionStrings:Vessel"] = connection,
            ["Vessel:Auth:OwnerId"] = owner.ToString(),
            ["Vessel:Identity:Origins:0"] = TestAuthentication.Origin,
            ["Vessel:Monitor:HeartbeatFile"] = file
        }));
        builder.Logging.ClearProviders();
        WorkerHost.Configure(builder);
        VesselEventTestHosting.ConfigureServices(builder.Services);
        // No identity schema here: the configured owner is the only active one.
        builder.Services.Replace(ServiceDescriptor.Singleton<IJournalOwnerDirectory>(new ConfiguredOwnerDirectory(owner)));
        var host = builder.Build();
        scheduler = host.Services.GetServices<IHostedService>().OfType<MonitorScheduler>().Single();
        return host;
    }

    private static IHost Worker(DeliveryScope broker, string module, string? deployment = null, ILoggerProvider? logs = null,
        IJournalOwnerDirectory? owners = null, RecordingWakeup? wakeups = null, RecordingWakeup? activityWakeups = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddConfiguration(broker.Configuration);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vessel:Messaging:Verification"] = "true",
            ["Vessel:Worker:Modules:0"] = module,
            ["Vessel:Worker:Deployment"] = deployment ?? module,
            ["Vessel:Monitor:HeartbeatFile"] = Path.Combine(Path.GetTempPath(), "vessel-worker-test-" + Guid.NewGuid().ToString("N"))
        });
        builder.Logging.ClearProviders();
        if (logs is not null) builder.Logging.AddProvider(logs);
        WorkerHost.Configure(builder);
        if (owners is not null) builder.Services.Replace(ServiceDescriptor.Singleton(owners));
        if (wakeups is not null)
        {
            // Exercise the real listener, but never start a scheduler pass.
            builder.Services.Remove(builder.Services.Single(d => d.ImplementationType == typeof(MonitorScheduler)));
            builder.Services.Replace(ServiceDescriptor.Singleton<IMonitorWakeup>(wakeups));
        }
        if (activityWakeups is not null)
        {
            // Issue #182: the real listener, without an Activity rebuild sweep.
            builder.Services.Remove(builder.Services.Single(d => d.ImplementationType == typeof(ActivityRebuilder)));
            builder.Services.Replace(ServiceDescriptor.Singleton<Vessel.Application.Activity.IActivityRebuildWakeup>(activityWakeups));
        }
        return builder.Build();
    }

    [VesselEventPostgresFact]
    public async Task An_activity_rebuild_notification_wakes_the_monitor_workers_rebuild_loop()
    {
        await using var scope = await DeliveryScope.CreateAsync();
        var wakeups = new RecordingWakeup();
        using var worker = Worker(scope, MonitorModule.ModuleName, activityWakeups: wakeups);
        await worker.StartAsync();
        await scope.EventuallyAsync(() => Task.FromResult(DeliveryScope.Listener(worker)!.Connections == 1));
        await scope.NotifyAsync(VesselNotifications.ActivityRebuild, "");
        await scope.EventuallyAsync(() => Task.FromResult(wakeups.Count == 1));
        // Any payload only wakes the sweep, which finds out-of-date parts itself.
        await scope.NotifyAsync(VesselNotifications.ActivityRebuild, "{\"account\":");
        await scope.EventuallyAsync(() => Task.FromResult(wakeups.Count == 2));
        await worker.StopAsync();
    }

    private sealed class RecordingWakeup : IMonitorWakeup, Vessel.Application.Activity.IActivityRebuildWakeup
    {
        private int count;
        public int Count => Volatile.Read(ref count);
        public void Wake() => Interlocked.Increment(ref count);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
