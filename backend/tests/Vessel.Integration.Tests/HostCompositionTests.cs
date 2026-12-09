using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Vessel.Application.Credentials;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Workspace;
using Vessel.Identity;
using Vessel.Infrastructure.Monitoring;
using Vessel.Persistence;
using Vessel.Messaging.Modules.Verification;
using Vessel.Worker;

namespace Vessel.Tests;

/// <summary>
/// Both hosts share one application composition: their containers validate on build and resolve the same
/// implementations for the use cases the monitor depends on. Services take required dependencies (trk #179), so every
/// host, each worker module combination and the offline commands must resolve every Vessel service, and a missing
/// registration fails when the container is built instead of degrading to a constructor default. Nothing connects; the
/// hosts are never started.
/// </summary>
public sealed class HostCompositionTests
{
    private const string UnusedDatabase = "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused";

    private static readonly Type[] MonitorServices =
    [
        typeof(MonitorCoordinator), typeof(MonitorRunExecutor), typeof(MonitorExecutionView), typeof(MonitorDiscrepancyService),
        typeof(IMonitorEvaluator), typeof(IMonitorImporter), typeof(IMonitorStore), typeof(IMonitorDiscrepancyStore),
        typeof(IMonitorRunLog), typeof(MonitorOptions)
    ];

    private static readonly Type[] SharedServices =
    [
        typeof(WorkspaceService), typeof(PlayExecutionQueries), typeof(PlayLinkCommands), typeof(FillAllocationService),
        typeof(ExecutionReconciler), typeof(IAccountCredentialReader), typeof(AccountCredentialReader),
        typeof(IUnitOfWork), typeof(IWorkspaceStore)
    ];

    [Fact]
    public void Api_and_monitor_worker_resolve_the_same_collaborators()
    {
        var owner = Guid.NewGuid();
        using var api = new CoreApiFactory(owner, connection: UnusedDatabase).WithWebHostBuilder(builder =>
            builder.UseDefaultServiceProvider(options => { options.ValidateOnBuild = true; options.ValidateScopes = true; }));
        using var worker = Worker(owner, modules: null);
        using var apiScope = api.Services.CreateScope();
        using var workerScope = worker.Services.CreateScope();
        foreach (var type in SharedServices.Concat(MonitorServices))
        {
            var fromApi = apiScope.ServiceProvider.GetRequiredService(type);
            var fromWorker = workerScope.ServiceProvider.GetRequiredService(type);
            Assert.True(fromApi.GetType() == fromWorker.GetType(), $"{type.Name}: API {fromApi.GetType().Name}, worker {fromWorker.GetType().Name}");
        }
        // The monitor importer is the scope's own execution reconciler, not a second instance.
        Assert.Same(workerScope.ServiceProvider.GetRequiredService<ExecutionReconciler>(),
            workerScope.ServiceProvider.GetRequiredService<IMonitorImporter>());
        Assert.Same(workerScope.ServiceProvider.GetRequiredService<MonitorDiscrepancyService>(),
            workerScope.ServiceProvider.GetRequiredService<IMonitorEvaluator>());
    }

    [Fact]
    public void Api_and_worker_contexts_borrow_the_registered_journal_and_directory_pools()
    {
        var owner = Guid.NewGuid();
        using var api = new CoreApiFactory(owner, connection: UnusedDatabase);
        using var worker = Worker(owner, modules: null);
        foreach (var services in new[] { api.Services, worker.Services })
        {
            using var scope = services.CreateScope();
            var journal = services.GetRequiredKeyedService<NpgsqlDataSource>(DatabasePools.Journal);
            var directory = services.GetRequiredService<NpgsqlDataSource>();
            // Separate pools, so a unit holding a journal connection never waits for its own pool to read identity.
            Assert.NotSame(journal, directory);
            // A context built from the connection string would carry that string and its own data source (another pool).
            Assert.Same(journal, DataSourceOf(scope.ServiceProvider.GetRequiredService<VesselDbContext>()));
            Assert.Same(directory, DataSourceOf(scope.ServiceProvider.GetRequiredService<IdentityDbContext>()));
            using var created = services.GetRequiredService<IDbContextFactory<IdentityDbContext>>().CreateDbContext();
            Assert.Same(directory, DataSourceOf(created));
        }
    }

#pragma warning disable EF1001 // The provider's options extension is the only place the configured data source is visible.
    private static System.Data.Common.DbDataSource? DataSourceOf(DbContext context)
    {
        var options = context.GetService<IDbContextOptions>().FindExtension<NpgsqlOptionsExtension>();
        Assert.NotNull(options);
        Assert.Null(options.ConnectionString);
        return options.DataSource;
    }
#pragma warning restore EF1001

