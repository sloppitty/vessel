using System.Text.Json;
using Vessel.Application.Venues;

namespace Vessel.Infrastructure.Venues.Common;

/// <summary>
/// Bounded venue reads: one deadline for a whole multi-request read, a response size cap, strict parsing and
/// duplicate-key rejection. Failures become <see cref="VenueReadException"/> with the venue's safe messages.
/// Every request first takes its weight from the venue's shared <see cref="VenueRequestBudget"/> (trk #185); the read's
/// deadline stops while it waits, so waiting for the budget never eats the time the venue has to answer. A standard read
/// waits at most <see cref="VenueRequestBudget.StandardWait"/> in all, so it still ends within the browser's timeout. A 429
/// stores the venue's Retry-After deadline for every port and replica before it is thrown.
/// Stateless apart from its constructor arguments and safe for concurrent use; an adapter creates one and keeps it
/// for its own lifetime, never longer than the HttpClient it was given.
/// </summary>
public sealed class BoundedJsonHttp(HttpClient httpClient, TimeProvider timeProvider, VenueRequestBudget budget, string venueId,
    StrictJson json, string unavailable, string timedOut, int maxResponseBytes = 4 * 1024 * 1024, int maxDepth = 32)
{
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private const int InitialCapacity = 16384;
    private static readonly AsyncLocal<ReadClock?> Clock = new();

    /// <summary>Runs <paramref name="read"/> under one deadline and maps transport and parse failures.</summary>
    public async Task<T> ReadBoundedAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // ResponseHeadersRead does not apply HttpClient.Timeout to streamed bodies.
        // Bound the entire operation, not each individual request.
        using var deadline = new CancellationTokenSource(Deadline, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        // Flows into this read's requests only; an enclosing read's clock stops with it.
        Clock.Value = new ReadClock(deadline, timeProvider, Clock.Value);
        try
        {
            var result = await read(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new VenueReadException(timedOut);
        }
        catch (HttpRequestException)
        {
            throw new VenueReadException(unavailable);
        }
        catch (IOException)
        {
            throw new VenueReadException(unavailable);
        }
        catch (JsonException)
        {
            throw json.Invalid();
        }
        catch (InvalidOperationException)
        {
            throw json.Invalid();
        }
    }

    /// <summary>
    /// Takes <paramref name="weight"/> from the venue's budget, sends <paramref name="request"/> and parses a bounded JSON
    /// body. <paramref name="extraWeight"/> is the weight the venue adds for the size of the response, charged to the shared
    /// budget as soon as the response is parsed. The caller disposes the document.
    /// </summary>
    public async Task<JsonDocument> SendAsync(HttpRequestMessage request, int weight, CancellationToken cancellationToken,
        Func<JsonDocument, int>? extraWeight = null)
    {
        await budget.AcquireAsync(venueId, weight, cancellationToken, Clock.Value);
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            var now = timeProvider.GetUtcNow();
            var retry = response.Headers.RetryAfter;
            var delta = retry?.Delta ?? TimeSpan.FromSeconds(60);
            var deadline = retry?.Date?.ToUniversalTime() ??
                (delta > VenueRateLimitException.MaxDelay ? now + VenueRateLimitException.MaxDelay : now + delta);
            // No response body, request URL or authorization information crosses the adapter boundary. The deadline holds
            // every port on every replica, whichever read met it.
            await budget.DeferAsync(venueId, deadline);
            throw new VenueRateLimitException(VenueRateLimitException.Clamp(deadline, now)) { ObservedAtUtc = now };
        }
        if (!response.IsSuccessStatusCode)
            throw new VenueReadException(unavailable)
            {
                IsDeterministicSourceFailure = response.StatusCode is System.Net.HttpStatusCode.BadRequest or
                    System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.UnprocessableEntity
            };
        if (response.Content.Headers.ContentLength > maxResponseBytes)
            throw json.Invalid();

        // ContentLength only sizes the first allocation; the actual byte count is enforced below whatever it claims.
        var declared = response.Content.Headers.ContentLength;
        var capacity = declared is > 0 ? (int)Math.Min(declared.Value, maxResponseBytes) : InitialCapacity;
        using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var bytes = new MemoryStream(capacity);
        var buffer = new byte[16384];
        int count;
        while ((count = await body.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (bytes.Length + count > maxResponseBytes)
                throw json.Invalid();
            bytes.Write(buffer, 0, count);
        }
        // Parse the stream's own array without copying it. The array is a fresh, unpooled allocation that nothing
        // else writes to, so the document can keep referencing it after this method returns.
        var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length),
            new JsonDocumentOptions { MaxDepth = maxDepth });
        try
        {
            json.RejectDuplicateProperties(document.RootElement);
            if (extraWeight is not null) await budget.ChargeAsync(venueId, extraWeight(document));
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>
    /// One read's deadline, stopped while any of its requests waits for the budget and moved later by that wait. Stopping
    /// a read also stops the reads that enclose it.
    /// </summary>
    private sealed class ReadClock(CancellationTokenSource deadline, TimeProvider time, ReadClock? parent) : IVenueReadDeadline
    {
        private readonly Lock gate = new();
        private DateTimeOffset due = time.GetUtcNow() + Deadline;
        private DateTimeOffset stoppedAt;
        private TimeSpan waited;
        private int waiting;

        public TimeSpan Waited
        {
            get
            {
                // The outermost read's clock stops with every wait of the reads inside it, so it holds the whole read's total.
                if (parent is not null) return parent.Waited;
                lock (gate) return waiting > 0 ? waited + (time.GetUtcNow() - stoppedAt) : waited;
            }
        }

        public void Pause()
        {
            lock (gate)
            {
                if (waiting++ == 0)
                {
                    stoppedAt = time.GetUtcNow();
                    Set(Timeout.InfiniteTimeSpan);
                }
            }
            parent?.Pause();
        }

        public void Resume()
        {
            lock (gate)
            {
                if (--waiting == 0)
                {
                    var now = time.GetUtcNow();
                    waited += now - stoppedAt;
                    due += now - stoppedAt;
                    var left = due - now;
                    // A deadline that was already spent stays spent; CancelAfter does nothing once it has fired.
                    Set(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                }
            }
            parent?.Resume();
        }

        private void Set(TimeSpan delay)
        {
            // A shared catalogue load can outlive the read that started it; that read's deadline is gone, not moved.
            try { deadline.CancelAfter(delay); }
            catch (ObjectDisposedException) { }
        }
    }
}
