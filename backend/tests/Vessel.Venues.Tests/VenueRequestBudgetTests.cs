using System.Net;
using System.Text;
using System.Text.Json;
using Vessel.Application.Venues;
using Vessel.Infrastructure.Venues.Common;
using Vessel.Infrastructure.Venues.Hyperliquid;
using Vessel.Infrastructure.Venues.Risex;

namespace Vessel.Tests;

/// <summary>trk #185: every venue request takes its declared weight from the shared budget before it is sent.</summary>
public sealed class VenueRequestBudgetTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-09T12:00:00Z");

    /// <summary>Records every take; answers with <see cref="Answer"/>, by default a full bucket that always takes.</summary>
    private sealed class Rows : IVenueBudgetStore
    {
        public readonly List<(string Venue, double Weight, double Charge, double Floor, double Capacity)> Takes = [];
        public Func<int, VenueBudgetTake>? Answer;

        public Task<VenueBudgetTake> TakeAsync(string venueId, double capacity, double perSecond, double charge, double need,
            double weight, double floor, DateTimeOffset now, CancellationToken ct)
        {
            lock (Takes)
            {
                Takes.Add((venueId, weight, charge, floor, capacity));
                return Task.FromResult(Answer?.Invoke(Takes.Count) ?? new VenueBudgetTake(true, capacity - weight, null));
            }
        }
    }

    private sealed class Fixed(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    private static VenueRequestBudget Budget(Rows rows, TimeProvider time, IEnumerable<VenueRequestLimit> limits,
        Vessel.Application.Monitoring.IServerStateStore? server = null) =>
        new(rows, server ?? new MonitorServerState(), limits, new VenueBudgetOptions(), time);

    private sealed class Routes(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Candles(int count) => "[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
        $$"""{"t":{{i * 60_000L}},"T":{{i * 60_000L + 59_999}},"s":"BTC","i":"1m","o":"1","h":"2","l":"0.5","c":"1.5","v":"10","n":1}""")) + "]";

    [Fact]
    public void Hyperliquid_info_types_weigh_what_the_venue_documents()
    {
        Assert.Equal(2, HyperliquidRequestWeights.Base("clearinghouseState"));
        Assert.Equal(2, HyperliquidRequestWeights.Base("spotClearinghouseState"));
        foreach (var type in new[] { "meta", "spotMeta", "userFills", "userFillsByTime", "historicalOrders", "frontendOpenOrders",
                     "metaAndAssetCtxs", "userFunding", "candleSnapshot", "allPerpMetas", "perpDexs", "userAbstraction" })
            Assert.Equal(20, HyperliquidRequestWeights.Base(type));
        using var hundred = JsonDocument.Parse("[" + string.Join(",", Enumerable.Repeat("{}", 100)) + "]");
        Assert.Equal(5, HyperliquidRequestWeights.Extra("userFills")!(hundred));
        Assert.Equal(5, HyperliquidRequestWeights.Extra("historicalOrders")!(hundred));
        Assert.Equal(5, HyperliquidRequestWeights.Extra("userFunding")!(hundred));
        Assert.Equal(1, HyperliquidRequestWeights.Extra("candleSnapshot")!(hundred));
        Assert.Null(HyperliquidRequestWeights.Extra("clearinghouseState"));
        Assert.Equal(780, HyperliquidRequestWeights.Limit.WeightPerMinute);
    }

    [Fact]
    public async Task A_hyperliquid_candle_read_takes_its_weight_first_and_is_charged_for_its_size_when_it_arrives()
    {
        var rows = new Rows();
        var time = new Fixed(Now);
        var budget = Budget(rows, time, [HyperliquidRequestWeights.Limit]);
        var handler = new Routes((_, body) => JsonDocument.Parse(body).RootElement.GetProperty("type").GetString() == "candleSnapshot"
            ? Json(Candles(130)) : Json("""{"universe":[{"name":"BTC","szDecimals":5,"maxLeverage":50,"isDelisted":false}]}"""));
        var reader = TestCollaborators.Hyperliquid(new HttpClient(handler) { BaseAddress = new("https://api.hyperliquid.xyz/") }, time,
            budget: budget);

        Assert.Equal(130, (await reader.ReadCandlesAsync("BTC", "1m", 0, 130 * 60_000L, default)).Count);
        await reader.ReadInstrumentsAsync(default);

        // candleSnapshot weighs 20; its 130 candles add 2 (one per 60), taken from the shared bucket as soon as the candles
        // arrive, so no restart or other process can lose them.
        Assert.Equal([("hyperliquid", 20d, 0d), ("hyperliquid", 0d, 2d), ("hyperliquid", 20d, 0d)],
            rows.Takes.Select(t => (t.Venue, t.Weight, t.Charge)));
        // The burst is half a minute of 780 per minute; a read outside a monitor run leaves half of it as the monitor's reserve.
        Assert.All(rows.Takes.Where(t => t.Weight > 0), t => Assert.Equal((390d, 195d), (t.Capacity, t.Floor)));
        // The size charge is taken whatever the bucket holds.
        Assert.Equal((390d, 0d), (rows.Takes[1].Capacity, rows.Takes[1].Floor));
    }

    [Fact]
    public async Task A_risex_request_weighs_one_and_a_monitor_run_may_spend_the_reserve()
    {
        var rows = new Rows();
        var time = new Fixed(Now);
        var budget = Budget(rows, time, [RisexReader.Limit]);
        var handler = new Routes((_, _) => Json("""
            {"data":{"markets":[{"market_id":"1","quote_asset_symbol":"USDC","active":true,"category":"crypto",
             "config":{"name":"BTC/USDC","step_size":"0.00001","step_price":"0.1","max_leverage":"50","unlocked":true}}]}}
            """));
        var reader = new RisexReader(new HttpClient(handler) { BaseAddress = new("https://api.rise.trade/") }, time, budget,
            new RisexCatalogueCache(time));

        await reader.ReadInstrumentsAsync(default);
        using (VenueReadScope.Monitor())
            await new RisexReader(new HttpClient(handler) { BaseAddress = new("https://api.rise.trade/") }, time, budget,
                new RisexCatalogueCache(time)).ReadInstrumentsAsync(default);

        Assert.Equal([("risex", 1d, 180d), ("risex", 1d, 0d)], rows.Takes.Select(t => (t.Venue, t.Weight, t.Floor)));
        Assert.Equal(VenueReadPriority.Standard, VenueReadScope.Current);
    }

    [Fact]
    public async Task A_read_the_budget_cannot_serve_in_time_is_refused_without_a_request_or_a_stored_deadline()
    {
        // 60 per minute: one token per second. 3 tokens short is longer than a chart read waits (2 s); 20 short is longer
        // than a monitor read waits (15 s).
        var limit = new VenueRequestLimit("test", 60, "test");
        var server = new MonitorServerState();
        foreach (var (monitor, shortBy) in new[] { (false, 3d), (true, 20d) })
        {
            var rows = new Rows { Answer = _ => new(false, 1 + (monitor ? 0 : 15) - shortBy, null) };
            var budget = Budget(rows, new Fixed(Now), [limit], server);
            var mark = monitor ? VenueReadScope.Monitor() : default(VenueReadScope.Mark?);
            try
            {
                var error = await Assert.ThrowsAsync<VenueRateLimitException>(() => budget.AcquireAsync("test", 1, default));
                Assert.True(error.SharedBudget);
                Assert.Equal(Now.AddSeconds(shortBy), error.RetryAtUtc);
                Assert.Single(rows.Takes);
            }
            finally { mark?.Dispose(); }
            // Only a refused monitor read holds the venue's new monitor runs, until the bucket would have served it.
            Assert.Equal(monitor ? Now.AddSeconds(20) : null, await server.VenueBudgetHeldUntilAsync("test", default));
        }
        Assert.Null(await server.VenueRetryAtAsync("test", default));
    }

    [Fact]
    public async Task A_standard_read_waits_for_the_budget_at_most_two_seconds_over_all_its_requests()
    {
        var time = new ManualTime(Now);
        // Each request first finds the bucket 1.5 s short (one token per second, 15 reserved): the first waits 1.5 s and is
        // served; the second would wait another 1.5 s, past the read's 2 s in all, and is refused without being sent.
        var rows = new Rows { Answer = take => take == 2 ? new(true, 15, null) : new(false, 1 + 15 - 1.5, null) };
        var budget = Budget(rows, time, [new VenueRequestLimit("test", 60, "test")]);
        var handler = new Routes((_, _) => Json("{}"));
        var http = new BoundedJsonHttp(new HttpClient(handler) { BaseAddress = new("https://venue.invalid/") }, time, budget, "test",
            new StrictJson("invalid"), "unavailable", "timed out");
        var read = http.ReadBoundedAsync(async ct =>
        {
            using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/a"), 1, ct)) { }
            using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/b"), 1, ct)) { }
            return true;
        }, default);
        await time.WhenTimerDue(Now.AddSeconds(1.5));
        time.Advance(TimeSpan.FromSeconds(1.5));
        var refused = await Assert.ThrowsAsync<VenueRateLimitException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(refused.SharedBudget);
        Assert.Equal((1, 3), (handler.Requests, rows.Takes.Count));
    }

    [Fact]
    public async Task Waiting_for_the_budget_stops_the_read_deadline()
    {
        var time = new ManualTime(Now);
        // The second request finds the bucket 12 tokens short (12 s at one per second), after the venue took 10 s to answer
        // the first: 22 s in all, past the 20 s read deadline unless the wait stops it.
        var rows = new Rows { Answer = take => take == 2 ? new(false, 1 - 12, null) : new(true, 5, null) };
        var budget = Budget(rows, time, [new VenueRequestLimit("test", 60, "test")]);
        var handler = new Routes((_, _) =>
        {
            if (time.GetUtcNow() == Now) time.Advance(TimeSpan.FromSeconds(10));
            return Json("{}");
        });
        var http = new BoundedJsonHttp(new HttpClient(handler) { BaseAddress = new("https://venue.invalid/") }, time, budget, "test",
            new StrictJson("invalid"), "unavailable", "timed out");
        Task<bool> read;
        using (VenueReadScope.Monitor())
            read = http.ReadBoundedAsync(async ct =>
            {
                using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/a"), 1, ct)) { }
                using (await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/b"), 1, ct)) { }
                return true;
            }, default);
        await time.WhenTimerDue(Now.AddSeconds(22));
        time.Advance(TimeSpan.FromSeconds(12));
        Assert.True(await read.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, handler.Requests);
        Assert.Equal(3, rows.Takes.Count);
    }

    [Fact]
    public async Task A_429_on_one_port_holds_every_other_port_of_the_venue()
    {
        var server = new MonitorServerState();
        var time = new Fixed(Now);
        var charts = new Routes((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(TimeSpan.FromSeconds(30)) }
        });
        var chart = TestCollaborators.Hyperliquid(new HttpClient(charts) { BaseAddress = new("https://api.hyperliquid.xyz/") }, time,
            budget: Budget(new Rows(), time, [], server));
        var refused = await Assert.ThrowsAsync<VenueRateLimitException>(() => chart.ReadCandlesAsync("BTC", "1m", 0, 60_000, default));
        Assert.False(refused.SharedBudget);
        Assert.Equal(Now.AddSeconds(30), await server.VenueRetryAtAsync(HyperliquidPerpetualReader.Id, default));

        // Another scope's reader (the monitor's account read) is held by the same deadline and never asks the venue.
        var monitorRoutes = new Routes((_, _) => throw new InvalidOperationException("The venue must not be asked."));
        var monitorReader = TestCollaborators.Hyperliquid(new HttpClient(monitorRoutes) { BaseAddress = new("https://api.hyperliquid.xyz/") },
            time, budget: Budget(new Rows(), time, [], server));
        using (VenueReadScope.Monitor())
        {
            var held = await Assert.ThrowsAsync<VenueRateLimitException>(() => monitorReader.ReadInstrumentsAsync(default));
            Assert.Equal(Now.AddSeconds(30), held.RetryAtUtc);
        }
        Assert.Equal(0, monitorRoutes.Requests);
        // The owner sees the wait notice with the venue's remaining time, not a venue failure.
        var notice = VenueFailures.Busy(refused);
        Assert.Equal((429, "rate-limited", 30), (notice.StatusCode, notice.Code, notice.RetryAfterSeconds));
    }

    /// <summary>A clock whose timers fire only when the test advances it.</summary>
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() { lock (timers) return now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<Timer> due;
            lock (timers)
            {
                now += by;
                due = timers.Where(t => t.Due <= now).ToList();
                foreach (var timer in due) timer.Due = null;
            }
            foreach (var timer in due) timer.Fire();
        }

        public async Task WhenTimerDue(DateTimeOffset at)
        {
            for (var i = 0; i < 500; i++)
            {
                lock (timers) if (timers.Any(t => t.Due == at)) return;
                await Task.Delay(10);
            }
            throw new TimeoutException("No timer became due at " + at.ToString("O"));
        }

        private sealed class Timer(ManualTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due;
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.timers)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                    if (!owner.timers.Contains(this)) owner.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (owner.timers) owner.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