    [Fact]
    public void A_worker_without_the_monitor_module_registers_no_monitor_use_cases()
    {
        using var worker = Worker(Guid.NewGuid(), modules: VerificationModule.ModuleName);
        using var scope = worker.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetService<WorkspaceService>());
        Assert.Null(scope.ServiceProvider.GetService<MonitorCoordinator>());
        Assert.Null(scope.ServiceProvider.GetService<MonitorRunExecutor>());
        Assert.DoesNotContain(worker.Services.GetServices<IHostedService>(), service => service is MonitorScheduler);
        // The settings are bound in every host: open risk, the monitor store and Play execution read them too.
        Assert.NotNull(scope.ServiceProvider.GetService<MonitorOptions>());
        Assert.NotNull(scope.ServiceProvider.GetService<PlayExecutionOptions>());
        Assert.NotNull(scope.ServiceProvider.GetService<FundingOptions>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("monitor")]
    [InlineData("notifications")]
    [InlineData("verification")]
    [InlineData("monitor,notifications")]
    [InlineData("monitor,notifications,verification")]
    [InlineData("paper")]
    public void Every_worker_module_combination_resolves_every_service(string modules)
    {
        // Worker validates on build and resolves every registered Vessel service type. No module is the default, monitor.
        using var worker = Worker(Guid.NewGuid(), modules.Split(',', StringSplitOptions.RemoveEmptyEntries));
        using var scope = worker.Services.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetService<Vessel.Application.Plays.PlayService>());
        Assert.NotNull(scope.ServiceProvider.GetService<Vessel.Application.Export.PlayBundleService>());
    }

    [Fact]
    public void The_api_resolves_every_service()
    {
        var owner = Guid.NewGuid();
        List<ServiceDescriptor> registered = [];
        using var api = new CoreApiFactory(owner, connection: UnusedDatabase).WithWebHostBuilder(builder =>
        {
            builder.UseDefaultServiceProvider(options => { options.ValidateOnBuild = true; options.ValidateScopes = true; });
            builder.ConfigureServices(services => registered = services.ToList());
        });
        using var scope = api.Services.CreateScope();
        var vessel = VesselServices(registered);
        Assert.Contains(typeof(Vessel.Application.Plays.PlayService), vessel);
        foreach (var type in vessel) Assert.True(scope.ServiceProvider.GetService(type) is not null, type.FullName);
    }

    [Fact]
    public void A_missing_registration_fails_when_the_container_is_built()
    {
        // Before trk #179 Review took an optional position source and silently left imported positions out.
        var error = Assert.Throws<AggregateException>(() => Worker(Guid.NewGuid(), [],
            services => services.RemoveAll<Vessel.Application.Review.IReviewPositionSource>()));
        Assert.Contains(error.InnerExceptions, e => e.Message.Contains(nameof(Vessel.Application.Review.ReviewService), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Offline_commands_resolve_the_services_they_use()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Vessel"] = UnusedDatabase
        }).Build();
        var owner = Guid.NewGuid();
        await using (var activity = Vessel.Api.ActivityReadModelCommand.Services(configuration))
        {
            await using var scope = activity.GetRequiredService<IOwnerScopeFactory>().Create(owner);
            Assert.NotNull(scope.Services.GetRequiredService<ActivityReadModel>());
            Assert.NotNull(scope.Services.GetRequiredService<Vessel.Application.Activity.ActivityService>());
        }
        await using (var search = Vessel.Api.PlaySearchCommand.Services(configuration))
        {
            await using var scope = search.GetRequiredService<IOwnerScopeFactory>().Create(owner);
            Assert.NotNull(scope.Services.GetRequiredService<Vessel.Persistence.Search.PlaySearchRebuild>());
        }
        await using (var provisioning = Vessel.Messaging.MessagingProvisioning.RegistrationServices(configuration))
        {
            Assert.NotNull(provisioning.GetRequiredService<Vessel.Persistence.Events.Subscriptions.SystemEventSubscriptionStore>());
            await using var scope = provisioning.GetRequiredService<IOwnerScopeFactory>().Create(owner);
            Assert.NotNull(scope.Services.GetRequiredService<Vessel.Persistence.Events.Subscriptions.EventReceiptAdmin>());
        }
    }

    private static Type[] VesselServices(IEnumerable<ServiceDescriptor> services) => services
        .Where(d => !d.IsKeyedService && !d.ServiceType.ContainsGenericParameters &&
            d.ServiceType.Namespace?.StartsWith("Vessel.", StringComparison.Ordinal) == true)
        .Select(d => d.ServiceType).Distinct().ToArray();

    private static IHost Worker(Guid owner, string? modules) => Worker(owner, modules is null ? [] : [modules]);

    private static IHost Worker(Guid owner, string[] moduleList, Action<IServiceCollection>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Vessel"] = UnusedDatabase,
            ["Vessel:Auth:OwnerId"] = owner.ToString(),
            ["Vessel:Identity:Origins:0"] = TestAuthentication.Origin,
            ["Vessel:Messaging:Verification"] = "true",
            ["Vessel:Monitor:HeartbeatFile"] = Path.Combine(Path.GetTempPath(), "vessel-composition-test-" + Guid.NewGuid().ToString("N"))
        };
        for (var i = 0; i < moduleList.Length; i++) settings[$"Vessel:Worker:Modules:{i}"] = moduleList[i];
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        WorkerHost.Configure(builder);
        VesselEventTestHosting.ConfigureServices(builder.Services);
        configure?.Invoke(builder.Services);
        // As in Development: every registration must be constructible, and every Vessel service is then resolved.
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }));
        var vessel = VesselServices(builder.Services);
        var host = builder.Build();
        using var scope = host.Services.CreateScope();
        foreach (var type in vessel) Assert.True(scope.ServiceProvider.GetService(type) is not null, type.FullName);
        return host;
    }
}
