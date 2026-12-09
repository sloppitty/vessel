using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vessel.Application.MarketData;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Common;

namespace Vessel.Infrastructure.Venues.Risex;

/// <summary>
/// Read-only RISEx perpetuals adapter. Every read is public and keyed by the account's EVM address; Vessel holds no
/// session key and never signs. Composition supplies an HttpClient with BaseAddress https://api.rise.trade/ and an
/// explicit User-Agent (the API's firewall rejects some default client strings).
/// </summary>
public sealed partial class RisexReader(HttpClient httpClient, TimeProvider timeProvider, VenueRequestBudget budget,
    RisexCatalogueCache catalogueCache)
    : IPerpetualVenueReader, IVenueOrderReader, ICandleReader, IMarketContextReader, IVenueFundingReader
{
    // https://developer.rise.trade/llms.txt, checked October 5, 2026; shapes observed live the same day.
    // All timestamps are nanoseconds as decimal strings. See docs/architecture/risex-integration.md.
    public const string Id = "risex";
    private const string InvalidResponse = "RISEx returned an invalid or unsupported response.";
    private const string QuoteAsset = "USDC";
    private const int PageSize = 1000;
    private const int MaxFillPages = 2;
    private const int MaxCandles = 5000;
    private static readonly StrictJson Json = new(InvalidResponse);

    /// <summary>Native candle intervals in nanoseconds. Other intervals silently fall back to 1m upstream, so they are never requested.</summary>
    private static readonly IReadOnlyDictionary<string, long> IntervalMs = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["1m"] = 60_000L, ["5m"] = 300_000L, ["15m"] = 900_000L, ["1h"] = 3_600_000L,
        ["4h"] = 14_400_000L, ["1d"] = 86_400_000L, ["1w"] = 604_800_000L
    };

    public static readonly VenueDescriptor Descriptor = new(Id, "RISEx", "read-only", VenueSources.EvmAddress,
        // The order reader reads bounded order history and TP/SL records, not /v1/orders/open: no current book (owner
        // decision, October 19, 2026). Protection coverage is labelled "current book not read" instead.
        new VenueCapabilities(Sync: true, Instruments: true, Orders: true, Candles: true, MarketContext: true, Stream: false, StablecoinWallet: false,
            CurrentOrderBook: false),
        QuoteAsset: QuoteAsset, TradeUrlTemplate: "https://www.rise.trade/trade/{instrument}",
        Intervals: [.. IntervalMs.Keys], PriceRule: PriceRules.TickSize,
        CandleNotice: "RISEx trade candles from the venue's chart data. Refresh to update; prices are trade candles, not fills.",
        MarketContextNotice: "RISEx market context: mark and index price, 24-hour quote volume, open interest in base units and the current hourly funding rate. Not a fill or valuation.",
        Logo: VenueLogos.Risex);

    private const string HistoryNotice =
        "Incomplete history: the latest RISEx fills only, at most 2,000 per refresh; older fills are not imported. " +
        "Closed PnL is net of fees as RISEx reports it. Account value is RISEx cross-margin equity in USDC.";
    private const string OrdersNotice =
        "RISEx orders: the latest 1,000 order records and TP/SL orders. A triggered TP/SL fills through a new order of its own.";

    public string VenueId => Id;

    // One per reader: the reader owns the injected HttpClient for its own (scoped) lifetime.
    private readonly BoundedJsonHttp Http = new(httpClient, timeProvider, budget, Id, Json, "RISEx is unavailable. Try again later.",
        "RISEx read timed out.");

    /// <summary>
    /// trk #185: RISEx counts requests, not weights: 500 per ten seconds per IP (https://developer.rise.trade/reference/general-information.md,
    /// recorded in docs/architecture/risex-integration.md). Every endpoint weighs 1, and Vessel spends 720 per minute by
    /// default: with the budget's half-minute burst, at most 480 in any ten seconds.
    /// </summary>
    internal static readonly VenueRequestLimit Limit = new(Id, 720,
        "https://developer.rise.trade/reference/general-information.md (500 requests per 10 seconds per IP)");
    private const int RequestWeight = 1;

    private async Task<JsonDocument> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
        return await Http.SendAsync(request, RequestWeight, ct);
    }

    private static JsonElement Data(JsonDocument document) => Json.Property(document.RootElement, "data");

    // ---- Catalogue ----

    /// <summary>A RISEx market and the Vessel key it maps to. Retired markets keep their key for history but are never selectable.</summary>
    internal sealed record RisexMarket(string MarketId, string Key, bool Active, VenueInstrument Instrument);

    /// <param name="OutOfScopeIds">Markets proven outside Vessel's scope (not quoted in USDC); their fills are not omissions.</param>
    internal sealed record RisexCatalogue(IReadOnlyList<RisexMarket> Markets, IReadOnlySet<string>? OutOfScopeIds = null)
    {
        public bool OutOfScope(string marketId) => OutOfScopeIds?.Contains(marketId) == true;
        public RisexMarket? ById(string marketId) => Markets.FirstOrDefault(m => m.MarketId == marketId);
        public RisexMarket? ActiveByKey(string key) => Markets.FirstOrDefault(m => m.Active && m.Key == key);
    }

    // "BTC/USDC", or "DOGE/USDC [deprecated-1779958099]" for a retired market beside a live one.
    [GeneratedRegex(@"^(?<asset>[A-Za-z0-9]{1,24})/USDC(?<retired> \[deprecated-\d{1,20}\])?$")]
    private static partial Regex MarketName();

    /// <param name="loaded">Called when this call starts the catalogue read, so the catalogue is as new as the read.</param>
    private Task<RisexCatalogue> CatalogueAsync(CancellationToken ct, bool refresh = false, Action? loaded = null) => catalogueCache.GetAsync(token =>
        Http.ReadBoundedAsync(async bounded =>
        {
            using var document = await GetAsync("/v1/markets", bounded);
            return ReadCatalogue(Data(document));
        }, token), ct, refresh, loaded);

    internal static RisexCatalogue ReadCatalogue(JsonElement data)
    {
        var markets = new List<RisexMarket>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var outOfScope = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Json.Array(Json.Property(data, "markets")).EnumerateArray())
        {
            var id = Json.Text(Json.Property(item, "market_id"), 20);
            if (!id.All(char.IsAsciiDigit) || !ids.Add(id)) throw Json.Invalid();
            var config = Json.Property(item, "config");
            var match = MarketName().Match(Json.Text(Json.Property(config, "name")));
            // Another quote asset is out of scope. A USDC name the map cannot classify is left out rather than
            // guessed, and its fills count as omitted, not out of scope.
            if (Json.Text(Json.Property(item, "quote_asset_symbol"), 16) != QuoteAsset) { outOfScope.Add(id); continue; }
            if (!match.Success) continue;
            var key = match.Groups["asset"].Value;
            var active = !match.Groups["retired"].Success && Json.Boolean(Json.Property(item, "active")) &&
                Json.Boolean(Json.Property(config, "unlocked"));
            if (active && !activeKeys.Add(key)) throw Json.Invalid();
            var leverage = Json.Positive(Json.Property(config, "max_leverage"));
            if (leverage != decimal.Truncate(leverage) || leverage > 1000) throw Json.Invalid();
            var category = Json.TextOrEmpty(Json.Property(item, "category"), 32);
            markets.Add(new(id, key, active, new VenueInstrument(key, Decimals(Json.Positive(Json.Property(config, "step_size"))),
                (int)leverage, QuoteAsset, Json.Positive(Json.Property(config, "step_price")),
                MarketCategories.Normalize(category), id)));
        }
        return new(markets, outOfScope);
    }

    private static int Decimals(decimal step)
    {
        var places = (decimal.GetBits(step / 1.0000000000000000000000000000m)[3] >> 16) & 0xff;
        return Math.Min(places, 28);
    }

    public async Task<IReadOnlyList<VenueInstrument>> ReadInstrumentsAsync(CancellationToken cancellationToken) =>
        await Http.ReadBoundedAsync<IReadOnlyList<VenueInstrument>>(async token =>
            (await CatalogueAsync(token)).Markets.Where(m => m.Active).Select(m => m.Instrument).ToList(), cancellationToken);

    // ---- Account ----

    private static string Address(string? publicAddress) => EvmAddress.Require(publicAddress).ToLowerInvariant();

    public Task<PerpetualVenueReadResult> ReadAsync(string sourceId, CancellationToken cancellationToken) =>
        ReadAsync(sourceId, null, cancellationToken);

    public Task<PerpetualVenueReadResult> ReadAsync(Account account, DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken) =>
        ReadAsync(account.SourceId ?? throw new VenueReadException("Account source is unavailable."), fillsFromUtc, cancellationToken);

    private Task<PerpetualVenueReadResult> ReadAsync(string sourceId, DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken)
    {
        var address = Address(sourceId);
        var latest = timeProvider.GetUtcNow().AddMinutes(5);
        return Http.ReadBoundedAsync(async token =>
        {
            // #184: the cached catalogue, reloaded below only when this read names a market it does not list.
            var loaded = false;
            var catalogue = await CatalogueAsync(token, loaded: () => loaded = true);
            using var portfolio = await GetAsync($"/v1/portfolio/details?account={address}", token);
            var observedAt = timeProvider.GetUtcNow();
            // Phase 2, item 14a (F-13): every page shares one end cut taken before the first, so a trade arriving between
            // pages cannot shift page 2. Later trades are read by the next refresh, whose cut overlaps this one's window.
            var cut = observedAt.ToUnixTimeMilliseconds() * 1_000_000;
            var (pages, hasNextPage) = await TradePagesAsync(address, cut, fillsFromUtc, token);
            try
            {
                if (!loaded && (NamesUnknownMarket(OpenPositionMarkets(Data(portfolio)), catalogue) ||
                    pages.Any(page => NamesUnknownMarket(TradeMarkets(Data(page)), catalogue))))
                    catalogue = await CatalogueAsync(token, refresh: true);
                var snapshot = ReadSnapshot(Data(portfolio), catalogue, observedAt, out var positionsComplete);
                var fills = new List<VenueFill>();
                var omitted = new HashSet<(string Market, string Trade)>();
                // Phase 2, item 7: the markers of every row left out, unrecognized markets and empty P&L (D-22) alike.
                var omissions = new Dictionary<(string, string), VenueOmission>();
                var fillCoverage = new RawFillReadCoverage();
                foreach (var page in pages)
                {
                    var data = Data(page);
                    var pageOmissions = new List<VenueOmission>();
                    fills.AddRange(ReadFills(data, catalogue, latest, omitted, cut, pageOmissions));
                    foreach (var left in pageOmissions) omissions.TryAdd((left.Kind, left.SourceId), left);
                    fillCoverage.Observe(Json.Property(data, "trades"), row => Nanoseconds(Json.Property(row, "time"), latest));
                }
                return new PerpetualVenueReadResult(snapshot,
                    catalogue.Markets.Where(m => m.Active).Select(m => m.Instrument).ToList(),
                    // Identical copies across pages collapse; a changed copy is kept for the store to record as a conflict (14c).
                    fills.Distinct().OrderByDescending(f => f.OccurredAtUtc).ToList(),
                    OmissionNotice(omitted.Count, Count(omissions.Values, ExecutionOmission.MissingPnl), Count(omissions.Values, ExecutionOmission.Fee),
                        Count(omissions.Values, ExecutionOmission.UnrecognizedRow)) is { } omission ? HistoryNotice + " " + omission : HistoryNotice,
                    PositionsComplete: positionsComplete,
                    // An incremental window is one page below the page size with no next page (TradePagesAsync): not truncated.
                    FillHistoryTruncated: hasNextPage || fillCoverage.Count == MaxFillPages * PageSize,
                    OldestRawFillAtUtc: fillCoverage.OldestAtUtc,
                    OmittedExecutions: omitted.Count + omissions.Values.Count(o => o.Kind != ExecutionOmission.UnrecognizedMarket))
                { Omissions = omissions.Values.ToList() };
            }
            finally
            {
                foreach (var page in pages) page.Dispose();
            }
        }, cancellationToken);
    }

    /// <summary>
    /// The trade-history pages of one read, all cut at <paramref name="cut"/>. #184: with a start, one page from it; when
    /// that page holds the whole window (no next page, below the page size) it is the read. Otherwise the newest-window
    /// read of up to <see cref="MaxFillPages"/> pages replaces it, with the same truncation rule as a read without a start.
    /// </summary>
    private async Task<(List<JsonDocument> Pages, bool HasNextPage)> TradePagesAsync(string address, long cut, DateTimeOffset? fromUtc,
        CancellationToken token)
    {
        var pages = new List<JsonDocument>();
        try
        {
            if (fromUtc is { } from)
            {
                var start = Math.Max(0, from.ToUnixTimeMilliseconds()) * 1_000_000;
                var window = await GetAsync($"/v1/trade-history?account={address}&start_time={start}&end_time={cut}&limit={PageSize}&page=1", token);
                pages.Add(window);
                var data = Data(window);
                if (!Json.Boolean(Json.Property(data, "has_next_page")) && Json.Array(Json.Property(data, "trades")).GetArrayLength() < PageSize)
                    return (pages, false);
                window.Dispose();
                pages.Clear();
            }
            var hasNextPage = false;
            for (var page = 1; page <= MaxFillPages; page++)
            {
                var history = await GetAsync($"/v1/trade-history?account={address}&end_time={cut}&limit={PageSize}&page={page}", token);
                pages.Add(history);
                hasNextPage = Json.Boolean(Json.Property(Data(history), "has_next_page"));
                if (!hasNextPage) break;
            }
            return (pages, hasNextPage);
        }
        catch
        {
            foreach (var page in pages) page.Dispose();
            throw;
        }
    }

    /// <summary>#184: whether any of the market IDs is one the catalogue neither lists nor proves out of scope. Malformed rows are left to the parser.</summary>
    private static bool NamesUnknownMarket(IEnumerable<JsonElement> ids, RisexCatalogue catalogue) =>
        ids.Any(id => id.ValueKind == JsonValueKind.String && id.GetString() is { } market &&
            catalogue.ById(market) is null && !catalogue.OutOfScope(market));

    /// <summary>Market IDs of nonzero positions; portfolio details lists every market, most at size "0".</summary>
    private static IEnumerable<JsonElement> OpenPositionMarkets(JsonElement data) =>
        Rows(data, "positions").Where(row => !(row.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.String &&
                decimal.TryParse(size.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value == 0))
            .Select(row => row.TryGetProperty("market_id", out var id) ? id : default);

    private static IEnumerable<JsonElement> TradeMarkets(JsonElement data) =>
        Rows(data, "trades").Select(row => row.TryGetProperty("market_id", out var id) ? id : default);

    private static IEnumerable<JsonElement> Rows(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object)
            : [];

    /// <summary>Signed sizes and decimal strings from portfolio details. RISEx reports no withdrawable amount, so it stays unknown.</summary>
    internal static VenueSnapshot ReadSnapshot(JsonElement data, RisexCatalogue catalogue, DateTimeOffset observedAt)
        => ReadSnapshot(data, catalogue, observedAt, out _);

    private static VenueSnapshot ReadSnapshot(JsonElement data, RisexCatalogue catalogue, DateTimeOffset observedAt,
        out bool positionsComplete)
    {
        positionsComplete = true; // Portfolio details returns current positions without pagination.
        var summary = Json.Property(data, "summary");
        var positions = new List<VenuePosition>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Json.Array(Json.Property(data, "positions")).EnumerateArray())
        {
            var sizeText = Json.TextOrEmpty(Json.Property(item, "size"), 64);
            if (sizeText.Length == 0) { positionsComplete = false; continue; }
            var size = Json.ParseDecimal(sizeText);
            if (size == 0) continue;
            if (catalogue.ById(Json.Text(Json.Property(item, "market_id"), 20)) is not { } market)
            {
                positionsComplete = false;
                continue;
            }
            if (!keys.Add(market.Key)) throw Json.Invalid();
            var leverage = Json.Nonnegative(Json.Property(item, "leverage"));
            // The venue's liquidation price (zero means none) and margin mode (0 cross, 1 isolated); anything else stays unreported.
            var liquidation = Json.OptionalAmount(item, "liquidation_price");
            // Zero means none; a negative price is an invalid response, never unknown.
            if (liquidation < 0) throw Json.Invalid();
            string? mode = item.TryGetProperty("margin_mode", out var modeElement) && modeElement.ValueKind == JsonValueKind.Number &&
                modeElement.TryGetInt32(out var modeValue) ? modeValue switch { 0 => MarginModes.Cross, 1 => MarginModes.Isolated, _ => null } : null;
            positions.Add(new(market.Key, size, Json.Positive(Json.Property(item, "avg_entry_price")),
                Json.Number(Json.Property(item, "unrealized_pnl")), Json.Nonnegative(Json.Property(item, "initial_margin_requirement")),
                leverage > 0 && leverage == decimal.Truncate(leverage) && leverage <= 1000 ? (int)leverage : null,
                VenueContractId: market.MarketId, LiquidationPrice: liquidation is > 0 ? liquidation : null, MarginMode: mode));
        }
        return new VenueSnapshot(observedAt, "risex-perps-account",
            Json.Number(Json.Property(summary, "total_account_value")), null,
            Json.Nonnegative(Json.Property(summary, "total_initial_margin")), positions,
            AvailableMarginUsd: Json.OptionalAmount(summary, "free_collateral"));
    }

    /// <summary>Unix nanoseconds as a decimal string, to millisecond precision, no later than <paramref name="latest"/>.</summary>
    internal static DateTimeOffset Nanoseconds(JsonElement element, DateTimeOffset latest)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(RawNanoseconds(element) / 1_000_000);
        return at > latest ? throw Json.Invalid() : at;
    }

    private static long RawNanoseconds(JsonElement element)
    {
        var text = Json.Text(element, 20);
        return text.All(char.IsAsciiDigit) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ns)
            ? ns : throw Json.Invalid();
    }

    private static string Side(JsonElement element) => KnownSide(element) ?? throw Json.Invalid();

    /// <summary>The side, or null for a well-formed value Vessel does not recognize (row-level for a trade, issue #118).</summary>
    private static string? KnownSide(JsonElement element) => Json.Text(element, 8) switch
    {
        "BUY" => ExecutionFacts.Buy,
        "SELL" => ExecutionFacts.Sell,
        _ => null
    };

    /// <summary>
    /// <c>position_side</c> is the side of the position a fill acts on. A different side reduces or closes it; the same
    /// side with closed PnL of exactly minus the fee opens or increases it. The same side with other PnL is probably a
    /// flip or settled funding and stays unknown until verified.
    /// </summary>
    internal static string Effect(string side, string positionSide, decimal realizedPnl, decimal fee) =>
        side != positionSide ? ExecutionFacts.Close
        : realizedPnl == -fee ? ExecutionFacts.Open
        : ExecutionFacts.Unknown;

    /// <summary>Display wording derived from side and effect, since RISEx sends no direction text.</summary>
    private static string Direction(string side, string positionSide, string effect, bool liquidation) =>
        (liquidation ? "Liquidation · " : "") + effect switch
        {
            ExecutionFacts.Open => side == ExecutionFacts.Buy ? "Open Long" : "Open Short",
            ExecutionFacts.Close => positionSide == ExecutionFacts.Buy ? "Close Long" : "Close Short",
            _ => side == ExecutionFacts.Buy ? "Buy" : "Sell"
        };

    internal static List<VenueFill> ReadFills(JsonElement data, RisexCatalogue catalogue, DateTimeOffset latest) =>
        ReadFills(data, catalogue, latest, new HashSet<(string, string)>());

    private static int Count(IEnumerable<VenueOmission> omissions, string kind) => omissions.Count(o => o.Kind == kind);

    /// <summary>
    /// One sentence counting the in-scope executions left out, for example "Omitted executions: 2 on unrecognized
    /// markets, 1 without reported P&amp;L." Null when nothing was left out.
    /// </summary>
    internal static string? OmissionNotice(int unrecognized, int missingPnl = 0, int negativeFees = 0, int unrecognizedRows = 0)
    {
        var parts = new[]
        {
            unrecognized switch { 0 => null, 1 => "1 on an unrecognized market", _ => $"{unrecognized} on unrecognized markets" },
            missingPnl switch { 0 => null, _ => $"{missingPnl} without reported P&L" },
            negativeFees switch { 0 => null, _ => $"{negativeFees} with a negative fee" },
            unrecognizedRows switch { 0 => null, _ => $"{unrecognizedRows} with an unrecognized side" }
        }.OfType<string>().ToArray();
        return parts.Length == 0 ? null : $"Omitted executions: {string.Join(", ", parts)}.";
    }

    /// <param name="omitted">Receives (market, trade) of fills on a market the catalogue neither lists nor proves out of scope.</param>
    /// <param name="cut">The read's end cut in nanoseconds; a row after it belongs to the next refresh and is skipped.</param>
    /// <param name="omissions">Phase 2, item 7: receives the marker of each row left out.</param>
    internal static List<VenueFill> ReadFills(JsonElement data, RisexCatalogue catalogue, DateTimeOffset latest,
        ISet<(string Market, string Trade)> omitted, long? cut = null, List<VenueOmission>? omissions = null)
    {
        var trades = Json.Array(Json.Property(data, "trades"));
        if (trades.GetArrayLength() > PageSize) throw Json.Invalid();
        var fills = new List<VenueFill>();
        foreach (var trade in trades.EnumerateArray())
        {
            var marketId = Json.Text(Json.Property(trade, "market_id"), 20);
            if (catalogue.ById(marketId) is not { } market)
            {
                // A row of an excluded market is not otherwise validated; its time only decides whether it is past the cut.
                var later = cut is { } bound && trade.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.String &&
                    long.TryParse(time.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var nanoseconds) && nanoseconds > bound;
                if (!later && !catalogue.OutOfScope(marketId))
                {
                    var tradeId = Json.Text(Json.Property(trade, "id"));
                    omitted.Add((marketId, tradeId));
                    omissions?.Add(new(tradeId, ExecutionOmission.UnrecognizedMarket, "unrecognized market", null, marketId,
                        Lenient(() => Json.Text(Json.Property(trade, "order_id"))), LenientTime(() => Nanoseconds(Json.Property(trade, "time"), latest))));
                }
                continue;
            }
            if (cut is { } end && RawNanoseconds(Json.Property(trade, "time")) > end) continue;
            var side = KnownSide(Json.Property(trade, "side"));
            var positionSide = KnownSide(Json.Property(trade, "position_side"));
            var fee = Json.Number(Json.Property(trade, "fee"));
            // Every other field is validated first, so a malformed row still fails the read (Sol round 1 on 14a).
            var id = Json.Text(Json.Property(trade, "id"));
            var price = Json.Positive(Json.Property(trade, "price"));
            var size = Json.Positive(Json.Property(trade, "size"));
            var at = Nanoseconds(Json.Property(trade, "time"), latest);
            var orderId = Json.Text(Json.Property(trade, "order_id"));
            var liquidation = Json.Boolean(Json.Property(trade, "is_liquidation"));
            var chain = Json.Property(trade, "blockchain_data");
            var hash = Json.TextOrEmpty(Json.Property(chain, "tx_hash"), 256);
            var leverage = FillLeverage(trade);
            // Issue #118: a well-formed row with a side Vessel does not recognize, or a negative fee (a maker rebate the
            // fee basis cannot hold), is row-level: set aside with a marker keeping its order, never guessed, and the rest
            // of the read applies. Its realized P&L must still be a valid amount when present.
            if (side is null || positionSide is null || fee < 0)
            {
                Json.OptionalAmount(trade, "realized_pnl");
                omissions?.Add(side is null || positionSide is null
                    ? new(id, ExecutionOmission.UnrecognizedRow, "unrecognized side", market.Key, marketId, orderId, at)
                    : new(id, ExecutionOmission.Fee, "negative fee", market.Key, marketId, orderId, at));
                continue;
            }
            // Phase 2, item 7 (D-22): unlike Lighter's non-reducing fills, an empty RISEx PnL has no verified net-of-fee
            // zero meaning. The trade is set aside with a counted reason and a durable marker that keeps its order, so that
            // order's executions are known to be missing; the rest of the read still applies. It is never zero.
            if (Json.OptionalAmount(trade, "realized_pnl") is not { } pnl)
            {
                omissions?.Add(new(id, ExecutionOmission.MissingPnl, "no reported realized P&L", market.Key, marketId, orderId, at));
                continue;
            }
            var effect = Effect(side, positionSide, pnl, fee);
            fills.Add(new VenueFill(id, market.Key, side,
                Direction(side, positionSide, effect, liquidation), price, size, fee, QuoteAsset, pnl, at,
                orderId, hash, trade.GetRawText(),
                effect, ExecutionFacts.FeeReported, ExecutionFacts.PnlNetOfFee, marketId, leverage));
        }
        return fills;
    }

    private static string? Lenient(Func<string> read) { try { return read(); } catch (VenueReadException) { return null; } }
    private static DateTimeOffset? LenientTime(Func<DateTimeOffset> read) { try { return read(); } catch (VenueReadException) { return null; } }

    /// <summary>
    /// The trade's documented <c>leverage</c> ("Leverage of position"), kept only as a whole number from 1 to 1000 like
    /// the snapshot rule. Absent, null, empty, zero, fractional or larger values are unknown, never rounded or guessed;
    /// a non-decimal value is an invalid response.
    /// </summary>
    internal static int? FillLeverage(JsonElement trade) =>
        Json.OptionalAmount(trade, "leverage") is { } leverage && leverage > 0 && leverage == decimal.Truncate(leverage) && leverage <= 1000
            ? (int)leverage : null;

    // ---- Orders ----

    public Task<VenueOrderReadResult> ReadOrdersAsync(string sourceId, CancellationToken cancellationToken)
    {
        var address = Address(sourceId);
        var latest = timeProvider.GetUtcNow().AddMinutes(5);
        return Http.ReadBoundedAsync(async token =>
        {
            var catalogue = await CatalogueAsync(token, refresh: true);
            using var history = await GetAsync($"/v1/orders?account={address}&limit={PageSize}&page=1", token);
            using var tpsl = await GetAsync($"/v1/orders/tpsl?account={address}&limit={PageSize}&page=1", token);
            var orders = ReadOrders(Data(history), catalogue, latest).Concat(ReadTpslOrders(Data(tpsl), catalogue, latest))
                // Keyed by (canonical contract, ID): the same venue ID on another contract is another order. The native
                // market stays in the key so a retired and an active market sharing a canonical key are both passed on,
                // and order import refuses the conflicting identity instead of this merge hiding it.
                .GroupBy(o => (o.ContractId, o.VenueContractId, o.OrderId)).Select(g => g.OrderByDescending(o => o.StatusAtUtc).First())
                .OrderByDescending(o => o.PlacedAtUtc).ToList();
            // Both reads are bounded history pages, not /orders/open plus a complete TP/SL list.
            return new VenueOrderReadResult(orders, timeProvider.GetUtcNow(), OrdersNotice, OpenOrdersComplete: false);
        }, cancellationToken);
    }

    internal static VenueOrderStatus Status(string status) => status switch
    {
        "ORDER_STATUS_OPEN" => VenueOrderStatus.Open,
        "ORDER_STATUS_FILLED" => VenueOrderStatus.Filled,
        "ORDER_STATUS_CANCELLED" => VenueOrderStatus.Canceled,
        "TPSL_ORDER_STATUS_ACCEPTED" => VenueOrderStatus.Open,
        "TPSL_ORDER_STATUS_TRIGGERED" => VenueOrderStatus.Triggered,
        "TPSL_ORDER_STATUS_SUCCESS" => VenueOrderStatus.Filled,
        "TPSL_ORDER_STATUS_CANCELLED" => VenueOrderStatus.Canceled,
        _ => VenueOrderStatus.Other
    };

    /// <summary>
    /// A decimal string field that RISEx may leave out or send empty: then unknown (null), never zero. A JSON number is
    /// refused like every other RISEx decimal, which keeps exact decimal strings intact.
    /// </summary>
    internal static decimal? OptionalDecimal(JsonElement item, string name) => Json.OptionalAmount(item, name);

    private static DateTimeOffset? OptionalNanoseconds(JsonElement item, string name, DateTimeOffset latest) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text != "0"
            ? Nanoseconds(value, latest) : null;

    internal static List<VenueOrder> ReadOrders(JsonElement data, RisexCatalogue catalogue, DateTimeOffset latest)
    {
        var items = Json.Array(Json.Property(data, "orders"));
        if (items.GetArrayLength() > PageSize) throw Json.Invalid();
        var orders = new List<VenueOrder>();
        foreach (var item in items.EnumerateArray())
        {
            var marketId = Json.Text(Json.Property(item, "market_id"), 20);
            if (catalogue.ById(marketId) is not { } market) continue;
            var size = Json.Nonnegative(Json.Property(item, "size"));
            var filled = Json.Nonnegative(Json.Property(item, "filled_size"));
            var stopType = Json.Text(Json.Property(item, "stop_type"), 32);
            var stop = OptionalDecimal(item, "stop_price");
            var raw = Json.Text(Json.Property(item, "status"), 64);
            var placed = Nanoseconds(Json.Property(item, "created_at"), latest);
            orders.Add(new VenueOrder(Json.Text(Json.Property(item, "id")), market.Key, Side(Json.Property(item, "side")),
                OrderType(Json.Text(Json.Property(item, "type"), 16), stopType),
                Json.Nonnegative(Json.Property(item, "price")), stopType != "STOP_TYPE_NONE" && stop > 0 ? stop : null,
                Json.Boolean(Json.Property(item, "reduce_only")), false, size, Math.Max(0, size - filled), placed,
                Status(raw), raw, OptionalNanoseconds(item, "cancel_requested_at", latest) ?? placed, marketId));
        }
        return orders;
    }

    /// <summary>
    /// TP/SL orders RISEx keeps off-chain until their stop price is met. A whole-position TP/SL has a share of
    /// 10,000 basis points and no size of its own.
    /// </summary>
    internal static List<VenueOrder> ReadTpslOrders(JsonElement data, RisexCatalogue catalogue, DateTimeOffset latest)
    {
        var items = Json.Array(Json.Property(data, "orders"));
        if (items.GetArrayLength() > PageSize) throw Json.Invalid();
        var orders = new List<VenueOrder>();
        foreach (var item in items.EnumerateArray())
        {
            var marketId = Json.Text(Json.Property(item, "market_id"), 20);
            if (catalogue.ById(marketId) is not { } market) continue;
            var stopType = Json.Text(Json.Property(item, "stop_type"), 32);
            var size = OptionalDecimal(item, "size");
            var filled = OptionalDecimal(item, "filled_size");
            var wholePosition = size is null or 0m && item.TryGetProperty("size_percent_bps", out var share) &&
                (share.ValueKind == JsonValueKind.Number ? share.GetRawText() : share.ValueKind == JsonValueKind.String ? share.GetString() : null) == "10000";
            // A whole-position TP/SL has no size of its own (zero, as on Hyperliquid). Otherwise a size of zero or none
            // (a percentage TP/SL) is unknown, never zero, so its retained executions cannot prove it complete.
            var original = wholePosition ? 0m : size is > 0m ? size : null;
            decimal? remaining = original is { } known && filled is { } done ? Math.Max(0, known - done) : null;
            var raw = Json.Text(Json.Property(item, "status"), 64);
            var placed = Nanoseconds(Json.Property(item, "created_at"), latest);
            orders.Add(new VenueOrder(Json.Text(Json.Property(item, "order_id")), market.Key, Side(Json.Property(item, "side")),
                // A market TP/SL has no limit price ("" from RISEx); it acts at its stop price, as LimitPrice 0 does for
                // RISEx's own market orders (price "0").
                stopType == "TAKE_PROFIT" ? "Take Profit Market" : "Stop Market", OptionalDecimal(item, "limit_price") ?? 0m,
                Json.Positive(Json.Property(item, "stop_price")), true, wholePosition, original, remaining, placed,
                Status(raw), raw, OptionalNanoseconds(item, "triggered_at", latest) ?? placed, marketId));
        }
        return orders;
    }

    private static string OrderType(string type, string stopType) => (type, stopType) switch
    {
        (_, "STOP_LOSS") => type == "LIMIT" ? "Stop Limit" : "Stop Market",
        (_, "TAKE_PROFIT") => type == "LIMIT" ? "Take Profit Limit" : "Take Profit Market",
        ("LIMIT", _) => "Limit",
        ("MARKET", _) => "Market",
        _ => throw Json.Invalid()
    };

    // ---- Market data ----

    public Task<IReadOnlyList<VenueCandle>> ReadCandlesAsync(string contractId, string interval, long fromMs, long toMs, CancellationToken cancellationToken)
    {
        if (!IntervalMs.TryGetValue(interval, out var step) || fromMs < 0 || toMs < fromMs)
            throw new VenueReadException("A native RISEx interval and a valid window are required.");
        return Http.ReadBoundedAsync<IReadOnlyList<VenueCandle>>(async token =>
        {
            var market = (await CatalogueAsync(token)).ActiveByKey(contractId)
                ?? throw new VenueReadException("The instrument is not an active RISEx market.");
            return await ReadNativeCandlesAsync(market.Instrument, interval, fromMs, toMs, token);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<VenueCandle>> ReadNativeCandlesAsync(VenueInstrument market, string interval,
        long fromMs, long toMs, CancellationToken cancellationToken)
    {
        if (!IntervalMs.TryGetValue(interval, out var step) || fromMs < 0 || toMs < fromMs ||
            market.VenueContractId is not { } id || id.Length is < 1 or > 20 || !id.All(char.IsAsciiDigit))
            throw new VenueReadException("A native RISEx market and a valid candle window are required.");
        return Http.ReadBoundedAsync<IReadOnlyList<VenueCandle>>(async token =>
        {
            using var document = await GetAsync(
                $"/v1/markets/id/{id}/trading-view-data?interval={step * 1_000_000}&from={fromMs * 1_000_000}&to={toMs * 1_000_000}", token);
            return ReadCandles(Data(document), id, interval, step);
        }, cancellationToken);
    }

    /// <summary>
    /// Rejects any row labelled with another interval: RISEx answers unsupported intervals with 1m candles. The open is
    /// the previous close and is not required to lie within the candle's own range.
    /// </summary>
    internal static List<VenueCandle> ReadCandles(JsonElement data, string marketId, string interval, long stepMs)
    {
        var rows = Json.Array(Json.Property(data, "data"));
        if (rows.GetArrayLength() > MaxCandles) throw Json.Invalid();
        var candles = new List<VenueCandle>();
        foreach (var row in rows.EnumerateArray())
        {
            if (Json.Text(Json.Property(row, "market_id"), 20) != marketId || Json.Text(Json.Property(row, "interval"), 8) != interval)
                throw Json.Invalid();
            var open = Price(row, "open"); var high = Price(row, "high"); var low = Price(row, "low"); var close = Price(row, "close");
            var volume = Price(row, "volume");
            // RISEx opens each candle at the previous close, so the open can lie a tick outside its own high and low
            // (26 of 501 hourly BTC candles on October 5). The values are kept as reported; only the close is checked.
            if (high.Value < low.Value || close.Value > high.Value || close.Value < low.Value)
                throw Json.Invalid();
            var openTime = Nanoseconds(Json.Property(row, "time"), DateTimeOffset.MaxValue).ToUnixTimeMilliseconds();
            candles.Add(new(openTime, openTime + stepMs - 1, open.Text, high.Text, low.Text, close.Text, volume.Text, null));
        }
        return candles;
    }

    private static (string Text, decimal Value) Price(JsonElement row, string name)
    {
        var text = Json.Text(Json.Property(row, name), 64);
        var value = Json.ParseDecimal(text);
        return value < 0 ? throw Json.Invalid() : (text, value);
    }

    public Task<IReadOnlyList<VenueMarketContext>> ReadMarketContextsAsync(CancellationToken cancellationToken) =>
        Http.ReadBoundedAsync<IReadOnlyList<VenueMarketContext>>(async token =>
        {
            // Read fresh: the catalogue cache holds structure, these are live statistics.
            using var document = await GetAsync("/v1/markets", token);
            var data = Data(document);
            var catalogue = ReadCatalogue(data);
            return ReadMarketContexts(data, catalogue);
        }, cancellationToken);

    internal static List<VenueMarketContext> ReadMarketContexts(JsonElement data, RisexCatalogue catalogue)
    {
        var contexts = new List<VenueMarketContext>();
        foreach (var item in Json.Array(Json.Property(data, "markets")).EnumerateArray())
        {
            if (catalogue.ById(Json.Text(Json.Property(item, "market_id"), 20)) is not { Active: true } market) continue;
            string Unsigned(string name) => Price(item, name).Text;
            var funding = Json.Text(Json.Property(item, "current_funding_rate"), 64);
            Json.ParseDecimal(funding);
            // RISEx reports a 24-hour change, not the previous price, and no mid or premium; those stay unknown.
            contexts.Add(new(market.Key, Unsigned("mark_price"), Unsigned("index_price"), null, null,
                Unsigned("quote_volume_24h"), Unsigned("open_interest"), funding, null, market.MarketId));
        }
        return contexts;
    }
}

/// <summary>Short-lived catalogue cache shared by RISEx reads (register as a singleton). Market structure changes rarely.</summary>
public sealed class RisexCatalogueCache(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);
    private readonly BoundedMarketDataCache<RisexReader.RisexCatalogue> entries = new(time, 1, 1, _ => 1);
    internal Task<RisexReader.RisexCatalogue> GetAsync(Func<CancellationToken, Task<RisexReader.RisexCatalogue>> load,
        CancellationToken ct, bool refresh = false, Action? loaded = null) => entries.GetAsync("markets", load, _ => Lifetime, ct, refresh, loaded);
}
