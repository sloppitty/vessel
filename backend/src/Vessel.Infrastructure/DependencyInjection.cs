using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vessel.Infrastructure.Credentials;
using Vessel.Infrastructure.Venues;
using Vessel.Infrastructure.Venues.Lighter;
using Vessel.Application.Credentials;
using Vessel.Application.Monitoring;
using Vessel.Application.Evidence;
using Vessel.Application.MarketData;
using Vessel.Application.Ownership;
using Vessel.Infrastructure.Auth;
using Vessel.Infrastructure.Evidence;
using Vessel.Application.Venues;
using Vessel.Infrastructure.Venues.Hyperliquid;
using Vessel.Infrastructure.Venues.Risex;

namespace Vessel.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddVesselInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(TimeProvider.System);
        AddVenueHosts(services, config);
        AddVenueBudget(services, config);
        // Venue modules register their descriptor and adapter ports; use cases find them by venue ID.
        // Catalogue caches hold public data only and outlive the scoped adapters.
        services.AddSingleton(VenueDescriptor.Manual);
        services.AddSingleton<HyperliquidCatalogueCache>();
        services.AddSingleton(HyperliquidRequestWeights.Limit);
        services.AddVenueModule(HyperliquidPerpetualReader.Descriptor, (sp, client) =>
        {
            client.BaseAddress = Hosts(sp).BaseUri(nameof(VenueHostOptions.Hyperliquid));
            client.Timeout = TimeSpan.FromSeconds(20);
        }, (sp, client) => ActivatorUtilities.CreateInstance<HyperliquidPerpetualReader>(sp, client, true));
        // RISEx: public reads by address, no credential. The API's firewall rejects some default user agents.
        services.AddSingleton<RisexCatalogueCache>();
        services.AddSingleton(RisexReader.Limit);
        services.AddVenueModule(RisexReader.Descriptor, (sp, client) =>
        {
            client.BaseAddress = Hosts(sp).BaseUri(nameof(VenueHostOptions.Risex));
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Vessel/1.0 (self-hosted trading journal; read-only)");
        }, (sp, client) => ActivatorUtilities.CreateInstance<RisexReader>(sp, client));
        // Lighter and Lighter on Robinhood Chain: one protocol module, one configured instance per exchange, each with
        // its own client, catalogue cache and reader. The read-only token is added per request by the exchange's own
        // handler. No redirects, so Authorization cannot leave the venue host.
        foreach (var exchange in LighterExchange.All)
        {
            var id = exchange.VenueId;
            services.AddKeyedSingleton(id, (sp, _) => new LighterCatalogueCache(sp.GetRequiredService<TimeProvider>(), id));
            services.AddSingleton(exchange.RequestLimit);
            services.AddVenueModule(exchange.Descriptor, (sp, client) =>
            {
                client.BaseAddress = Hosts(sp).BaseUri(exchange.HostSection);
                client.Timeout = TimeSpan.FromSeconds(20);
            }, (sp, client) => new LighterReader(client, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<VenueRequestBudget>(),
                sp.GetRequiredService<IAccountCredentialReader>(), sp.GetRequiredKeyedService<LighterCatalogueCache>(id), exchange),
                builder => builder.AddHttpMessageHandler(() => new LighterAuthenticationHandler(exchange.Name))
                    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false }));
        }
        services.AddScoped<IVenueRegistry, VenueRegistry>();
        services.AddSingleton<CandleCache>();
        services.AddSingleton<MarketContextCache>();
        services.AddSingleton<MarketStreamLimiter>();
        services.AddSingleton<IWebSocketTransportFactory, ClientWebSocketTransportFactory>();
        services.AddSingleton<IMarketStream>(sp => new HyperliquidMarketStream(sp.GetRequiredService<IWebSocketTransportFactory>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<HyperliquidMarketStream>>(),
            Hosts(sp).StreamUri(nameof(VenueHostOptions.Hyperliquid))));
        AddEvidenceStorage(services, config);
        services.AddVesselCredentials(config);
        services.AddHttpContextAccessor();
        services.AddScoped<IJournalOwnerContext, HttpJournalOwnerContext>();
        services.TryAddScoped<OwnerScopeAssignment>();
        // Wallet sign-in is the only authentication. The identity module registers the owner directory
        // (AddVesselIdentityDirectory) and, for the API only, the session scheme and authorization (AddVesselIdentityApi).
        return services;
    }

    private static readonly Type[] VenuePorts =
    [
        typeof(IPerpetualVenueReader), typeof(IVenueOrderReader), typeof(ICandleReader), typeof(IMarketContextReader),
        typeof(IVenueAccountDiscovery), typeof(IVenueCredentialVerifier)
    ];

    /// <summary>
    /// Registers a venue module: its descriptor, one logger-free HttpClient named after the venue, and every venue port
    /// the adapter implements, forwarded to one adapter per scope keyed by venue ID, so several venues may share an
    /// adapter type (Lighter exchanges). A later registration of a port wins in the registry.
    /// </summary>
    private static void AddVenueModule<TAdapter>(this IServiceCollection services, VenueDescriptor descriptor,
        Action<IServiceProvider, HttpClient> configureClient, Func<IServiceProvider, HttpClient, TAdapter> create,
        Action<IHttpClientBuilder>? configureBuilder = null) where TAdapter : class
    {
        services.AddSingleton(descriptor);
        var name = descriptor.Id;
        var client = services.AddHttpClient(name, configureClient).RemoveAllLoggers();
        configureBuilder?.Invoke(client);
        services.AddKeyedScoped(name, (sp, _) => create(sp, sp.GetRequiredService<IHttpClientFactory>().CreateClient(name)));
        foreach (var port in VenuePorts.Where(port => port.IsAssignableFrom(typeof(TAdapter))))
            services.AddScoped(port, sp => sp.GetRequiredKeyedService<TAdapter>(name));
    }

    /// <summary>
    /// Venue hosts are configuration (<c>Vessel:Venues</c>), validated at startup so a bad value fails fast and the
    /// message names only the key. Defaults are the production hosts.
    /// </summary>
    private static void AddVenueHosts(IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<VenueHostOptions>().Bind(config.GetSection(VenueHostOptions.Section)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<VenueHostOptions>, VenueHostValidation>();
    }

    /// <summary>
    /// trk #185: <c>Vessel:VenueBudget</c>, validated at startup, and the one shared request budget every venue adapter
    /// spends. Its buckets live in PostgreSQL (<see cref="IVenueBudgetStore"/>), so every replica spends the same budget.
    /// </summary>
    private static void AddVenueBudget(IServiceCollection services, IConfiguration config)
    {
        var options = new VenueBudgetOptions();
        config.GetSection(VenueBudgetOptions.Section).Bind(options);
        options.Validate();
        services.TryAddSingleton(options);
        // Venue adapters are built for database-free system metadata too; the stores open the database only when a request
        // spends the budget.
        services.TryAddSingleton(sp => new VenueRequestBudget(
            new DeferredVenueBudgetStore(() => sp.GetRequiredService<IVenueBudgetStore>()),
            new DeferredServerState(() => sp.GetRequiredService<IServerStateStore>()),
            sp.GetServices<VenueRequestLimit>(), sp.GetRequiredService<VenueBudgetOptions>(), sp.GetRequiredService<TimeProvider>()));
    }

    private sealed class DeferredVenueBudgetStore(Func<IVenueBudgetStore> store) : IVenueBudgetStore
    {
        public Task<VenueBudgetTake> TakeAsync(string venueId, double capacity, double perSecond, double charge, double need,
            double weight, double floor, DateTimeOffset now, CancellationToken ct) =>
            store().TakeAsync(venueId, capacity, perSecond, charge, need, weight, floor, now, ct);
    }

    private sealed class DeferredServerState(Func<IServerStateStore> server) : IServerStateStore
    {
        public Task<DateTimeOffset?> VenueRetryAtAsync(string venueId, CancellationToken ct) => server().VenueRetryAtAsync(venueId, ct);
        public Task<IReadOnlyDictionary<string, DateTimeOffset>> VenueRetriesAsync(CancellationToken ct) => server().VenueRetriesAsync(ct);
        public Task DeferVenueAsync(string venueId, DateTimeOffset retryAtUtc, DateTimeOffset now, CancellationToken ct) =>
            server().DeferVenueAsync(venueId, retryAtUtc, now, ct);
        public Task<DateTimeOffset?> VenueBudgetHeldUntilAsync(string venueId, CancellationToken ct) =>
            server().VenueBudgetHeldUntilAsync(venueId, ct);
        public Task HoldVenueBudgetAsync(string venueId, DateTimeOffset untilUtc, DateTimeOffset now, CancellationToken ct) =>
            server().HoldVenueBudgetAsync(venueId, untilUtc, now, ct);
        public Task<ServerMonitorHeartbeat?> HeartbeatAsync(CancellationToken ct) => server().HeartbeatAsync(ct);
        public Task RecordHeartbeatAsync(string deployment, DateTimeOffset now, CancellationToken ct) =>
            server().RecordHeartbeatAsync(deployment, now, ct);
    }

    private static VenueHostOptions Hosts(IServiceProvider sp) => sp.GetRequiredService<IOptions<VenueHostOptions>>().Value;

    /// <summary>Shared by the API and explicit offline evidence-copy command.</summary>
    public static void AddEvidenceStorage(IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<EvidenceSettings>().Bind(config.GetSection(EvidenceSettings.Section))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<EvidenceSettings>, EvidenceStorageValidation>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<EvidenceSettings>>().Value;
            return new EvidenceLimits(settings.MaxUploadBytes, settings.MaxPerPlay);
        });
        services.AddSingleton<IAmazonS3>(sp =>
        {
            var s3 = sp.GetRequiredService<IOptions<EvidenceSettings>>().Value.Storage.S3;
            return new AmazonS3Client(new BasicAWSCredentials(s3.AccessKeyId, s3.SecretAccessKey), new AmazonS3Config
            {
                ServiceURL = s3.Endpoint,
                AuthenticationRegion = s3.Region,
                ForcePathStyle = s3.ForcePathStyle,
                // Use SigV4 payload signing, not optional AWS-only streaming checksum trailers.
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                Timeout = TimeSpan.FromSeconds(30),
                MaxErrorRetry = 2
            });
        });
        services.AddSingleton<IEvidenceObjectStore>(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<EvidenceSettings>>().Value.Storage;
            if (settings.Provider == EvidenceSettings.S3Provider)
                return new S3EvidenceObjectStore(sp.GetRequiredService<IAmazonS3>(), settings.S3.Bucket);
            var contentRoot = sp.GetRequiredService<IHostEnvironment>().ContentRootPath;
            return new LocalEvidenceObjectStore(Path.GetFullPath(settings.Local.RootPath, contentRoot));
        });
    }
}
