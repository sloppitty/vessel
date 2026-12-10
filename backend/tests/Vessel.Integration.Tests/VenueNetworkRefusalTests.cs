using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Infrastructure.Venues.Hyperliquid;

namespace Vessel.Tests;

/// <summary>
/// trk #206: a <see cref="CoreApiFactory"/> host never reaches a live venue. With a database the shared venue budget lets
/// a real venue read through, so without the refusal these reads went to the production venue hosts.
/// </summary>
public sealed class VenueNetworkRefusalTests
{
    [PostgresTheory]
    [InlineData("hyperliquid", "api.hyperliquid.xyz")]
    [InlineData("risex", "api.rise.trade")]
    public async Task A_real_venue_read_is_refused_before_the_network_and_answers_as_a_venue_failure(string venue, string host)
    {
        await using var database = await CoreDatabase.CreateAsync();
        var (owner, account) = await AccountAsync(database, venue);
        await using var factory = new CoreApiFactory(owner, connection: database.ConnectionString);
        using var client = factory.AuthorizedClient();
        var response = await client.GetAsync($"/api/accounts/{account}/market-context?instrument=BTC");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains("The venue market read failed. Try again later.", await response.Content.ReadAsStringAsync());
        Assert.Equal($"{venue} {host}", Assert.Single(factory.RefusedVenueRequests));
    }

    [PostgresFact]
    public async Task A_stub_primary_handler_is_kept_and_the_market_stream_is_refused()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var (owner, account) = await AccountAsync(database, "hyperliquid");
        var stub = new Stub();
        await using var factory = new CoreApiFactory(owner, connection: database.ConnectionString,
            configure: services => services.AddHttpClient("hyperliquid").ConfigurePrimaryHttpMessageHandler(() => stub));
        using var client = factory.AuthorizedClient();
        await client.GetAsync($"/api/accounts/{account}/market-context?instrument=BTC");
        // The read went to the stub, not to the refusal.
        Assert.Contains("metaAndAssetCtxs", stub.Bodies.First());
        Assert.Empty(factory.RefusedVenueRequests);

        await using var socket = factory.Services.GetRequiredService<IWebSocketTransportFactory>().Create();
        var refused = await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri("wss://api.hyperliquid.xyz/ws"), default));
        Assert.Contains("refused api.hyperliquid.xyz", refused.Message);
        Assert.Equal("stream api.hyperliquid.xyz", Assert.Single(factory.RefusedVenueRequests));
    }

    private static async Task<(Guid Owner, Guid Account)> AccountAsync(CoreDatabase database, string venue)
    {
        var owner = Guid.NewGuid();
        var account = new Account(Guid.NewGuid(), owner, venue, "Synthetic refused account", TradingMode.Real);
        account.Configure(null, "0x" + new string('a', 40), null);
        await using var db = database.Context(owner);
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return (owner, account.Id);
    }

    /// <summary>Records each request body and answers with an empty JSON array.</summary>
    private sealed class Stub : HttpMessageHandler
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
        }
    }
}
