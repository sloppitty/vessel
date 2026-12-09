using System.Text.Json;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Hyperliquid;

namespace Vessel.Tests;

/// <summary>#184: incremental fill reads from the newest stored fill minus the overlap, with the full read as fallback.</summary>
public sealed partial class HyperliquidAdapterTests
{
    private static readonly DateTimeOffset WindowStart = DateTimeOffset.FromUnixTimeMilliseconds(StateTime).AddMinutes(-10);
    private static readonly string KnownState = Mutate(State, node => node["assetPositions"]!.AsArray().RemoveAt(5));

    private static Account HyperliquidAccount()
    {
        var account = new Account(Guid.NewGuid(), Guid.NewGuid(), HyperliquidPerpetualReader.Id, "Test", TradingMode.Real);
        account.Configure(null, null, null, Address);
        return account;
    }

    private static string ManyFills(int count, long newest = StateTime - 1000) => "[" + string.Join(",", Enumerable.Range(0, count).Select(i =>
        Mutate(Fill, node => { node["tid"] = (9007199254740993L + i).ToString(); node["time"] = newest - i; }))) + "]";

    private static (FixtureHandler Handler, Queue<string> Bodies) Queued()
    {
        var bodies = new Queue<string>();
        return (new FixtureHandler((_, _) => Task.FromResult(Json(bodies.Dequeue()))), bodies);
    }

    private static JsonElement Payload(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task Idle_incremental_read_with_warm_metadata_asks_only_for_the_window()
    {
        var clock = new TestClock();
        var cache = new HyperliquidCatalogueCache(clock);
        var (handler, bodies) = Queued();
        using (handler)
        {
            using var client = Client(handler);
            foreach (var body in new[] { Meta, KnownState, $"[{Fill}]", "\"default\"", SpotMeta, "{\"balances\":[]}" }) bodies.Enqueue(body);
            await new HyperliquidPerpetualReader(client, clock, TestCollaborators.NoBudget(clock), cache).ReadAsync(HyperliquidAccount(), null, CancellationToken.None);
            var first = handler.Requests.Count;
            // The window starts before the stored fill, so the venue returns that fill again, as the monitor requires.
            foreach (var body in new[] { KnownState, $"[{Fill}]", "\"default\"", "{\"balances\":[]}" }) bodies.Enqueue(body);
            clock.Advance(TimeSpan.FromSeconds(20));
            var result = await new HyperliquidPerpetualReader(client, clock, TestCollaborators.NoBudget(clock), cache).ReadAsync(HyperliquidAccount(), WindowStart, CancellationToken.None);

            var idle = handler.Requests.Skip(first).Select(r => Payload(r.Body)).ToList();
            Assert.Equal(["clearinghouseState", "userFillsByTime", "userAbstraction", "spotClearinghouseState"],
                idle.Select(p => p.GetProperty("type").GetString()));
            var window = idle[1];
            Assert.Equal(WindowStart.ToUnixTimeMilliseconds(), window.GetProperty("startTime").GetInt64());
            Assert.False(window.TryGetProperty("endTime", out _));
            Assert.False(window.GetProperty("aggregateByTime").GetBoolean());
            Assert.Equal("18446744073709551615", Assert.Single(result.Fills).SourceFillId);
            Assert.False(result.FillHistoryTruncated);
            Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(StateTime - 1000), result.OldestRawFillAtUtc);
            Assert.Empty(bodies);
        }
    }

    [Fact]
    public async Task Incremental_window_below_the_bound_is_read_to_its_end()
    {
        using var handler = Fixtures(Meta, KnownState, ManyFills(3));
        using var client = Client(handler);
        var result = await TestCollaborators.Hyperliquid(client, new TestClock()).ReadAsync(HyperliquidAccount(), WindowStart, CancellationToken.None);
        Assert.Equal("userFillsByTime", Payload(handler.Requests[2].Body).GetProperty("type").GetString());
        Assert.Equal(3, result.Fills.Count);
        Assert.False(result.FillHistoryTruncated);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(StateTime - 1002), result.OldestRawFillAtUtc);
        Assert.DoesNotContain(handler.Requests, r => Payload(r.Body).GetProperty("type").GetString() == "userFills");
    }

    [Theory]
    [InlineData(1999, false)]
    [InlineData(2000, true)]
    public async Task Window_at_the_bound_falls_back_to_the_full_newest_window_read(int newest, bool truncated)
    {
        var full = ManyFills(newest);
        var responses = new[] { Meta, KnownState, ManyFills(2000, StateTime - 500_000), full, "\"default\"", SpotMeta, "{\"balances\":[]}" };
        using var handler = new FixtureHandler((index, _) => Task.FromResult(Json(responses[index])));
        using var client = Client(handler);
        var result = await TestCollaborators.Hyperliquid(client, new TestClock()).ReadAsync(HyperliquidAccount(), WindowStart, CancellationToken.None);
        Assert.Equal(["meta", "clearinghouseState", "userFillsByTime", "userFills", "userAbstraction", "spotMeta", "spotClearinghouseState"],
            handler.Requests.Select(r => Payload(r.Body).GetProperty("type").GetString()));

        // Exactly the read without a start: the same facts, truncation, boundary and notice.
        using var plain = Fixtures(Meta, KnownState, full);
        using var plainClient = Client(plain);
        var expected = await TestCollaborators.Hyperliquid(plainClient, new TestClock()).ReadAsync(HyperliquidAccount(), null, CancellationToken.None);
        Assert.Equal("userFills", Payload(plain.Requests[2].Body).GetProperty("type").GetString());
        Assert.Equal(truncated, result.FillHistoryTruncated);
        Assert.Equal(expected.FillHistoryTruncated, result.FillHistoryTruncated);
        Assert.Equal(expected.OldestRawFillAtUtc, result.OldestRawFillAtUtc);
        Assert.Equal(expected.HistoryNotice, result.HistoryNotice);
        Assert.Equal(expected.Fills.Select(f => f.SourceFillId), result.Fills.Select(f => f.SourceFillId));
    }

    [Fact]
    public async Task Read_without_a_start_is_the_full_newest_window_read()
    {
        using var handler = Fixtures(Meta, KnownState, $"[{Fill}]");
        using var client = Client(handler);
        IPerpetualVenueReader reader = TestCollaborators.Hyperliquid(client, new TestClock());
        var result = await reader.ReadAsync(HyperliquidAccount(), null, CancellationToken.None);
        Assert.Equal(["meta", "clearinghouseState", "userFills", "userAbstraction", "spotMeta", "spotClearinghouseState"],
            handler.Requests.Select(r => Payload(r.Body).GetProperty("type").GetString()));
        Assert.False(result.FillHistoryTruncated);
    }
}
