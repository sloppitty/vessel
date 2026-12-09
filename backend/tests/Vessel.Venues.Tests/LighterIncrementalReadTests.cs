using System.Text.Json.Nodes;
using Vessel.Infrastructure.Venues.Lighter;

namespace Vessel.Tests;

/// <summary>#184: with a start, trade paging stops once the newest-first trades reach back before it.</summary>
public sealed partial class LighterAdapterTests
{
    private static readonly DateTimeOffset WindowStart = Now.AddMinutes(-20);

    private static string TradeAt(long id, DateTimeOffset at)
    {
        var node = JsonNode.Parse(Trade)!;
        node["trade_id"] = id;
        node["trade_id_str"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        node["timestamp"] = at.ToUnixTimeMilliseconds();
        return node.ToJsonString();
    }

    /// <summary>Each page holds the given trade times, newest first unless stated, and names a next page while one remains.</summary>
    private static Handler PagedTrades(params DateTimeOffset[][] pages) => new()
    {
        Reply = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/trades", StringComparison.Ordinal)) return null;
            var query = request.RequestUri.Query;
            var page = query.Contains("cursor=c", StringComparison.Ordinal)
                ? int.Parse(query[(query.IndexOf("cursor=c", StringComparison.Ordinal) + 8)..].Split('&')[0], System.Globalization.CultureInfo.InvariantCulture)
                : 0;
            var rows = pages[page].Select((at, i) => TradeAt(1000L * page + i + 1, at));
            var next = page + 1 < pages.Length ? $",\"next_cursor\":\"c{page + 1}\"" : "";
            return Response("{\"code\":200,\"trades\":[" + string.Join(",", rows) + "]" + next + "}");
        }
    };

    private static int TradeRequests(Handler handler) =>
        handler.Requests.Count(r => r.Url.Contains("/trades?", StringComparison.Ordinal));

    [Fact]
    public async Task Incremental_read_stops_paging_once_trades_reach_back_before_the_start()
    {
        var pages = Enumerable.Range(0, 5).Select(p => new[] { Now.AddMinutes(-1 - 30 * p), Now.AddMinutes(-15 - 30 * p) }).ToArray();
        using var handler = PagedTrades(pages);
        var result = await Reader(handler).ReadAsync(Account(), Now.AddMinutes(-10), default);
        Assert.Equal(1, TradeRequests(handler));
        Assert.Equal(2, result.Fills.Count);

        // A page remains, so the read stays truncated, but it reaches back before the start: no page-limit notice.
        using var second = PagedTrades(pages);
        var spanning = await Reader(second).ReadAsync(Account(), Now.AddMinutes(-40), default);
        Assert.Equal(2, TradeRequests(second));
        Assert.True(spanning.FillHistoryTruncated);
        Assert.Equal(Now.AddMinutes(-45), spanning.OldestRawFillAtUtc);
        Assert.DoesNotContain(LighterExchange.Mainnet.PageLimitNotice, spanning.HistoryNotice);
    }

    [Fact]
    public async Task Incremental_read_that_never_reaches_the_start_pages_like_the_full_read()
    {
        var pages = Enumerable.Range(0, 6).Select(p => new[] { Now.AddMinutes(-1 - p), Now.AddMinutes(-1.5 - p) }).ToArray();
        using var handler = PagedTrades(pages);
        var result = await Reader(handler).ReadAsync(Account(), Now.AddHours(-1), default);
        using var plainHandler = PagedTrades(pages);
        var expected = await Reader(plainHandler).ReadAsync(Account(), null, default);
        Assert.Equal(LighterExchange.Mainnet.TradePages, TradeRequests(handler));
        Assert.Equal(TradeRequests(plainHandler), TradeRequests(handler));
        Assert.True(result.FillHistoryTruncated);
        Assert.Equal(expected.FillHistoryTruncated, result.FillHistoryTruncated);
        Assert.Equal(expected.OldestRawFillAtUtc, result.OldestRawFillAtUtc);
        Assert.Equal(expected.HistoryNotice, result.HistoryNotice);
        Assert.Contains(LighterExchange.Mainnet.PageLimitNotice, result.HistoryNotice);
        Assert.Equal(expected.Fills.Count, result.Fills.Count);
    }

    [Fact]
    public async Task Pages_that_do_not_run_newest_first_are_read_like_the_full_read()
    {
        // Page 0 runs oldest first, so its oldest row proves nothing about later pages.
        var pages = new[] { new[] { Now.AddMinutes(-30), Now.AddMinutes(-1) }, new[] { Now.AddMinutes(-2) } };
        using var handler = PagedTrades(pages);
        var result = await Reader(handler).ReadAsync(Account(), WindowStart, default);
        Assert.Equal(2, TradeRequests(handler));
        Assert.Equal(3, result.Fills.Count);
        Assert.False(result.FillHistoryTruncated);
    }

    [Fact]
    public async Task Read_without_a_start_pages_to_the_limit()
    {
        var pages = Enumerable.Range(0, 6).Select(p => new[] { Now.AddMinutes(-1 - 30 * p) }).ToArray();
        using var handler = PagedTrades(pages);
        var result = await Reader(handler).ReadAsync(Account(), null, default);
        Assert.Equal(LighterExchange.Mainnet.TradePages, TradeRequests(handler));
        Assert.True(result.FillHistoryTruncated);
        Assert.Contains(LighterExchange.Mainnet.PageLimitNotice, result.HistoryNotice);
    }

    [Theory]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 2)] // The position's market is not in the warm catalogue.
    [InlineData(false, true, 2)] // A trade's market is not in the warm catalogue.
    public async Task Account_read_reloads_a_warm_catalogue_only_for_a_market_it_does_not_list(bool position, bool trade, int loads)
    {
        var old = JsonNode.Parse(Catalogue)!;
        old["order_book_details"]!.AsArray().RemoveAt(0); // BTC, market 1, was not listed when the cache was filled.
        var snapshot = JsonNode.Parse(Snapshot)!;
        if (!position) snapshot["accounts"]![0]!["positions"] = new JsonArray();
        var catalogues = 0;
        using var handler = new Handler
        {
            Reply = request => request.RequestUri!.AbsolutePath.Split('/').Last() switch
            {
                "orderBookDetails" => Response(catalogues++ == 0 && (position || trade) ? old.ToJsonString() : Catalogue),
                "account" => Response(snapshot.ToJsonString()),
                "trades" => Response(trade ? Trades(Trade) : Trades("")),
                _ => null
            }
        };
        var clock = new Clock();
        var cache = new LighterCatalogueCache(clock, LighterExchange.Mainnet.VenueId);
        LighterReader Fresh() => TestCollaborators.Lighter(new HttpClient(new LighterAuthenticationHandler { InnerHandler = handler })
            { BaseAddress = new Uri("https://mainnet.zklighter.elliot.ai") }, clock, new Credentials(null), cache: cache);
        await Fresh().ReadInstrumentsAsync(default);
        var result = await Fresh().ReadAsync(Account(), null, default);
        Assert.Equal(loads, handler.Requests.Count(r => r.Url.Contains("orderBookDetails", StringComparison.Ordinal)));
        Assert.Equal(position ? 1 : 0, result.Snapshot.Positions.Count);
        Assert.Equal(trade ? 1 : 0, result.Fills.Count);
    }
}
