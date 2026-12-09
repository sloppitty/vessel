using System.Text.Json.Nodes;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Risex;

namespace Vessel.Tests;

/// <summary>#184: incremental fill reads from the newest stored fill minus the overlap, with the full read as fallback.</summary>
public sealed partial class RisexAdapterTests
{
    private static readonly DateTimeOffset WindowStart = Now.AddMinutes(-40);

    private static Account RisexAccount()
    {
        var account = new Account(Guid.NewGuid(), Guid.NewGuid(), RisexReader.Id, "Test", TradingMode.Real);
        account.Configure(null, null, null, Address);
        return account;
    }

    private static List<string> History(Routes routes) =>
        routes.Requests.Where(r => r.StartsWith("GET /v1/trade-history?", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task Idle_incremental_read_with_a_warm_catalogue_asks_for_one_window_page()
    {
        var cache = new RisexCatalogueCache(new FixedTime(Now));
        await Reader(cache: cache).Reader.ReadInstrumentsAsync(default);
        // The window starts before the stored fill, so the venue returns that fill again, as the monitor requires.
        var (reader, routes) = Reader(new()
        {
            ["/v1/trade-history"] = $$$"""{"data":{"trades":[{{{Trade("0xopen", "1", "BUY", "BUY", "0.086", "-0.086", Now.AddMinutes(-30))}}}],"page":1,"has_next_page":false}}"""
        }, cache);
        var result = await reader.ReadAsync(RisexAccount(), WindowStart, default);
        Assert.Equal([$"GET /v1/portfolio/details?account={Address}",
            $"GET /v1/trade-history?account={Address}&start_time={Ns(WindowStart)}&end_time={Ns(Now)}&limit=1000&page=1"], routes.Requests);
        Assert.Equal("0xopen", Assert.Single(result.Fills).SourceFillId);
        Assert.False(result.FillHistoryTruncated);
        Assert.Equal(Now.AddMinutes(-30), result.OldestRawFillAtUtc);
    }

    [Fact]
    public async Task Incremental_window_on_one_page_is_read_to_its_end()
    {
        var (reader, routes) = Reader();
        var result = await reader.ReadAsync(RisexAccount(), WindowStart, default);
        Assert.Contains($"start_time={Ns(WindowStart)}&end_time={Ns(Now)}", Assert.Single(History(routes)));
        Assert.Equal(4, result.Fills.Count);
        Assert.False(result.FillHistoryTruncated);
        Assert.Equal(Now.AddDays(-200), result.OldestRawFillAtUtc);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1000)]
    public async Task Window_with_another_page_falls_back_to_the_full_newest_window_read(bool nextPage, int rows)
    {
        var trades = JsonNode.Parse(Trades)!;
        trades["data"]!["has_next_page"] = nextPage;
        if (rows > 0)
            trades["data"]!["trades"] = JsonNode.Parse("[" + string.Join(",", Enumerable.Range(0, rows).Select(i =>
                Trade($"0x{i:x}", "1", "BUY", "BUY", "0.086", "-0.086", Now.AddMinutes(-1)))) + "]");
        var body = trades.ToJsonString();
        var (reader, routes) = Reader(new() { ["/v1/trade-history"] = body });
        var result = await reader.ReadAsync(RisexAccount(), WindowStart, default);
        var history = History(routes);
        Assert.Contains("start_time=", history[0]);
        Assert.All(history.Skip(1), request => Assert.DoesNotContain("start_time=", request));
        Assert.Equal(nextPage ? 3 : 2, history.Count);

        // Exactly the read without a start: the same facts, truncation, boundary and notice.
        var (plain, plainRoutes) = Reader(new() { ["/v1/trade-history"] = body });
        var expected = await plain.ReadAsync(RisexAccount(), null, default);
        Assert.All(History(plainRoutes), request => Assert.DoesNotContain("start_time=", request));
        Assert.Equal(expected.FillHistoryTruncated, result.FillHistoryTruncated);
        Assert.Equal(nextPage, result.FillHistoryTruncated);
        Assert.Equal(expected.OldestRawFillAtUtc, result.OldestRawFillAtUtc);
        Assert.Equal(expected.HistoryNotice, result.HistoryNotice);
        Assert.Equal(expected.OmittedExecutions, result.OmittedExecutions);
        Assert.Equal(expected.Fills, result.Fills);
    }
}
