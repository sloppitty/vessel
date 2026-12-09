using System.Globalization;
using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using Vessel.Application.MarketData;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Common;

namespace Vessel.Infrastructure.Venues.Hyperliquid;

/// <summary>
/// Bounded, read-only primary perpetual DEX adapter. Composition supplies an
/// HttpClient with BaseAddress https://api.hyperliquid.xyz/ (and no signing credentials).
/// </summary>
public sealed partial class HyperliquidPerpetualReader(HttpClient httpClient, TimeProvider timeProvider, VenueRequestBudget budget,
    HyperliquidCatalogueCache catalogueCache, bool builderMarkets = false)
    : IPerpetualVenueReader, ICandleReader, IVenueFundingReader
{
    // Official schemas and bounds, checked October 1, 2026:
    // https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/info-endpoint
    // https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/info-endpoint/perpetuals
    // https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/info-endpoint/spot
    // https://github.com/hyperliquid-dex/hyperliquid-python-sdk/blob/master/hyperliquid/info.py
    // https://github.com/hyperliquid-dex/hyperliquid-python-sdk/blob/master/hyperliquid/utils/types.py
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxFills = 2000;
    private const string InvalidResponse = "Hyperliquid returned an invalid or unsupported response.";
    private const string HistoryNotice =
        "Incomplete history: only primary perpetual DEX contracts recognized by current metadata are included. " +
        "userFills returns at most the latest 2,000 fills across markets before filtering; older fills, spot, " +
        "other DEXs and unrecognized contracts are excluded. This is not complete lifetime history. " +
        "Account value is primary perpetual margin only, not total spot/unified account equity.";
    private const string BuilderHistoryNotice =
        "Incomplete history: only USDC-margined perpetual contracts recognized by current metadata are included. " +
        "userFills returns at most the latest 2,000 fills across markets before filtering; older fills, spot, " +
        "other collateral and unrecognized contracts are excluded. This is not complete lifetime history. " +
        "Account value is primary perpetual margin only, not total spot/unified account equity or builder market margin.";
    // Curated identities checked October 1, 2026. Indices come from metadata;
    // names and isCanonical alone are not token identity or stablecoin approval.
    private static readonly Dictionary<string, string> Stablecoins = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["0x6d1e7cde53ba9467b783cb7c530ce054"] = "USDC",
        ["0x2e6d84f2d7ca82e6581e03523e4389f7"] = "USDE",
        ["0x25faedc3f054130dbb4e4203aca63567"] = "USDT0",
        ["0x54e00a5988577cb0b0c9ab0cb6ef7f4b"] = "USDH"
    };

    public const string Id = "hyperliquid";

    public static readonly VenueDescriptor Descriptor = new(Id, "Hyperliquid", "read-only", VenueSources.EvmAddress,
        new VenueCapabilities(Sync: true, Instruments: true, Orders: true, Candles: true, MarketContext: true, Stream: true, StablecoinWallet: true,
            CurrentOrderBook: true, PaperExecution: true, FillHistory: true, MarketSources: true),
        QuoteAsset: PrimaryQuoteAsset, TradeUrlTemplate: "https://app.hyperliquid.xyz/trade/{venueContractId}",
        Intervals: ["1m", "3m", "5m", "15m", "30m", "1h", "2h", "4h", "8h", "12h", "1d", "3d", "1w", "1M"],
        PriceRule: PriceRules.SignificantFigures,
        CandleNotice: "Hyperliquid exposes only the latest 5,000 candles per interval. Prices are trade candles, not fills.",
        MarketContextNotice: "Venue market context. Funding is the current hourly rate; open interest is in base units. Not a fill or valuation.",
        Logo: VenueLogos.Hyperliquid);

    public string VenueId => Id;

    // Strict parsing and bounded reads are shared with other venues; Hyperliquid keeps its own messages.
    private static readonly StrictJson Json = new(InvalidResponse);
    private const string Unavailable = "Hyperliquid is unavailable. Try again later.";
    // One per reader: the reader owns the injected HttpClient for its own (scoped) lifetime.
    private readonly BoundedJsonHttp Http = new(httpClient, timeProvider, budget, Id, Json, Unavailable, "Hyperliquid read timed out.",
        MaxResponseBytes);

    private Task<T> ReadBoundedAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        Http.ReadBoundedAsync(read, cancellationToken);

    /// <param name="payload">An info request object whose <c>type</c> names the endpoint, which sets its weight.</param>
    private async Task<JsonDocument> ReadJsonAsync(object payload, CancellationToken cancellationToken)
    {
        var type = payload.GetType().GetProperty("type")?.GetValue(payload) as string ??
            throw new InvalidOperationException("A Hyperliquid info request names its type.");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/info") { Content = JsonContent.Create(payload) };
        return await Http.SendAsync(request, HyperliquidRequestWeights.Base(type), cancellationToken, HyperliquidRequestWeights.Extra(type));
    }

    private static BigInteger DecimalUnits(decimal value) => StrictJson.DecimalUnits(value);
    private static JsonElement Property(JsonElement element, string name) => Json.Property(element, name);
    private static JsonElement Array(JsonElement element) => Json.Array(element);
    private static string Text(JsonElement element, int maxLength = 128) => Json.Text(element, maxLength);
    private static int Integer(JsonElement element) => Json.Integer(element);
    private static DateTimeOffset Timestamp(JsonElement element, long latestTimestamp) => Json.Timestamp(element, latestTimestamp);
    private static decimal Positive(JsonElement element) => Json.Positive(element);
    private static decimal Nonnegative(JsonElement element) => Json.Nonnegative(element);
    private static decimal Number(JsonElement element) => Json.Number(element);
    private static decimal ParseDecimal(string text) => Json.ParseDecimal(text);
    private static void RejectDuplicateProperties(JsonElement element) => Json.RejectDuplicateProperties(element);

    private readonly HyperliquidCatalogueCache catalogues = catalogueCache;
    /// <param name="ActiveDexes">Builder DEXes with a selectable market: their positions, books and contexts need one read each.</param>
    /// <param name="BuildersUnavailable">Builder metadata failed, so this catalogue is primary only and coverage is partial.</param>
    internal sealed record Catalogue(IReadOnlyList<VenueInstrument> All, IReadOnlyList<VenueInstrument> Selectable,
        IReadOnlyList<string>? ActiveDexes = null, bool BuildersUnavailable = false,
        IReadOnlySet<string>? ExcludedBuilderContracts = null)
    {
        public IReadOnlyList<string> Dexes => ActiveDexes ?? [];
    }

    // Fill history and funding pass refresh so a market listed within the cache lifetime is not filtered out of their
    // facts. An account read uses the cached catalogue and reloads it only when the read names a contract it lacks (#184).
    private async Task<Catalogue> CatalogueAsync(CancellationToken ct, bool refresh = false) =>
        Combine(await PrimaryAsync(ct, refresh), await BuildersAsync(ct));

    /// <param name="loaded">Called when this call starts the metadata read, so the catalogue is as new as the read.</param>
    private Task<Catalogue> PrimaryAsync(CancellationToken ct, bool refresh = false, Action? loaded = null) =>
        catalogues.GetAsync(token =>
            ReadBoundedAsync(async bounded =>
            {
                using var meta = await ReadJsonAsync(new { type = "meta", dex = "" }, bounded);
                return new Catalogue(ReadInstruments(meta.RootElement), ReadInstruments(meta.RootElement, selectableOnly: true));
            }, token), ct, refresh, loaded);

    private static readonly Catalogue BuildersFailed = new([], [], BuildersUnavailable: true);

    /// <summary>Builder metadata; null without builder markets, <see cref="BuildersFailed"/> when its read failed.</summary>
    private async Task<Catalogue?> BuildersAsync(CancellationToken ct)
    {
        if (!builderMarkets) return null;
        try
        {
            // Builder metadata changes slowly and costs three reads, so a refresh does not force it.
            return await catalogues.GetBuildersAsync(token => ReadBoundedAsync(ReadBuildersAsync, token), ct);
        }
        catch (Exception error) when (WalletFailure(error) && !ct.IsCancellationRequested)
        {
            // Third-party markets never stop the primary read; the result says its coverage is partial.
            return BuildersFailed;
        }
    }

    private static Catalogue Combine(Catalogue primary, Catalogue? builders) => builders switch
    {
        null => primary,
        { BuildersUnavailable: true } => primary with { BuildersUnavailable = true },
        _ => new([.. primary.All, .. builders.All], [.. primary.Selectable, .. builders.Selectable], builders.ActiveDexes,
            ExcludedBuilderContracts: builders.ExcludedBuilderContracts)
    };

    private static HashSet<string> Contracts(Catalogue catalogue) =>
        catalogue.All.Select(instrument => instrument.VenueContractId ?? instrument.ContractId).ToHashSet(StringComparer.Ordinal);

    public async Task<IReadOnlyList<VenueInstrument>> ReadInstrumentsAsync(CancellationToken cancellationToken) =>
        (await CatalogueAsync(cancellationToken)).Selectable;

    public Task<PerpetualVenueReadResult> ReadAsync(string sourceId, CancellationToken cancellationToken) =>
        ReadAsync(sourceId, null, cancellationToken);

    public Task<PerpetualVenueReadResult> ReadAsync(Account account, DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken) =>
        ReadAsync(account.SourceId ?? throw new VenueReadException("Account source is unavailable."), fillsFromUtc, cancellationToken);

    private async Task<PerpetualVenueReadResult> ReadAsync(string sourceId, DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken)
    {
        var publicAddress = EvmAddress.Require(sourceId);

        var latestTimestamp = Math.Min(253402300799999L, timeProvider.GetUtcNow().ToUnixTimeMilliseconds() + 300000);

        return await ReadBoundedAsync(async token =>
        {
            var loaded = false;
            var primary = await PrimaryAsync(token, loaded: () => loaded = true);
            var builders = await BuildersAsync(token);
            var catalogue = Combine(primary, builders);
            var contracts = Contracts(catalogue);

            var states = new List<JsonDocument>();
            try
            {
                states.Add(await ReadJsonAsync(new { type = "clearinghouseState", user = publicAddress, dex = "" }, token));
                foreach (var dex in catalogue.Dexes)
                    states.Add(await ReadJsonAsync(new { type = "clearinghouseState", user = publicAddress, dex }, token));
                using var fills = await ReadUserFillsAsync(publicAddress, fillsFromUtc, token);

                // #184: a cached catalogue is reloaded only when this read names a primary contract it does not list. The
                // builder part stays as read: its DEX list decided which states were read.
                if (!loaded && (states.Any(state => NamesUnknownPrimary(PositionCoins(state.RootElement), contracts)) ||
                    NamesUnknownPrimary(FillCoins(fills.RootElement), contracts)))
                {
                    catalogue = Combine(await PrimaryAsync(token, refresh: true), builders);
                    contracts = Contracts(catalogue);
                }

                var snapshot = ReadSnapshot(states[0].RootElement, contracts, latestTimestamp, out var positionsComplete);
                positionsComplete &= !catalogue.BuildersUnavailable;
                foreach (var dexState in states.Skip(1))
                {
                    var builder = ReadSnapshot(dexState.RootElement, contracts, latestTimestamp, out var dexComplete);
                    positionsComplete &= dexComplete;
                    snapshot = snapshot with { Positions = [.. snapshot.Positions, .. builder.Positions] };
                }

                var omissions = new List<VenueOmission>();
                var executions = ReadFills(fills.RootElement, contracts, latestTimestamp, out var omitted, omissions,
                    catalogue.ExcludedBuilderContracts, rejectUnknownBuilders: builderMarkets && !catalogue.BuildersUnavailable);
                var fillCoverage = new RawFillReadCoverage();
                fillCoverage.Observe(fills.RootElement, row => Timestamp(Property(row, "time"), latestTimestamp));

                using var abstraction = await ReadJsonAsync(new { type = "userAbstraction", user = publicAddress }, token);
                var accountMode = ReadAccountMode(abstraction.RootElement);
                VenueStablecoinWallet? wallet;
                var notice = catalogue.Dexes.Count > 0 ? BuilderHistoryNotice : HistoryNotice;
                try
                {
                    var stablecoins = await catalogues.GetStablecoinsAsync(load => ReadBoundedAsync<IReadOnlyDictionary<int, (string Symbol, string TokenId)>>(async bounded =>
                    {
                        using var spotMeta = await ReadJsonAsync(new { type = "spotMeta" }, bounded);
                        return ReadStablecoinMetadata(spotMeta.RootElement);
                    }, load), token);
                    using var spotState = await ReadJsonAsync(new { type = "spotClearinghouseState", user = publicAddress }, token);
                    wallet = ReadStablecoinWallet(spotState.RootElement, stablecoins, accountMode, timeProvider.GetUtcNow());
                }
                catch (Exception error) when (WalletFailure(error) && SeparateLedgers(accountMode) && !token.IsCancellationRequested)
                {
                    // Phase 2, item 14b (F-14): with separate perps and spot ledgers the wallet is not the perps balance, so its
                    // failure degrades the wallet alone. The last observed wallet stays, with its own time, and the account's
                    // balance is unknown until a wallet is read with the perps again. A rate limit or the read's deadline
                    // still stops the whole read so the venue's backoff holds.
                    wallet = null;
                    notice += " " + WalletUnavailableNotice;
                }
                // Defer all fills during the fallback: retaining a newer primary fill would become the next import's
                // continuity boundary, hiding an older builder fill that falls outside a later capped response.
                // An incremental window is always below the cap (ReadUserFillsAsync), so it reports no truncation.
                return new PerpetualVenueReadResult(snapshot with { StablecoinWallet = wallet, AccountMode = accountMode }, catalogue.All,
                    catalogue.BuildersUnavailable ? [] : executions, notice,
                    PositionsComplete: positionsComplete,
                    FillHistoryTruncated: catalogue.BuildersUnavailable ? null : fillCoverage.Count == MaxFills,
                    OldestRawFillAtUtc: catalogue.BuildersUnavailable ? null : fillCoverage.OldestAtUtc, OmittedExecutions: omitted)
                { Omissions = omissions.DistinctBy(o => o.SourceId).ToList() };
            }
            finally
            {
                foreach (var state in states) state.Dispose();
            }
        }, cancellationToken);
    }

    /// <summary>
    /// #184: with a start, <c>userFillsByTime</c> from it to now. Below its 2,000-row bound that window was read to its end;
    /// at the bound it may not have been, so the full newest-window <c>userFills</c> read replaces it, with the same
    /// truncation rule as a read without a start.
    /// </summary>
    private async Task<JsonDocument> ReadUserFillsAsync(string user, DateTimeOffset? fromUtc, CancellationToken token)
    {
        if (fromUtc is { } from)
        {
            var window = await ReadJsonAsync(new
            {
                type = "userFillsByTime", user, startTime = Math.Max(0, from.ToUnixTimeMilliseconds()), aggregateByTime = false
            }, token);
            if (window.RootElement.ValueKind != JsonValueKind.Array || window.RootElement.GetArrayLength() < MaxFills) return window;
            window.Dispose();
        }
        return await ReadJsonAsync(new { type = "userFills", user, aggregateByTime = false }, token);
    }

    /// <summary>#184: whether any of the names is a primary perpetual the catalogue does not list. Malformed names are left to the parser.</summary>
    private static bool NamesUnknownPrimary(IEnumerable<JsonElement> names, HashSet<string> contracts) =>
        names.Any(name => name.ValueKind == JsonValueKind.String && name.GetString() is { } coin && IsPrimaryContract(coin) &&
            !contracts.Contains(coin));

    private static IEnumerable<JsonElement> PositionCoins(JsonElement state) =>
        state.ValueKind == JsonValueKind.Object && state.TryGetProperty("assetPositions", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("position", out var position) &&
                position.ValueKind == JsonValueKind.Object && position.TryGetProperty("coin", out var coin) ? coin : default)
            : [];

    private static IEnumerable<JsonElement> FillCoins(JsonElement fills) =>
        fills.ValueKind == JsonValueKind.Array
            ? fills.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("coin", out var coin) ? coin : default)
            : [];

    /// <summary>Primary perpetual DEX contracts are quoted and margined in USDC.</summary>
    private const string PrimaryQuoteAsset = "USDC";
    /// <summary>Hyperliquid perpetual prices take at most this many decimals minus the contract's <c>szDecimals</c>.</summary>
    private const int MaxPerpetualPriceDecimals = 6;

    private static List<VenueInstrument> ReadInstruments(JsonElement meta, bool selectableOnly = false)
    {
        var result = new List<VenueInstrument>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(meta, "universe")).EnumerateArray())
        {
            var name = Text(Property(item, "name"));
            if (!IsPrimaryContract(name))
                continue;
            var decimals = Integer(Property(item, "szDecimals"));
            var leverage = Integer(Property(item, "maxLeverage"));
            var canonical = HyperliquidInstruments.Canonical(name);
            if (decimals is < 0 or > 28 || leverage <= 0 || !names.Add(canonical) ||
                HyperliquidInstruments.Native(canonical) != name)
                throw new VenueReadException(InvalidResponse);
            if (item.TryGetProperty("isDelisted", out var delisted) &&
                delisted.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new VenueReadException(InvalidResponse);
            // Delisted contracts still identify historical positions and fills during refresh.
            if (!selectableOnly || delisted.ValueKind != JsonValueKind.True)
                // Hyperliquid's maintenance margin is half the initial margin at the contract's maximum leverage. Perpetual
                // prices take at most 6 − szDecimals decimals besides five significant figures (Phase 2, item 14b, F-11).
                result.Add(new(canonical, decimals, leverage, PrimaryQuoteAsset, Category: MarketCategories.Crypto,
                    VenueContractId: canonical == name ? null : name, MaintenanceMarginFraction: 1m / (2 * leverage),
                    MaxPriceDecimals: Math.Max(0, MaxPerpetualPriceDecimals - decimals), IsolatedOnly: IsIsolatedOnly(item)));
        }
        return result;
    }

    private static bool IsIsolatedOnly(JsonElement item) =>
        item.TryGetProperty("onlyIsolated", out var isolated) && isolated.ValueKind == JsonValueKind.True;

    private static VenueSnapshot ReadSnapshot(JsonElement state, HashSet<string> contracts, long latestTimestamp,
        out bool positionsComplete)
    {
        var summary = Property(state, "marginSummary");
        positionsComplete = true; // clearinghouseState has the full current primary-DEX position list, not history.
        var positions = new List<VenuePosition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(state, "assetPositions")).EnumerateArray())
        {
            var position = Property(item, "position");
            var name = Text(Property(position, "coin"));
            if (!contracts.Contains(name))
            {
                if (IsPerpetualContract(name)) positionsComplete = false;
                continue;
            }
            var quantity = Number(Property(position, "szi"));
            if (quantity == 0)
                continue;
            if (Text(Property(item, "type")) != "oneWay" || !names.Add(name))
                throw new VenueReadException(InvalidResponse);

            int? leverage = null;
            string? mode = null;
            if (position.TryGetProperty("leverage", out var leverageElement) && leverageElement.ValueKind != JsonValueKind.Null)
            {
                leverage = Integer(Property(leverageElement, "value"));
                if (leverage <= 0)
                    throw new VenueReadException(InvalidResponse);
                // The venue's own mode; another value is not one Vessel knows, so it stays unreported.
                if (leverageElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                    mode = type.GetString() switch { "cross" => MarginModes.Cross, "isolated" => MarginModes.Isolated, _ => null };
            }
            // liquidationPx is null when the venue reports none (for example a fully collateralised position).
            decimal? liquidation = position.TryGetProperty("liquidationPx", out var liquidationElement) &&
                liquidationElement.ValueKind != JsonValueKind.Null ? Nonnegative(liquidationElement) : null;
            positions.Add(new(HyperliquidInstruments.Canonical(name), quantity, Positive(Property(position, "entryPx")),
                Number(Property(position, "unrealizedPnl")), Nonnegative(Property(position, "marginUsed")), leverage,
                VenueContractId: HyperliquidInstruments.Canonical(name) == name ? null : name,
                LiquidationPrice: liquidation is > 0 ? liquidation : null, MarginMode: mode));
        }
        return new(
            Timestamp(Property(state, "time"), latestTimestamp),
            "primary-perpetual-dex",
            Number(Property(summary, "accountValue")),
            Nonnegative(Property(state, "withdrawable")),
            Nonnegative(Property(summary, "totalMarginUsed")),
            positions);
    }

    /// <param name="omitted">
    /// Primary-perpetual fills on a contract the catalogue does not list. Spot (<c>@…</c>, <c>A/B</c>) and builder
    /// contracts proven to use other collateral are excluded. A primary-only fallback cannot prove builder fill coverage;
    /// an unrecognized primary contract is an in-scope fact Vessel left out.
    /// </param>
    /// <param name="omissions">Phase 2, item 7: receives each omitted row's marker, keyed by its trade ID, which it must have.</param>
    internal static List<VenueFill> ReadFills(JsonElement root, HashSet<string> contracts, long latestTimestamp, out int omitted,
        List<VenueOmission>? omissions = null, IReadOnlySet<string>? excludedBuilderContracts = null,
        bool rejectUnknownBuilders = false)
    {
        omitted = 0;
        var array = Array(root);
        if (array.GetArrayLength() > MaxFills)
            throw new VenueReadException(InvalidResponse);
        var fills = new List<VenueFill>();
        foreach (var fill in array.EnumerateArray())
        {
            var name = Text(Property(fill, "coin"));
            if (!contracts.Contains(name))
            {
                if (rejectUnknownBuilders && name.Contains(':') && excludedBuilderContracts?.Contains(name) != true)
                    throw new VenueReadException("Hyperliquid builder fill scope is unknown. Retry after the catalogue refreshes.");
                if (IsPrimaryContract(name))
                {
                    omitted++;
                    // An in-scope execution on a market the catalogue does not list: its canonical contract is unknown,
                    // and its order and time are kept when valid. Its trade ID is required, as for any in-scope fill: a
                    // row whose omission cannot leave a durable marker fails the read (Sol round 1).
                    omissions?.Add(new(Identity(Property(fill, "tid")), ExecutionOmission.UnrecognizedMarket, "unrecognized market", null, name,
                        Lenient(() => Identity(Property(fill, "oid"))), LenientTime(() => Timestamp(Property(fill, "time"), latestTimestamp))));
                }
                continue;
            }
            var side = Text(Property(fill, "side"));
            var direction = Text(Property(fill, "dir"));
            var (id, price, quantity) = (Identity(Property(fill, "tid")), Positive(Property(fill, "px")), Positive(Property(fill, "sz")));
            var (fee, feeToken) = (Number(Property(fill, "fee")), Text(Property(fill, "feeToken"), FeeTokenLength));
            var (closedPnl, at) = (Number(Property(fill, "closedPnl")), Timestamp(Property(fill, "time"), latestTimestamp));
            var (orderId, hash) = (Identity(Property(fill, "oid")), Text(Property(fill, "hash")));
            var venueContract = HyperliquidInstruments.Canonical(name) == name ? null : name;
            if (side is not ("A" or "B"))
            {
                // Issue #118: a well-formed row whose side Vessel does not recognize is row-level. Every other field is
                // validated above, so a malformed row still fails the read; this one is left out with a marker on its
                // market and order, never imported with a guessed side, and the rest of the read applies.
                omitted++;
                omissions?.Add(new(id, ExecutionOmission.UnrecognizedRow, "unrecognized side", HyperliquidInstruments.Canonical(name),
                    venueContract, orderId, at));
                continue;
            }
            fills.Add(new(
                id, HyperliquidInstruments.Canonical(name), SideOf(side), direction, price, quantity, fee, feeToken, closedPnl, at,
                orderId, hash, fill.GetRawText(),
                // closedPnl excludes the fee, which is reported separately.
                EffectOf(direction), ExecutionFacts.FeeReported, ExecutionFacts.PnlGross,
                VenueContractId: venueContract));
        }
        // Preserve venue side/direction as facts; they do not identify a journal play.
        return fills.OrderByDescending(fill => fill.OccurredAtUtc).ToList();
    }

    private static string? Lenient(Func<string> read) { try { return read(); } catch (VenueReadException) { return null; } }
    private static DateTimeOffset? LenientTime(Func<DateTimeOffset> read) { try { return read(); } catch (VenueReadException) { return null; } }

    /// <summary>Hyperliquid's B (bid) buys and A (ask) sells.</summary>
    public static string SideOf(string side) => side == "B" ? ExecutionFacts.Buy : ExecutionFacts.Sell;

    /// <summary>
    /// From Hyperliquid's <c>dir</c>: "Open Long", "Close Short", "Long &gt; Short" (a flip). Anything else, such as
    /// a liquidation or settlement wording, stays unknown rather than guessed.
    /// </summary>
    public static string EffectOf(string direction) => direction switch
    {
        "Open Long" or "Open Short" => ExecutionFacts.Open,
        "Close Long" or "Close Short" => ExecutionFacts.Close,
        "Long > Short" or "Short > Long" => ExecutionFacts.Flip,
        _ => ExecutionFacts.Unknown
    };

    internal const string WalletUnavailableNotice =
        "The stablecoin wallet could not be refreshed; any last observed balances and their time are kept, and the " +
        "account balance is unknown until it is read again.";

    /// <summary>
    /// A wallet read that failed on its own: an invalid or failed venue response, a dropped connection or a malformed
    /// body (Sol round 1 on 14b). Never a rate limit, cancellation or the read's deadline.
    /// </summary>
    private static bool WalletFailure(Exception error) => error switch
    {
        VenueRateLimitException => false,
        VenueReadException or HttpRequestException or IOException or JsonException => true,
        _ => false,
    };

    /// <summary>
    /// Modes whose perps and spot ledgers are separate. Unified and portfolio-margin accounts hold every balance in the
    /// wallet, so they still need it to refresh.
    /// </summary>
    private static bool SeparateLedgers(string accountMode) => accountMode is not ("unifiedAccount" or "portfolioMargin");

    internal static bool IsPrimaryContract(string name) => IsPerpetualContract(name) && !name.Contains(':');

    /// <summary>A perpetual on the primary or a builder DEX (<c>xyz:GOLD</c>), not a spot name (<c>@1</c>, <c>A/B</c>).</summary>
    internal static bool IsPerpetualContract(string name) => !name.StartsWith('@') && !name.Contains('/');

    private static string ReadAccountMode(JsonElement root)
    {
        var mode = Text(root);
        if (mode is not ("default" or "disabled" or "dexAbstraction" or "unifiedAccount" or "portfolioMargin"))
            throw new VenueReadException(InvalidResponse);
        return mode;
    }

    private static Dictionary<int, (string Symbol, string TokenId)> ReadStablecoinMetadata(JsonElement root)
    {
        var stablecoins = new Dictionary<int, (string Symbol, string TokenId)>();
        var indices = new HashSet<int>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in Array(Property(root, "tokens")).EnumerateArray())
        {
            var index = Integer(Property(token, "index"));
            var name = Text(Property(token, "name"));
            var id = Text(Property(token, "tokenId"));
            if (index < 0 || id.Length != 34 || !id.StartsWith("0x", StringComparison.Ordinal) ||
                !id.Skip(2).All(char.IsAsciiHexDigit))
                throw new VenueReadException(InvalidResponse);
            id = id.ToLowerInvariant();
            if (!indices.Add(index) || !identities.Add(id))
                throw new VenueReadException(InvalidResponse);
            if (!Stablecoins.TryGetValue(id, out var symbol))
                continue;
            if (name != symbol)
                throw new VenueReadException(InvalidResponse);
            stablecoins.Add(index, (symbol, id));
        }
        // An empty/unrecognized catalog cannot establish supported wallet zeros.
        if (stablecoins.Count == 0)
            throw new VenueReadException(InvalidResponse);
        return stablecoins;
    }

    private static VenueStablecoinWallet ReadStablecoinWallet(
        JsonElement state, IReadOnlyDictionary<int, (string Symbol, string TokenId)> metadata,
        string accountMode, DateTimeOffset observedAtUtc)
    {
        var observed = new Dictionary<int, VenueStablecoinBalance>();
        var indices = new HashSet<int>();
        foreach (var balance in Array(Property(state, "balances")).EnumerateArray())
        {
            var index = Integer(Property(balance, "token"));
            var name = Text(Property(balance, "coin"));
            if (index < 0 || !indices.Add(index))
                throw new VenueReadException(InvalidResponse);
            if (!metadata.TryGetValue(index, out var token))
                continue;
            if (name != token.Symbol)
                throw new VenueReadException(InvalidResponse);
            var total = Nonnegative(Property(balance, "total"));
            var held = Nonnegative(Property(balance, "hold"));
            if (held > total)
                throw new VenueReadException(InvalidResponse);
            var available = total - held;
            // Decimal subtraction can round even when both inputs are exact.
            // Check the difference at a common scale without binary floats.
            if (DecimalUnits(available) != DecimalUnits(total) - DecimalUnits(held))
                throw new VenueReadException(InvalidResponse);
            observed.Add(index, new(name, index, token.TokenId, total, held, available));
        }
        // Only a successfully observed sparse balance array establishes zero
        // for absent metadata-approved tokens. Missing/failed responses throw.
        var balances = metadata.OrderBy(token => token.Key).Select(token =>
            observed.TryGetValue(token.Key, out var balance)
                ? balance
                : new VenueStablecoinBalance(token.Value.Symbol, token.Key, token.Value.TokenId, 0m, 0m, 0m)).ToList();
        // The spot endpoint has no timestamp: this is local read observation time.
        // Never add this ledger to perp margin equity; unified modes overlap.
        // Available means total minus spot order holds, not collateral or a withdrawal guarantee.
        return new(observedAtUtc, accountMode, "hypercore-spot-stablecoins", balances);
    }

    // Matches the persisted fee-token column, so an oversized value fails as a venue read.
    private const int FeeTokenLength = 64;

    private static string Identity(JsonElement element)
    {
        var value = element.ValueKind switch
        {
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.String => Text(element),
            _ => throw new VenueReadException(InvalidResponse)
        };
        if (value.Length > 128 || !value.All(char.IsAsciiDigit))
            throw new VenueReadException(InvalidResponse);
        // No double/decimal conversion: identities can exceed JavaScript's safe integer range.
        var normalized = value.TrimStart('0');
        return normalized.Length == 0 ? "0" : normalized;
    }
}

