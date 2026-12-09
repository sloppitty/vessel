using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Vessel.Application.Venues;
using Vessel.Infrastructure;
using Vessel.Infrastructure.Venues.Hyperliquid;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>trk #185: one request budget per venue in PostgreSQL, shared by every process and every venue port.</summary>
public sealed class VenueRequestBudgetPostgresTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-09T12:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Venue : HttpMessageHandler
    {
        public Func<string, HttpResponseMessage> Answer = _ => throw new InvalidOperationException("The venue must not be asked.");
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            return Answer(await request.Content!.ReadAsStringAsync(ct));
        }
    }

    /// <summary>One API or worker process: its own container, connection pool and venue clients, on the shared database.</summary>
    private static ServiceProvider Process(CoreDatabase database, Clock clock, Venue? venue = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Vessel"] = database.ConnectionString,
            // One token per second; the bucket holds thirty, half of them kept for monitor reads.
            ["Vessel:VenueBudget:WeightPerMinute:test"] = "60"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddVesselInfrastructure(config);
        services.AddVesselPersistence(config);
        services.AddSingleton<TimeProvider>(clock);
        if (venue is not null) services.AddHttpClient(HyperliquidPerpetualReader.Id).ConfigurePrimaryHttpMessageHandler(() => venue);
        return services.BuildServiceProvider();
    }

    /// <summary>The scope's Hyperliquid adapter, the one instance behind its candle, account and funding ports.</summary>
    private static HyperliquidPerpetualReader Hyperliquid(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredKeyedService<HyperliquidPerpetualReader>(HyperliquidPerpetualReader.Id);

    private static async Task<double> TokensAsync(CoreDatabase database, string venue)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT tokens FROM server_venue_budgets WHERE venue_id = @venue", connection);
        command.Parameters.AddWithValue("venue", venue);
        return (double)(await command.ExecuteScalarAsync())!;
    }

    [PostgresFact]
    public async Task Interactive_reads_stop_at_the_monitor_reserve_and_monitor_reads_spend_it()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var clock = new Clock();
        await using var process = Process(database, clock);
        var budget = process.GetRequiredService<VenueRequestBudget>();

        for (var i = 0; i < 15; i++) await budget.AcquireAsync("test", 1, default);
        Assert.Equal(15, await TokensAsync(database, "test"));
        // Three more would leave twelve of the fifteen reserved tokens: three seconds of refill, longer than a chart read waits.
        var refused = await Assert.ThrowsAsync<VenueRateLimitException>(() => budget.AcquireAsync("test", 3, default));
        Assert.True(refused.SharedBudget);
        Assert.Equal(clock.Now.AddSeconds(3), refused.RetryAtUtc);
        Assert.Equal(15, await TokensAsync(database, "test"));

        using (VenueReadScope.Monitor())
        {
            await budget.AcquireAsync("test", 3, default);
            await budget.AcquireAsync("test", 12, default);
        }
        Assert.Equal(0, await TokensAsync(database, "test"));
        // A refusal above the reserve is Vessel's own and never becomes a venue deadline.
        await using (var scope = process.CreateAsyncScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<Vessel.Application.Monitoring.IServerStateStore>()
                .VenueRetryAtAsync("test", default));

        // The bucket refills at one token per second, to at most thirty.
        clock.Now = clock.Now.AddSeconds(17);
        await budget.AcquireAsync("test", 1, default);
        Assert.Equal(16, await TokensAsync(database, "test"));
        clock.Now = clock.Now.AddMinutes(5);
        await budget.AcquireAsync("test", 1, default);
        Assert.Equal(29, await TokensAsync(database, "test"));
    }

    [PostgresFact]
    public async Task Two_processes_spend_one_budget()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var clock = new Clock();
        await using var api = Process(database, clock);
        await using var worker = Process(database, clock);
        var interactive = api.GetRequiredService<VenueRequestBudget>();
        var monitor = worker.GetRequiredService<VenueRequestBudget>();
        Assert.NotSame(interactive, monitor);
        Assert.Equal((780, 720, 38, 38), (interactive.WeightPerMinute("hyperliquid"), interactive.WeightPerMinute("risex"),
            interactive.WeightPerMinute("lighter"), interactive.WeightPerMinute("lighter-rh")));

        await Task.WhenAll(Enumerable.Range(0, 15).Select(i => (i % 2 == 0 ? interactive : monitor).AcquireAsync("test", 1, default)));
        Assert.Equal(15, await TokensAsync(database, "test"));
        // The worker's chart-priority read sees what the API spent.
        Assert.True((await Assert.ThrowsAsync<VenueRateLimitException>(() => monitor.AcquireAsync("test", 3, default))).SharedBudget);
        using (VenueReadScope.Monitor()) await monitor.AcquireAsync("test", 15, default);
        // And the API sees the worker's monitor read: sixteen seconds pass before a chart read may spend again.
        var refused = await Assert.ThrowsAsync<VenueRateLimitException>(() => interactive.AcquireAsync("test", 1, default));
        Assert.Equal((true, clock.Now.AddSeconds(16)), (refused.SharedBudget, refused.RetryAtUtc));
    }

    [PostgresFact]
    public async Task A_chart_read_429_holds_the_monitor_in_another_process()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var clock = new Clock();
        var apiVenue = new Venue { Answer = _ => Limited(30) };
        var workerVenue = new Venue();
        await using var api = Process(database, clock, apiVenue);
        await using var worker = Process(database, clock, workerVenue);

        await using (var scope = api.CreateAsyncScope())
        {
            var chart = Hyperliquid(scope);
            var refused = await Assert.ThrowsAsync<VenueRateLimitException>(() => chart.ReadCandlesAsync("BTC", "1m", 0, 60_000, default));
            Assert.False(refused.SharedBudget);
        }
        await using (var scope = worker.CreateAsyncScope())
        {
            var account = Hyperliquid(scope);
            using var _ = VenueReadScope.Monitor();
            var held = await Assert.ThrowsAsync<VenueRateLimitException>(() => account.ReadInstrumentsAsync(default));
            Assert.Equal(clock.Now.AddSeconds(30), held.RetryAtUtc);
        }
        Assert.Equal((1, 0), (apiVenue.Requests, workerVenue.Requests));
    }

    [PostgresFact]
    public async Task A_monitor_read_429_holds_chart_reads_in_another_process_with_the_wait_notice()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var clock = new Clock();
        var workerVenue = new Venue { Answer = _ => Limited(7200) };
        var apiVenue = new Venue();
        await using var worker = Process(database, clock, workerVenue);
        await using var api = Process(database, clock, apiVenue);

        await using (var scope = worker.CreateAsyncScope())
        {
            var account = Hyperliquid(scope);
            using var _ = VenueReadScope.Monitor();
            await Assert.ThrowsAsync<VenueRateLimitException>(() => account.ReadInstrumentsAsync(default));
        }
        await using (var scope = api.CreateAsyncScope())
        {
            var chart = Hyperliquid(scope);
            var held = await Assert.ThrowsAsync<VenueRateLimitException>(() => chart.ReadCandlesAsync("BTC", "1m", 0, 60_000, default));
            // Retry-After is clamped to one hour, as before.
            Assert.Equal(clock.Now.AddHours(1), held.RetryAtUtc);
            var notice = VenueFailures.Busy(held);
            Assert.Equal((429, 3600), (notice.StatusCode, notice.RetryAfterSeconds));
        }
        Assert.Equal((1, 0), (workerVenue.Requests, apiVenue.Requests));
    }

    private static HttpResponseMessage Limited(int seconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
        return response;
    }
}
