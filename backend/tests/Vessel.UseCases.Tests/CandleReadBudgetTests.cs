using Vessel.Application.Common;
using Vessel.Application.MarketData;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;

namespace Vessel.Tests;

public sealed class CandleReadBudgetTests
{
    private const long Minute = 60_000, Hour = 3_600_000;

    private sealed class Reader : ICandleReader
    {
        public string VenueId => "hyperliquid";
        public int Reads;
        public Func<long, long, IReadOnlyList<VenueCandle>>? Rows;
        public Task<IReadOnlyList<VenueCandle>> ReadCandlesAsync(string contractId, string interval, long fromMs, long toMs, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Rows?.Invoke(fromMs, toMs) ?? []);
        }
    }

    private static (CandleService Service, Guid AccountId) Service(Reader reader, CandleCache cache, TimeProvider clock, Guid? ownerId = null)
    {
        var owner = ownerId ?? Guid.NewGuid();
        var store = new MemoryWorkspaceStore(owner);
        var account = new Account(Guid.NewGuid(), owner, "hyperliquid", "Synthetic market", TradingMode.Real);
        store.Accounts.Add(account);
        return (new CandleService(store, TestVenues.With(reader), cache, clock, new CoreOwner(owner)), account.Id);
    }

    // Venue-style aligned opens: one candle per interval from the first aligned open in the window.
    private static IReadOnlyList<VenueCandle> Aligned(long from, long to, long step)
    {
        var rows = new List<VenueCandle>();
        for (var open = (from + step - 1) / step * step; open <= to; open += step)
            rows.Add(new(open, open + step - 1, "1", "2", "0.5", "1.5", "10", 3));
        return rows;
    }

    [Fact]
    public async Task Requests_within_one_end_time_bucket_share_a_venue_read_and_closed_candles()
    {
        var clock = new ManualTime(SecurityFixture.Now);
        var reader = new Reader { Rows = (from, to) => Aligned(from, to, Hour) };
        var (service, id) = Service(reader, new CandleCache(clock), clock);
        var hourStart = SecurityFixture.Now.ToUnixTimeMilliseconds() - 10 * Hour;
        var first = await service.CandlesAsync(id, "BTC", "1h", hourStart + 1_234, default);
        var second = await service.CandlesAsync(id, "BTC", "1h", hourStart + 3_599_999, default);
        Assert.Equal(1, reader.Reads);
        // Each response matches what a read ending exactly at its own end time returns.
        foreach (var (response, end) in new[] { (first, hourStart + 1_234), (second, hourStart + 3_599_999) })
        {
            var expected = Aligned(end - 500 * Hour, end, Hour).TakeLast(500).Select(c => c.OpenTime).ToList();
            Assert.Equal(expected, response.Candles.Select(c => c.OpenTime).ToList());
            Assert.Equal(end, response.RequestedTo);
            Assert.Equal(end - 500 * Hour, response.RequestedFrom);
            Assert.All(response.Candles, c => Assert.True(c.OpenTime <= end));
        }
        // The next hour is another window.
        await service.CandlesAsync(id, "BTC", "1h", hourStart + Hour, default);
        Assert.Equal(2, reader.Reads);
    }

    [Theory]
    [InlineData("3d", 3 * 86_400_000L)]
    [InlineData("1w", 7 * 86_400_000L)]
    [InlineData("1M", 31 * 86_400_000L)]
    public async Task Calendar_interval_windows_stay_exact_so_the_oldest_requested_candle_is_kept(string interval, long step)
    {
        // 3d, 1w and 1M candles open on calendar boundaries, not on multiples of their length from the epoch: a window
        // shifted to the end of the hour would start after this request's oldest candle and drop it.
        var clock = new ManualTime(SecurityFixture.Now);
        var end = SecurityFixture.Now.ToUnixTimeMilliseconds() - 30 * 86_400_000L;
        end = end / Hour * Hour + 30 * Minute;
        var from = end - 500 * step;
        var reads = new List<(long From, long To)>();
        var reader = new Reader
        {
            Rows = (fromMs, toMs) =>
            {
                reads.Add((fromMs, toMs));
                return [new(from + 10 * Minute, from + step - 1, "1", "2", "0.5", "1.5", "10", 3),
                    new(end - Hour, end + step, "1", "2", "0.5", "1.5", "10", 3)];
            }
        };
        var (service, id) = Service(reader, new CandleCache(clock), clock);
        var response = await service.CandlesAsync(id, "BTC", interval, end, default);
        Assert.Equal([(from, end)], reads);
        Assert.Equal([from + 10 * Minute, end - Hour], response.Candles.Select(c => c.OpenTime).ToList());
    }

    [Fact]
    public async Task Live_minute_windows_still_expire_after_the_live_lifetime()
    {
        var clock = new ManualTime(SecurityFixture.Now);
        var reader = new Reader { Rows = (from, to) => Aligned(from, to, Minute) };
        var (service, id) = Service(reader, new CandleCache(clock), clock);
        await service.CandlesAsync(id, "BTC", "1m", null, default);
        clock.Advance(TimeSpan.FromSeconds(5));
        await service.CandlesAsync(id, "BTC", "1m", null, default);
        Assert.Equal(1, reader.Reads);
        clock.Advance(CandleCache.Lifetime);
        await service.CandlesAsync(id, "BTC", "1m", null, default);
        Assert.Equal(2, reader.Reads);
    }

    [Fact]
    public async Task Cache_misses_beyond_the_per_user_limit_are_refused_and_hits_and_other_users_are_not()
    {
        var clock = new ManualTime(SecurityFixture.Now);
        var reader = new Reader();
        var cache = new CandleCache(clock);
        var (service, id) = Service(reader, cache, clock);
        var start = SecurityFixture.Now.ToUnixTimeMilliseconds() - 1_000 * Hour;
        for (var index = 0; index < CandleCache.MaxUserReadsPerMinute; index++)
            await service.CandlesAsync(id, "BTC", "1h", start + index * Hour, default);
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            service.CandlesAsync(id, "BTC", "1h", start + 999 * Hour, default));
        Assert.Equal(429, refused.StatusCode);
        Assert.Equal("rate-limited", refused.Code);
        Assert.Equal(60, refused.RetryAfterSeconds);
        Assert.Equal(CandleCache.MaxUserReadsPerMinute, reader.Reads);
        // A cached window is still served, and another user has their own budget.
        await service.CandlesAsync(id, "BTC", "1h", start, default);
        var (other, otherId) = Service(reader, cache, clock);
        await other.CandlesAsync(otherId, "BTC", "1h", start + 999 * Hour, default);
        Assert.Equal(CandleCache.MaxUserReadsPerMinute + 1, reader.Reads);
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.CandlesAsync(id, "BTC", "1h", start + 998 * Hour, default);
    }

    [Fact]
    public async Task Refresh_still_forces_a_read_once_per_series_and_minute()
    {
        var clock = new ManualTime(SecurityFixture.Now);
        var reader = new Reader();
        var (service, id) = Service(reader, new CandleCache(clock), clock);
        await service.CandlesAsync(id, "BTC", "1h", null, default);
        await service.CandlesAsync(id, "BTC", "1h", null, default, "true");
        Assert.Equal(2, reader.Reads);
        var refused = await Assert.ThrowsAsync<ProblemException>(() => service.CandlesAsync(id, "BTC", "1h", null, default, "true"));
        Assert.Equal(429, refused.StatusCode);
        Assert.Equal(2, reader.Reads);
    }
}
