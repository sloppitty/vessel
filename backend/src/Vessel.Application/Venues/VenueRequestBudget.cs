using System.Collections.Concurrent;
using Vessel.Application.Monitoring;

namespace Vessel.Application.Venues;

/// <summary>Which share of a venue's request budget a read may spend (trk #185).</summary>
public enum VenueReadPriority
{
    /// <summary>Charts, market context, catalogues, discovery, verification and Paper: everything above the monitor reserve.</summary>
    Standard,
    /// <summary>Monitor runs (Check, Refresh, scheduled funding and backfill): the whole budget, reserve included.</summary>
    Monitor
}

/// <summary>
/// The priority of the venue reads started in the current asynchronous flow. Reads are <see cref="VenueReadPriority.Standard"/>
/// unless a monitor run marks its own flow with <see cref="Monitor"/>; the mark ends with the method that set it.
/// </summary>
public static class VenueReadScope
{
    private static readonly AsyncLocal<VenueReadPriority> current = new();

    public static VenueReadPriority Current => current.Value;

    public static Mark Monitor()
    {
        var previous = current.Value;
        current.Value = VenueReadPriority.Monitor;
        return new(previous);
    }

    public readonly struct Mark(VenueReadPriority previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }
}

/// <summary>
/// A venue adapter's documented public request limit, as the weight per minute Vessel spends by default. Each venue module
/// registers one; <see cref="VenueBudgetOptions.WeightPerMinute"/> overrides it.
/// </summary>
/// <param name="Source">Where the venue documents its limit, for operators and reviewers.</param>
public sealed record VenueRequestLimit(string VenueId, int WeightPerMinute, string Source);

/// <summary><c>Vessel:VenueBudget</c>: the shared per-venue request budget (trk #185).</summary>
public sealed class VenueBudgetOptions
{
    public const string Section = "Vessel:VenueBudget";
    /// <summary>The share of each venue's burst that only monitor reads may spend.</summary>
    public int MonitorReservePercent { get; set; } = 50;
    /// <summary>Per venue ID, the request weight Vessel spends per minute, replacing the adapter's default.</summary>
    public Dictionary<string, int> WeightPerMinute { get; set; } = new(StringComparer.Ordinal);

    public void Validate()
    {
        if (MonitorReservePercent is < 0 or > 90)
            throw new InvalidOperationException("Vessel:VenueBudget:MonitorReservePercent must be between 0 and 90.");
        if (WeightPerMinute.Values.Any(v => v is < 1 or > 1_000_000))
            throw new InvalidOperationException("Vessel:VenueBudget:WeightPerMinute values must be between 1 and 1000000.");
    }
}

/// <summary>A read's deadline, stopped while the read waits for budget so the wait never spends the venue's time to answer.</summary>
public interface IVenueReadDeadline
{
    void Pause();
    void Resume();
    /// <summary>How long the whole read (its outermost enclosing read) has waited for budget so far, a wait in progress included.</summary>
    TimeSpan Waited { get; }
}

/// <summary>The bucket after one take: whether this request's weight was taken, and any venue deadline in force.</summary>
/// <param name="Tokens">The tokens left after the take, or the tokens available when nothing was taken.</param>
public readonly record struct VenueBudgetTake(bool Taken, double Tokens, DateTimeOffset? RetryAtUtc);