/// <summary>Full validated primary metadata, including retired identities; shared across adapter instances.</summary>
public sealed class HyperliquidCatalogueCache(TimeProvider time)
{
    /// <summary>#184: spot token metadata, which names the stablecoins a wallet read validates against, changes slowly.</summary>
    public static readonly TimeSpan StablecoinLifetime = TimeSpan.FromMinutes(5);
    private readonly BoundedMarketDataCache<HyperliquidPerpetualReader.Catalogue> entries = new(time, 1, 1, _ => 1);
    private readonly BoundedMarketDataCache<HyperliquidPerpetualReader.Catalogue> builders = new(time, 1, 1, _ => 1);
    private readonly BoundedMarketDataCache<IReadOnlyDictionary<int, (string Symbol, string TokenId)>> stablecoins = new(time, 1, 1, _ => 1);
    internal Task<HyperliquidPerpetualReader.Catalogue> GetBuildersAsync(
        Func<CancellationToken, Task<HyperliquidPerpetualReader.Catalogue>> load, CancellationToken ct) =>
        builders.GetAsync("builders", load, _ => TimeSpan.FromMinutes(5), ct);
    internal Task<HyperliquidPerpetualReader.Catalogue> GetAsync(
        Func<CancellationToken, Task<HyperliquidPerpetualReader.Catalogue>> load, CancellationToken ct, bool refresh = false,
        Action? loaded = null) =>
        entries.GetAsync("primary", load, _ => TimeSpan.FromSeconds(60), ct, refresh, loaded);
    internal Task<IReadOnlyDictionary<int, (string Symbol, string TokenId)>> GetStablecoinsAsync(
        Func<CancellationToken, Task<IReadOnlyDictionary<int, (string Symbol, string TokenId)>>> load, CancellationToken ct) =>
        stablecoins.GetAsync("spot", load, _ => StablecoinLifetime, ct);
}
