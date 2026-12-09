using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Vessel.Application.MarketData;

namespace Vessel.Tests;

/// <summary>
/// Issue #189: real HTTP JSON from the Plays, Activity, Review, Overview summary and Notifications routes, recorded in
/// <c>frontend/src/test/contracts/*-api.json</c> and parsed there by the browser guards (<c>api-contract.test.ts</c>). Each
/// recorded request keeps the path the browser builds, so a renamed field or query parameter fails one side or the other.
/// Regenerate with <c>VESSEL_UPDATE_CONTRACT_FIXTURES=1</c>.
/// </summary>
public sealed class ApiContractFixtureTests
{
    /// <summary>
    /// The golden journal (synthetic, docs/architecture/golden-journal.md) served by the real API over PostgreSQL on its
    /// fixed clock, so its times are recorded as they are.
    /// </summary>
    [PostgresFact]
    public async Task Journal_http_json_matches_the_browser_contract_fixtures()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var j = await GoldenJournalPostgresTests.SeedAsync(database);
        var outbound = new RefusedOutbound();
        await using var factory = new CoreApiFactory(GoldenJournal.Owner, connection: database.ConnectionString, configure: services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new GoldenClock());
            // The journal's marks, never a venue's: a later registration wins in the registry.
            services.AddSingleton<IMarketContextReader>(new FixedMarks("hyperliquid",
                new("AVAX", GoldenJournal.AvaxMark, GoldenJournal.AvaxMark, null, null, "0", "0", "0", null),
                new("ETH", GoldenJournal.EthMark, GoldenJournal.EthMark, null, null, "0", "0", "0", null)));
            services.AddSingleton<IMarketContextReader>(new FixedMarks("risex"));
            outbound.Install(services);
        });
        using var client = factory.AuthorizedClient();
        async Task<JsonObject> Get(string path)
        {
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {text}");
            using var document = JsonDocument.Parse(text);
            return ContractFixtures.Exchange(path, document.RootElement);
        }
        string Play(string name) => $"/api/plays/{j.Play[name].Id}";
        string Fills(Guid account, string operation) =>
            $"/api/activity/fills?accountId={account}&operationId={Uri.EscapeDataString(operation)}";

        // P1 is a scored Closed long; P8 an Open short, half filled; the progress view also holds the Planned P9.
        await ContractFixtures.AssertMatchesAsync("plays-api.json", new JsonObject
        {
            ["listAll"] = await Get("/api/plays?view=all"),
            ["listProgress"] = await Get("/api/plays?view=progress"),
            ["counts"] = await Get("/api/plays/counts"),
            ["closedPlay"] = await Get(Play("P1")),
            ["openPlay"] = await Get(Play("P8")),
            ["closedExecution"] = await Get(Play("P1") + "/execution"),
            ["openExecution"] = await Get(Play("P8") + "/execution"),
            ["history"] = await Get(Play("P1") + "/history"),
        }, fixedClock: true);

        // The linked P1 round trip, and AVAX: an unassigned long still open after a partial exit and an add.
        await ContractFixtures.AssertMatchesAsync("activity-api.json", new JsonObject
        {
            ["page"] = await Get("/api/activity?page=1&pageSize=50"),
            ["accountPage"] = await Get($"/api/activity?accountId={j.Gross.Id}&page=1&pageSize=5"),
            ["linkedFills"] = await Get(Fills(j.Gross.Id, j.Operation("a3", "long"))),
            ["openFills"] = await Get(Fills(j.Gross.Id, j.Operation("a15", "long"))),
        }, fixedClock: true);

        await ContractFixtures.AssertMatchesAsync("review-api.json", new JsonObject
        {
            ["document"] = await Get("/api/review?period=all&portfolio=all"),
            ["exclusions"] = await Get("/api/review/exclusions?period=all&portfolio=all"),
            ["unanswered"] = await Get("/api/review/process?period=all&portfolio=all&lane=unanswered"),
            // `week` is optional in the browser guard: record a reporting week so a rename of it fails the frontend test.
            ["currentWeek"] = await Get("/api/review?period=all&portfolio=all&week=current"),
        }, fixedClock: true);

        await ContractFixtures.AssertMatchesAsync("overview-summary-api.json", new JsonObject
        {
            ["byPortfolio"] = await Get("/api/overview/summary?groupBy=portfolio&period=30&scope=all"),
            ["byAccount"] = await Get("/api/overview/summary?groupBy=account&period=all&scope=all"),
        }, fixedClock: true);
        Assert.Equal(0, outbound.Attempts);
    }

    /// <summary>
    /// A test notification delivered by the notifications module, then read through every browser route: head, pages,
    /// stream frames, claim, read all, read one and preferences.
    /// </summary>
    [VesselEventPostgresFact]
    public async Task Notification_http_json_matches_the_browser_contract_fixture()
    {
        await using var runtime = await NotificationOwnerTests.Runtime.CreateAsync();
        await runtime.DeliverAsync(await runtime.RequestAsync(runtime.First));
        var outbound = new RefusedOutbound();
        await using var factory = new CoreApiFactory(runtime.First, connection: runtime.Database.ConnectionString, configure: outbound.Install);
        using var client = factory.AuthorizedClient();
        async Task<JsonElement> Read(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {text}");
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        async Task<JsonObject> Get(string path)
        {
            using var response = await client.GetAsync(path);
            return ContractFixtures.Exchange(path, await Read(response));
        }
        async Task<JsonObject> Post(string path, object? body = null)
        {
            using var response = body is null ? await client.PostAsync(path, null) : await client.PostAsJsonAsync(path, body);
            return ContractFixtures.Exchange(path, await Read(response));
        }

        var head = await Get("/api/notifications/head");
        var unread = await Get("/api/notifications?tab=unread&page=1&pageSize=25");
        var item = unread["body"]!["items"]!.AsArray().Single()!;
        Assert.Equal("unread", item["state"]!.GetValue<string>());
        var nextCursor = head["body"]!["nextCursor"]!.GetValue<string>();
        var (status, frame) = await StreamFramesAsync(client, nextCursor[..(nextCursor.LastIndexOf('.') + 1)] + "0");
        var claim = await Post("/api/notifications/claim");
        var readAll = await Post("/api/notifications/read", new { upTo = nextCursor });
        Assert.Equal(1, readAll["body"]!["read"]!.GetValue<int>());
        var read = await Post($"/api/notifications/{item["id"]!.GetValue<string>()}/read");
        Assert.Equal("read", read["body"]!["state"]!.GetValue<string>());
        var all = await Get("/api/notifications?tab=all&page=1&pageSize=25");
        var preferences = await Get("/api/notifications/preferences");

        await ContractFixtures.AssertMatchesAsync("notifications-api.json", new JsonObject
        {
            ["head"] = head,
            ["unreadPage"] = unread,
            ["streamStatus"] = JsonNode.Parse(status.GetRawText()),
            ["streamNotification"] = JsonNode.Parse(frame.GetRawText()),
            ["claim"] = claim,
            ["read"] = read,
            ["allPage"] = all,
            ["preferences"] = preferences,
            ["readAll"] = readAll,
        });
        Assert.Equal(0, outbound.Attempts);
    }

    /// <summary>The `notifications` status frame and the `notification` frame the event stream sends after <paramref name="cursor"/>.</summary>
    private static async Task<(JsonElement Status, JsonElement Frame)> StreamFramesAsync(HttpClient client, string cursor)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await client.GetAsync("/api/events/stream?after=0&notificationsAfter=" + cursor,
            HttpCompletionOption.ResponseHeadersRead, stop.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(stop.Token));
        JsonElement? status = null, frame = null;
        while (await reader.ReadLineAsync(stop.Token) is { } line && line != ": keepalive" && (status is null || frame is null))
        {
            if (line is not ("event: notifications" or "event: notification")) continue;
            var data = (await reader.ReadLineAsync(stop.Token))!;
            Assert.StartsWith("data: ", data);
            using var json = JsonDocument.Parse(data[6..]);
            if (line == "event: notifications") status ??= json.RootElement.Clone();
            else frame ??= json.RootElement.Clone();
        }
        await stop.CancelAsync();
        Assert.NotNull(status);
        Assert.NotNull(frame);
        return (status.Value, frame.Value);
    }

    private sealed class FixedMarks(string venueId, params VenueMarketContext[] marks) : IMarketContextReader
    {
        public string VenueId => venueId;
        public Task<IReadOnlyList<VenueMarketContext>> ReadMarketContextsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<VenueMarketContext>>(marks);
    }

    /// <summary>Refuses and counts every venue HTTP request, so a recording never holds live market data.</summary>
    private sealed class RefusedOutbound
    {
        private int attempts;
        public int Attempts => Volatile.Read(ref attempts);

        public void Install(IServiceCollection services) => services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = new Refusing(this)));

        private sealed class Refusing(RefusedOutbound owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.attempts);
                throw new HttpRequestException("Contract fixture tests make no venue requests.");
            }
        }
    }
}