/// <summary>The server-wide budget rows, on independent connections, never an owner's unit of work.</summary>
public interface IVenueBudgetStore
{
    /// <summary>
    /// One round trip on the venue's bucket: refill it for the time since its last take (at most <paramref name="capacity"/>),
    /// spend <paramref name="charge"/> unconditionally, then spend <paramref name="weight"/> only when no venue deadline is in
    /// force and at least <paramref name="floor"/> tokens stay after <paramref name="need"/>.
    /// </summary>
    Task<VenueBudgetTake> TakeAsync(string venueId, double capacity, double perSecond, double charge, double need, double weight,
        double floor, DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// The shared per-venue request budget (trk #185), one token bucket per venue in PostgreSQL so every API and worker replica
/// spends the same budget. Each bucket refills at the venue's weight per minute and holds at most
/// <see cref="BurstSeconds"/> of it, so the weight taken before requests in any rolling minute is at most 1.5 times the
/// configured weight, and in any ten seconds at most two thirds of it; the adapters' defaults keep both below the venue's
/// documented limit. Monitor reads may spend the whole bucket; other reads leave
/// <see cref="VenueBudgetOptions.MonitorReservePercent"/> of the burst for them. Every request takes its weight before it
/// is sent. A response whose weight grows with its size (Hyperliquid's fill and candle pages) is charged as soon as it
/// arrives; that charge can take the bucket below zero, so such a minute can exceed 1.5 times the weight by the size weight
/// of the responses that arrived in it, and the requests after it wait until the bucket has repaid it.
/// <para>A monitor read the bucket refuses holds the venue's new monitor runs until the bucket would have served it
/// (<see cref="IServerStateStore.HoldVenueBudgetAsync"/>), so the scheduler does not send other accounts into the same empty
/// bucket. The hold is Vessel's own and never a venue deadline.</para>
/// </summary>
public sealed class VenueRequestBudget
{
    /// <summary>The bucket holds half a minute of the per-minute weight.</summary>
    public const double BurstSeconds = 30;
    /// <summary>
    /// How long a read waits for budget before it is refused as rate limited: a standard read at most
    /// <see cref="StandardWait"/> in all, over every request of the read, so with the read's 20-second deadline it still
    /// answers within the browser's 25 seconds; a monitor request at most <see cref="MonitorWait"/> each.
    /// </summary>
    public static readonly TimeSpan StandardWait = TimeSpan.FromSeconds(2), MonitorWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MinimumPause = TimeSpan.FromMilliseconds(20);

    private readonly IVenueBudgetStore store;
    private readonly IServerStateStore server;
    private readonly TimeProvider time;
    private readonly Dictionary<string, int> perMinute = new(StringComparer.Ordinal);
    private readonly double reserve;
    private readonly ConcurrentDictionary<string, long> charges = new(StringComparer.Ordinal);

    public VenueRequestBudget(IVenueBudgetStore store, IServerStateStore server, IEnumerable<VenueRequestLimit> limits,
        VenueBudgetOptions options, TimeProvider time)
    {
        options.Validate();
        this.store = store;
        this.server = server;
        this.time = time;
        foreach (var limit in limits) perMinute[limit.VenueId] = limit.WeightPerMinute;
        foreach (var (venue, weight) in options.WeightPerMinute) perMinute[venue] = weight;
        reserve = options.MonitorReservePercent / 100.0;
    }

    /// <summary>The weight per minute this process spends on <paramref name="venueId"/>, or null when it has no budget.</summary>
    public int? WeightPerMinute(string venueId) => perMinute.TryGetValue(venueId, out var weight) ? weight : null;

    /// <summary>
    /// Takes <paramref name="weight"/> from the venue's budget, waiting for it at most what is left of <see cref="StandardWait"/>
    /// for the enclosing read (or <see cref="MonitorWait"/> for a monitor request). Returns how long it waited.
    /// </summary>
    /// <exception cref="VenueRateLimitException">
    /// The venue's own deadline is in force, or the budget would not have the weight in time (<see cref="VenueRateLimitException.SharedBudget"/>).
    /// </exception>
    /// <param name="deadline">The enclosing read's deadline, paused only while this request waits.</param>
    public async Task<TimeSpan> AcquireAsync(string venueId, int weight, CancellationToken ct, IVenueReadDeadline? deadline = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(weight, 1);
        var started = time.GetUtcNow();
        var startedAt = time.GetTimestamp();
        if (!perMinute.TryGetValue(venueId, out var budget))
        {
            // A venue without a declared budget still honours the shared venue deadline.
            if (await server.VenueRetryAtAsync(venueId, ct) is { } retryAt && retryAt > started)
                throw new VenueRateLimitException(retryAt) { ObservedAtUtc = started };
            return TimeSpan.Zero;
        }
        var monitor = VenueReadScope.Current == VenueReadPriority.Monitor;
        var capacity = budget * BurstSeconds / 60;
        var perSecond = budget / 60.0;
        var floor = monitor ? 0 : capacity * reserve;
        var need = Math.Min(weight, capacity);
        // A standard read's waits share one allowance, so a read of many requests cannot wait past the browser's timeout.
        var patience = monitor ? MonitorWait : StandardWait - (deadline?.Waited ?? TimeSpan.Zero);
        while (true)
        {
            var now = time.GetUtcNow();
            var charge = charges.TryRemove(venueId, out var owed) ? owed : 0;
            VenueBudgetTake take;
            try
            {
                take = await store.TakeAsync(venueId, capacity, perSecond, charge, need, weight, floor, now, ct);
            }
            catch
            {
                if (charge > 0) Owe(venueId, charge);
                throw;
            }
            if (take.RetryAtUtc is { } until && until > now) throw new VenueRateLimitException(until) { ObservedAtUtc = now };
            if (take.Taken) return now - started;
            var ready = now + TimeSpan.FromSeconds(Math.Max(0, need + floor - take.Tokens) / perSecond);
            // Bounded by the time spent waiting as well, so a clock that stands still cannot keep a read waiting.
            if (ready - now + time.GetElapsedTime(startedAt) > patience)
            {
                if (monitor) await HoldAsync(venueId, ready, now);
                throw new VenueRateLimitException(ready) { SharedBudget = true, ObservedAtUtc = now };
            }
            var pause = ready - now;
            deadline?.Pause();
            try { await Task.Delay(pause < MinimumPause ? MinimumPause : pause, time, ct); }
            finally { deadline?.Resume(); }
        }
    }

    /// <summary>
    /// Weight a response turned out to cost after it arrived, taken from the shared bucket at once and unconditionally (it was
    /// spent at the venue already). Only when the database cannot take it does the next request from this process pay it.
    /// </summary>
    public async Task ChargeAsync(string venueId, int weight)
    {
        if (weight <= 0 || !perMinute.TryGetValue(venueId, out var budget)) return;
        try
        {
            // Not cancellable: the weight is spent whether or not the read that caused it still wants its answer.
            await store.TakeAsync(venueId, budget * BurstSeconds / 60, budget / 60.0, weight, 0, 0, 0, time.GetUtcNow(),
                CancellationToken.None);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Owe(venueId, weight);
        }
    }

    private void Owe(string venueId, long weight) => charges.AddOrUpdate(venueId, weight, (_, owed) => owed + weight);

    /// <summary>
    /// Records that the bucket refused a monitor read until <paramref name="until"/>. Best effort: the refusal itself still
    /// reaches the run, which postpones the account either way.
    /// </summary>
    private async Task HoldAsync(string venueId, DateTimeOffset until, DateTimeOffset now)
    {
        try { await server.HoldVenueBudgetAsync(venueId, until, now, CancellationToken.None); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    /// <summary>A venue's 429: its Retry-After deadline, clamped as every deferral is, holds every port on every replica.</summary>
    public Task DeferAsync(string venueId, DateTimeOffset retryAtUtc) =>
        server.DeferVenueAsync(venueId, retryAtUtc, time.GetUtcNow(), CancellationToken.None);
}
