using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Vessel.Infrastructure.Venues.Hyperliquid;

namespace Vessel.Tests;

/// <summary>
/// trk #206: a test host never reaches a live venue. Every <see cref="IHttpClientFactory"/> client (the venue clients and the
/// default one) whose primary handler is still the real network handler gets a last handler that refuses each request at
/// once, naming the host, and the Hyperliquid stream transport refuses to connect. The production handler chain stays in
/// place, so its configuration can still be inspected. A test that needs a venue injects a stub reader, or a stub primary
/// handler, which is kept.
/// </summary>
internal sealed class VenueNetworkRefusal
{
    private readonly ConcurrentQueue<string> refused = new();

    /// <summary>The refused requests, each as "client host" (the stream as "stream host").</summary>
    public IReadOnlyCollection<string> Refused => refused;

    public void Install(IServiceCollection services)
    {
        // Post-configuration runs after every client's own configuration, so this action sees the final primary handler.
        services.PostConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder =>
        {
            if (builder.PrimaryHandler is HttpClientHandler or SocketsHttpHandler)
                builder.AdditionalHandlers.Add(new RefusedHttp(this, builder.Name ?? ""));
        }));
        services.RemoveAll<IWebSocketTransportFactory>();
        services.AddSingleton<IWebSocketTransportFactory>(new RefusedSockets(this));
    }

    private string Refuse(string client, Uri? uri)
    {
        var host = uri?.Host ?? "(no host)";
        refused.Enqueue($"{client} {host}");
        return $"Test hosts make no outbound network calls: refused {host} (client '{client}'). Inject a stub venue reader or handler.";
    }

    private sealed class RefusedHttp(VenueNetworkRefusal owner, string client) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException(owner.Refuse(client, request.RequestUri));
    }

    private sealed class RefusedSockets(VenueNetworkRefusal owner) : IWebSocketTransportFactory
    {
        public IWebSocketTransport Create() => new Transport(owner);

        private sealed class Transport(VenueNetworkRefusal owner) : IWebSocketTransport
        {
            public Task ConnectAsync(Uri uri, CancellationToken cancellationToken) =>
                throw new WebSocketException(owner.Refuse("stream", uri));
            public Task SendTextAsync(string message, CancellationToken cancellationToken) => throw NotConnected();
            public Task<byte[]?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken) => throw NotConnected();
            public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            private static WebSocketException NotConnected() => new(WebSocketError.InvalidState, "The refused test stream never connected.");
        }
    }
}
