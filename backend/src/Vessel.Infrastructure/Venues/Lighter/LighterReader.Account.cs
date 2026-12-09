using System.Text.Json;
using System.Numerics;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Common;

namespace Vessel.Infrastructure.Venues.Lighter;

public sealed partial class LighterReader
{
    // Mainnet notices; each exchange words its own (LighterExchange). These names stay for existing callers.
    internal static string HistoryNotice => LighterExchange.Mainnet.HistoryNotice;
    internal static string PageLimitNotice => LighterExchange.Mainnet.PageLimitNotice;
    internal const string NonzeroRateNotice = "The account reports a nonzero maker or taker rate. No fills were imported.";
    internal const string CredentialRefusedNotice = "The optional read-only credential could not be verified. Public reads only; verify or replace the token.";
    internal const string HistoryRetryNotice = "The history credential was refused. Retrying this page once as a public read.";
    internal const string HistoryUnavailableNotice = "Recent execution history is unavailable without a usable read-only token. The public snapshot was refreshed; retained fills were not replaced.";
    /// <summary>
    /// One sentence counting every in-scope execution left out, by reason: no reported realized PnL, a fee that is
    /// nonzero or cannot be verified as zero, venue-forced liquidations, deleverages and market settlements (left out
    /// whatever their fee, and never called fee-bearing), out-of-scope self-trades and well-formed trades of a type Vessel
    /// does not recognize (row-level, so the rest of the read applies). For example "Omitted executions:
    /// 1 fee-bearing or unverified-fee, 1 liquidation, 2 deleverages." Null when nothing was left out. One sentence
    /// keeps the account's 1,200-character HistoryNotice column within budget with every reason at its largest count.
    /// </summary>
    internal static string? OmissionNotice(int missingPnl, int fees, int liquidations, int deleverages, int settlements, int selfTrades,
        int unrecognized = 0)
    {
        static string? Count(int count, string singular, string plural) => count > 0 ? $"{count} {(count == 1 ? singular : plural)}" : null;
        var parts = new[]
        {
            Count(missingPnl, "without reported PnL", "without reported PnL"),
            Count(fees, "fee-bearing or unverified-fee", "fee-bearing or unverified-fee"),
            Count(liquidations, "liquidation", "liquidations"),
            Count(deleverages, "deleverage", "deleverages"),
            Count(settlements, "market settlement", "market settlements"),
            Count(selfTrades, "self-trade", "self-trades"),
            Count(unrecognized, "of an unrecognized type", "of an unrecognized type"),
        }.OfType<string>().ToArray();
        return parts.Length == 0 ? null : $"Omitted executions: {string.Join(", ", parts)}.";
    }

    public async Task<PerpetualVenueReadResult> ReadAsync(string sourceId, CancellationToken cancellationToken) =>
        (await ReadCoreAsync(Index(sourceId, venue), null, null, cancellationToken)).Result;

    public Task<PerpetualVenueReadResult> ReadAsync(Account account, CancellationToken cancellationToken) =>
        ReadAsync(account, null, cancellationToken);

    public async Task<PerpetualVenueReadResult> ReadAsync(Account account, DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken)
    {
        var source = Source(account);
        var attempt = await credentials.ReadAttemptAsync(account.Id, cancellationToken);
        var (result, refused) = await ReadCoreAsync(source, attempt?.Token, fillsFromUtc, cancellationToken);
        // The account lock is reacquired after network I/O. A replacement cannot be marked by this attempt.
        if (refused && attempt is not null) await credentials.MarkRefusedAsync(account.Id, attempt.Revision, cancellationToken);
        return result;
    }

    /// <param name="fillsFromUtc">
    /// #184: with a start, paging stops once the trades, newest first, reach back before it; the page limit and its notice
    /// apply as without one. A read that cannot show its trades run newest first pages as without a start.
    /// </param>
    private Task<(PerpetualVenueReadResult Result, bool CredentialRefused)> ReadCoreAsync(string source, string? credential,
        DateTimeOffset? fillsFromUtc, CancellationToken cancellationToken) =>
        BoundedAsync(async ct =>
        {
            var refused = false;
            // #184: the cached catalogue, reloaded once only when this read names a market it does not list.
            var loaded = false;
            var catalogue = await CatalogueAsync(ct, loaded: () => loaded = true);
            using var account = await AccountAsync(source, ct);
            if (!loaded && NamesUnknownMarket(OpenPositionMarkets(account.RootElement), catalogue))
            {
                catalogue = await CatalogueAsync(ct, refresh: true);
                loaded = true;
            }
            var snapshot = ReadSnapshot(account.RootElement.GetProperty("accounts")[0], catalogue, timeProvider.GetUtcNow());
            // The index query validates exactly one matching account. Require the documented pagination
            // markers as well; missing markers or a local cap cannot establish a complete position list.
            var positionsComplete = account.RootElement.TryGetProperty("total", out var total) &&
                total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var count) && count == 1 &&
                account.RootElement.TryGetProperty("next_cursor", out var next) &&
                next.ValueKind == JsonValueKind.String && next.GetString() == "" &&
                Rows(json, account.RootElement.GetProperty("accounts")[0], "positions", MaxMarkets).GetArrayLength() < MaxMarkets &&
                catalogue.Markets.Count + catalogue.SpotIds.Count < MaxMarkets;
            var notices = new List<string> { venue.HistoryNotice };
            var feeFreeTier = false;
            var fillsAllowed = true;
            if (credential is not null)
            {
                try
                {
                    await BindAsync(source, credential, ct);
                    using var limits = await GetAsync("accountLimits?account_index=" + source, ct, credential);
                    var root = limits.RootElement;
                    var maker = json.Integer(json.Property(root, "current_maker_fee_tick"));
                    var taker = json.Integer(json.Property(root, "current_taker_fee_tick"));
                    fillsAllowed = maker == 0 && taker == 0;
                    // accountLimits uses tier codes; "standard" is user_tier_name, not user_tier.
                    feeFreeTier = fillsAllowed && Text(json, root, "user_tier") == "std";
                    if (!fillsAllowed) notices.Add(NonzeroRateNotice);
                }
                catch (LighterAuthenticationException)
                {
                    // A refused or expired optional credential must not block the public snapshot and public fills. A
                    // refused public binding read is not a credential refusal: it fails the refresh as a read failure.
                    credential = null;
                    refused = true;
                    notices.Add(CredentialRefusedNotice);
                }
            }

            var fills = new List<VenueFill>();
            var fillCoverage = new RawFillReadCoverage();
            var historyAvailable = fillsAllowed;
            var copies = new HashSet<VenueFill>();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            var selfTrades = 0;
            // Phase 2, item 7: the rows left out, once each across pages, for durable markers and forced-event facts.
            var omissions = new Dictionary<(string, string), VenueOmission>();
            var forced = new Dictionary<string, VenueForcedEvent>(StringComparer.Ordinal);
            string? cursor = null;
            // #184: whether every row read so far ran newest first, the oldest of them, and whether paging stopped at the start.
            var newestFirst = true;
            long? oldest = null;
            var windowRead = false;
            if (fillsAllowed)
                // Each exchange's budget respects its trades weight (Robinhood's is three times mainnet's).
                for (var page = 0; page < venue.TradePages; page++)
                {
                    var query = "trades?account_index=" + source +
                        "&market_type=perp&sort_by=timestamp&sort_dir=desc&limit=100&aggregate=false" +
                        (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                    JsonDocument trades;
                    try
                    {
                        try { trades = await GetAsync(query, ct, credential); }
                        catch (LighterAuthenticationException) when (credential is not null)
                        {
                            credential = null;
                            refused = true;
                            feeFreeTier = false;
                            notices.Add(HistoryRetryNotice);
                            trades = await GetAsync(query, ct);
                        }
                    }
                    // A public history read refused for want of a token (the docs call history auth-gated).
                    catch (LighterPublicRefusedException)
                    {
                        notices.Add(HistoryUnavailableNotice);
                        historyAvailable = false;
                        cursor = null;
                        break;
                    }
                    using (trades)
                    {
                        if (!loaded && NamesUnknownMarket(TradeMarkets(trades.RootElement), catalogue))
                        {
                            catalogue = await CatalogueAsync(ct, refresh: true);
                            loaded = true;
                        }
                        var latest = timeProvider.GetUtcNow().AddMinutes(5);
                        newestFirst = newestFirst && NewestFirst(trades.RootElement, latest.ToUnixTimeMilliseconds(), ref oldest);
                        var result = ReadFills(trades.RootElement, catalogue, source, latest, feeFreeTier);
                        fillCoverage.Observe(Rows(json, trades.RootElement, "trades", PageSize),
                            row => json.Timestamp(json.Property(row, "timestamp"), latest.ToUnixTimeMilliseconds()));
                        // Keep changed facts for the shared import-conflict recorder; raw-response differences alone are not new facts.
                        foreach (var fill in result.Fills)
                            if (copies.Add(fill with { RawJson = "" })) fills.Add(fill);
                        selfTrades += result.SelfTrades;
                        foreach (var omission in result.Omissions) omissions.TryAdd((omission.Kind, omission.SourceId), omission);
                        foreach (var forcedEvent in result.ForcedEvents) forced.TryAdd(forcedEvent.SourceId, forcedEvent);
                        cursor = Cursor(json, trades.RootElement);
                    }
                    if (cursor is null) break;
                    if (!cursors.Add(cursor)) throw json.Invalid();
                    // Every trade from the start on has been read; the rest are older. The read stays truncated, since a page
                    // remains, and reaches back past the start, so it leaves no gap.
                    if (fillsFromUtc is { } from && newestFirst && oldest < from.ToUnixTimeMilliseconds())
                    {
                        windowRead = true;
                        break;
                    }
                }
            if (cursor is not null && !windowRead) notices.Add(venue.PageLimitNotice);
            // Issue #118: counted from the deduplicated markers, so a trade on two overlapping pages counts once. Every
            // in-scope omission has a marker; a count above the markers would leave every contract gapped (#94).
            int Omitted(string kind, string? reason = null) =>
                omissions.Values.Count(o => o.Kind == kind && (reason is null || o.Reason == reason));
            var missingPnl = Omitted(ExecutionOmission.MissingPnl);
            var fees = Omitted(ExecutionOmission.Fee);
            var liquidations = Omitted(ExecutionOmission.Forced, "liquidation");
            var deleverages = Omitted(ExecutionOmission.Forced, "deleverage");
            var settlements = Omitted(ExecutionOmission.Forced, "market settlement");
            var unrecognized = Omitted(ExecutionOmission.UnrecognizedRow);
            if (OmissionNotice(missingPnl, fees, liquidations, deleverages, settlements, selfTrades, unrecognized) is { } omitted) notices.Add(omitted);
            return (new PerpetualVenueReadResult(snapshot,
                catalogue.Markets.Where(m => m.Active).Select(m => m.Instrument!).ToArray(), fills, string.Join(" ", notices),
                PositionsComplete: positionsComplete,
                FillHistoryTruncated: historyAvailable ? cursor is not null || fillCoverage.Count == venue.TradePages * PageSize : null,
                OldestRawFillAtUtc: historyAvailable ? fillCoverage.OldestAtUtc : null,
                // Self-trades are out of scope (they leave the position unchanged); these are in-scope facts left out.
                OmittedExecutions: missingPnl + fees + liquidations + deleverages + settlements + unrecognized)
            { Omissions = omissions.Values.ToList(), ForcedEvents = forced.Values.ToList() }, refused);
        }, cancellationToken);

    /// <summary>
    /// #184: whether a page's rows, after those already read, run newest first, moving <paramref name="oldest"/> to its
    /// last row. A row without a valid time leaves the order unknown. Out-of-scope rows count too: paging spans all of them.
    /// </summary>
    private bool NewestFirst(JsonElement root, long latest, ref long? oldest)
    {
        if (!root.TryGetProperty("trades", out var rows) || rows.ValueKind != JsonValueKind.Array) return false;
        foreach (var row in rows.EnumerateArray())
        {
            long at;
            try { at = json.Timestamp(json.Property(row, "timestamp"), latest).ToUnixTimeMilliseconds(); }
            catch (VenueReadException) { return false; }
            if (at > oldest) return false;
            oldest = at;
        }
        return true;
    }

    /// <summary>#184: whether any market ID is one the catalogue neither lists nor knows as spot. Malformed rows are left to the parser.</summary>
    private static bool NamesUnknownMarket(IEnumerable<JsonElement> ids, Catalogue catalogue) =>
        ids.Any(id => (id.ValueKind == JsonValueKind.Number ? id.GetRawText() : id.ValueKind == JsonValueKind.String ? id.GetString() : null)
            is { } market && catalogue.ById(market) is null && !catalogue.SpotIds.Contains(market));

    /// <summary>Market IDs of the account's positions that are not reported as zero.</summary>
    private static IEnumerable<JsonElement> OpenPositionMarkets(JsonElement root) =>
        root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array && accounts.GetArrayLength() > 0 &&
        accounts[0].ValueKind == JsonValueKind.Object && accounts[0].TryGetProperty("positions", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Object && !(row.TryGetProperty("position", out var size) &&
                    size.ValueKind == JsonValueKind.String && decimal.TryParse(size.GetString(), System.Globalization.NumberStyles.Number,
                        System.Globalization.CultureInfo.InvariantCulture, out var value) && value == 0))
                .Select(row => row.TryGetProperty("market_id", out var id) ? id : default)
            : [];

    private static IEnumerable<JsonElement> TradeMarkets(JsonElement root) =>
        root.TryGetProperty("trades", out var rows) && rows.ValueKind == JsonValueKind.Array
            ? rows.EnumerateArray().Select(row => row.ValueKind == JsonValueKind.Object && row.TryGetProperty("market_id", out var id) ? id : default)
            : [];

    internal static VenueSnapshot ReadSnapshot(JsonElement account, Catalogue catalogue, DateTimeOffset observed)
    {
        var exchange = catalogue.Exchange;
        var json = exchange.Json;
        // https://docs.lighter.xyz/trading/multi-asset-margin.md: non-collateral margin changes equity semantics.
        // Unified collateral-only accounts use the ordinary perps calculation; do not reject them just for their mode.
        // The exchange's collateral (USDC on mainnet, USDG on Robinhood) must be asset 3. Robinhood margin-enables
        // tokenized stocks; they are refused rather than valued.
        foreach (var asset in Rows(json, account, "assets", 256).EnumerateArray())
        {
            var symbol = Text(json, asset, "symbol", 24);
            var margin = Nonnegative(json, asset, "margin_balance");
            if (symbol != exchange.Collateral && margin != 0)
                throw new VenueReadException(exchange.CollateralUnsupported);
            if (symbol == exchange.Collateral && Identity(json, json.Property(asset, "asset_id")) != LighterExchange.CollateralAssetId)
                throw json.Invalid();
        }
        if (account.TryGetProperty("bo_positions", out var binary) && json.Array(binary).GetArrayLength() > 0)
            throw new VenueReadException(exchange.BinaryUnsupported);

        var positions = new List<VenuePosition>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var isolatedRequirement = 0m;
        foreach (var row in Rows(json, account, "positions", MaxMarkets).EnumerateArray())
        {
            var quantity = Nonnegative(json, row, "position");
            if (quantity == 0) continue;
            var id = Identity(json, json.Property(row, "market_id"));
            var market = catalogue.ById(id) ?? throw new VenueReadException(exchange.PositionMarketUnsupported);
            if (!ids.Add(id) || Text(json, row, "symbol", 24) != market.Key) throw json.Invalid();
            var sign = json.Integer(json.Property(row, "sign"));
            var mode = json.Integer(json.Property(row, "margin_mode"));
            var fraction = json.Positive(json.Property(row, "initial_margin_fraction"));
            if (sign is not (-1 or 1) || mode is not (0 or 1) || fraction > 100) throw json.Invalid();
            // Official IMR = abs(position) * mark * fraction. position_value is the reported mark notional.
            // Isolated allocated_margin is COLLATERAL, not IMR, and must not be used as margin requirement.
            var notional = Nonnegative(json, row, "position_value");
            var requirement = checked(notional * fraction / 100m);
            if (StrictJson.DecimalUnits(requirement) * 100 * BigInteger.Pow(10, 28) !=
                StrictJson.DecimalUnits(notional) * StrictJson.DecimalUnits(fraction)) throw json.Invalid();
            if (mode == 1) isolatedRequirement = ExactSum(json, isolatedRequirement, requirement);
            var leverage = 100m / fraction;
            // The reported liquidation price when present; zero means none, and a negative one is an invalid response.
            var liquidation = json.OptionalAmount(row, "liquidation_price");
            if (liquidation < 0) throw json.Invalid();
            positions.Add(new(market.Key, quantity * sign, json.Positive(json.Property(row, "avg_entry_price")),
                Number(json, row, "unrealized_pnl"), requirement,
                leverage <= 1000 && leverage == decimal.Truncate(leverage) ? (int)leverage : null,
                VenueContractId: id, LiquidationPrice: liquidation is > 0 ? liquidation : null,
                MarginMode: mode == 1 ? MarginModes.Isolated : MarginModes.Cross));
        }
        return new(observed, exchange.SnapshotScope, Number(json, account, "total_asset_value"), null,
            ExactSum(json, Nonnegative(json, account, "cross_initial_margin_requirement"), isolatedRequirement), positions,
            AvailableMarginUsd: json.OptionalAmount(account, "available_balance"));
    }

    private static decimal ExactSum(StrictJson json, decimal first, decimal second)
    {
        var result = checked(first + second);
        if (StrictJson.DecimalUnits(result) != StrictJson.DecimalUnits(first) + StrictJson.DecimalUnits(second)) throw json.Invalid();
        return result;
    }

    internal sealed record FillPage(IReadOnlyList<VenueFill> Fills, int MissingPnl, int Fees, int SelfTrades = 0,
        int Liquidations = 0, int Deleverages = 0, int Settlements = 0)
    {
        /// <summary>Phase 2, item 7: every in-scope row left out, and the venue-forced ones as facts.</summary>
        public IReadOnlyList<VenueOmission> Omissions { get; init; } = [];
        public IReadOnlyList<VenueForcedEvent> ForcedEvents { get; init; } = [];
    }

    internal static string Effect(string side, decimal before, decimal quantity) =>
        before == 0 || (before > 0) == (side == ExecutionFacts.Buy) ? ExecutionFacts.Open
        : quantity > Math.Abs(before) ? ExecutionFacts.Flip : ExecutionFacts.Close;

    // The official Trade schema now explicitly calls ask/bid_account_pnl realized PnL for the queried account.
    // https://apidocs.lighter.xyz/reference/trades.md, verified 2026-10-07.
    // Missing PnL is zero only for a verified non-reducing execution, never for a close or flip.
    internal static FillPage ReadFills(JsonElement root, Catalogue catalogue, string source, DateTimeOffset latest, bool standardTier)
    {
        var json = catalogue.Exchange.Json;
        // Standard-account fills are fee-free; the fee token and quote are the exchange's collateral.
        var collateral = catalogue.Exchange.Collateral;
        var fills = new List<VenueFill>();
        var missingPnl = 0;
        var fees = 0;
        var selfTrades = 0;
        var (liquidations, deleverages, settlements) = (0, 0, 0);
        var omissions = new List<VenueOmission>();
        var forced = new List<VenueForcedEvent>();
        foreach (var row in Rows(json, root, "trades", PageSize).EnumerateArray())
        {
            var marketId = Identity(json, json.Property(row, "market_id"));
            if (catalogue.SpotIds.Contains(marketId)) continue;
            var market = catalogue.ById(marketId) ?? throw json.Invalid();
            var ask = Identity(json, json.Property(row, "ask_account_id")) == source;
            var bid = Identity(json, json.Property(row, "bid_account_id")) == source;
            if (!ask && !bid) throw json.Invalid();
            // A self-trade has two account roles and cannot become a single execution fact without inventing semantics.
            // Omit it like other unsupported records; failing would block every refresh while it stays in recent history.
            if (ask && bid) { selfTrades++; continue; }
            var side = ask ? ExecutionFacts.Sell : ExecutionFacts.Buy;
            var maker = json.Boolean(json.Property(row, "is_maker_ask")) == ask;
            var role = maker ? "maker" : "taker";
            var before = Number(json, row, role + "_position_size_before");
            var quantity = json.Positive(json.Property(row, "size"));
            var effect = Effect(side, before, quantity);
            if (row.TryGetProperty(role + "_position_sign_changed", out var changed)) json.Boolean(changed);
            var type = Text(json, row, "type");

            // Trade fee fields are rates, not fee amounts. Never apply the other counterparty's tier to this account.
            // Both official web clients normalize absent/null protocol and integrator fee ticks to zero.
            // See docs/architecture/lighter-import-investigation.md for the first-party evidence.
            // Standard TWAP and integrator fees must still pass the explicit per-execution checks.
            var hasFee = row.TryGetProperty(role + "_fee", out var rate) && rate.ValueKind != JsonValueKind.Null;
            var rateValue = hasFee ? json.Integer(rate) : 0;
            var integratorRate = row.TryGetProperty("integrator_" + role + "_fee", out var integrator) &&
                integrator.ValueKind != JsonValueKind.Null ? json.Integer(integrator) : 0;
            var pnlName = ask ? "ask_account_pnl" : "bid_account_pnl";
            // Phase 2, item 7: a row left out keeps its identity, so its marker is durable and deduplicated. The trade ID
            // is required; its order, time, price and P&L are kept when they are valid and are otherwise unknown.
            var id = ExactId(json, row, "trade_id", "trade_id_str");
            T? Lenient<T>(Func<T> read) where T : struct { try { return read(); } catch (VenueReadException) { return null; } }
            string? OmittedOrder() { try { return ExactId(json, row, ask ? "ask_id" : "bid_id", ask ? "ask_id_str" : "bid_id_str"); } catch (VenueReadException) { return null; } }
            DateTimeOffset? OmittedTime() => Lenient(() => json.Timestamp(json.Property(row, "timestamp"), latest.ToUnixTimeMilliseconds()));
            void Omit(string kind, string reason) => omissions.Add(new(id, kind, reason, market.Key, marketId, OmittedOrder(), OmittedTime()));
            // The strict reads of an imported trade's order, time, price and hash.
            (string OrderId, DateTimeOffset At, decimal Price, string Hash) Strict()
            {
                var hash = Text(json, row, "tx_hash", 256);
                if (!hash.All(char.IsAsciiHexDigit)) throw json.Invalid();
                return (ExactId(json, row, ask ? "ask_id" : "bid_id", ask ? "ask_id_str" : "bid_id_str"),
                    json.Timestamp(json.Property(row, "timestamp"), latest.ToUnixTimeMilliseconds()), json.Positive(json.Property(row, "price")), hash);
            }
            // Issue #118: a well-formed row of a type Vessel does not recognize is row-level. It is left out with a marker
            // on its market, so its operation counts as incomplete, and the rest of the read applies. Every field an
            // imported trade needs is validated first, unlike the older omissions, so a malformed row still fails the read.
            if (type is not ("trade" or "liquidation" or "deleverage" or "market-settlement"))
            {
                json.OptionalAmount(row, pnlName);
                var known = Strict();
                omissions.Add(new(id, ExecutionOmission.UnrecognizedRow, "unrecognized trade type", market.Key, marketId, known.OrderId, known.At));
                continue;
            }
            // Venue-forced executions are omitted whatever their (still validated) fee, and counted by kind, not as fee-bearing.
            // Each is also kept as a forced-event fact. Lighter reports fee rates, not amounts, so the fee stays unknown.
            if (type is "liquidation" or "deleverage" or "market-settlement")
            {
                var (kind, reason) = type switch
                {
                    "liquidation" => (ForcedEvent.Liquidation, "liquidation"),
                    "deleverage" => (ForcedEvent.Deleverage, "deleverage"),
                    _ => (ForcedEvent.Settlement, "market settlement")
                };
                if (type == "liquidation") liquidations++; else if (type == "deleverage") deleverages++; else settlements++;
                Omit(ExecutionOmission.Forced, reason);
                // Without a valid time the marker's read window bounds it; there is then no forced-event fact to place.
                if (OmittedTime() is { } forcedAt)
                    forced.Add(new(id, kind, market.Key, marketId, side, quantity, Lenient(() => json.Positive(json.Property(row, "price"))),
                        forcedAt, OmittedOrder(), null, Lenient(() => json.OptionalAmount(row, pnlName) ?? throw json.Invalid())));
                continue;
            }
            if (rateValue != 0 || integratorRate != 0)
            {
                fees++;
                Omit(ExecutionOmission.Fee, "fee-bearing or unverified fee");
                continue;
            }
            var reportedPnl = json.OptionalAmount(row, pnlName);
            if (reportedPnl is null && effect != ExecutionFacts.Open) { missingPnl++; Omit(ExecutionOmission.MissingPnl, "no reported realized P&L"); continue; }
            var pnl = reportedPnl ?? 0m;
            var (orderId, at, price, hash) = Strict();
            var direction = effect switch
            {
                ExecutionFacts.Open => ask ? "Open Short" : "Open Long",
                ExecutionFacts.Close => ask ? "Close Long" : "Close Short",
                _ => ask ? "Long to Short" : "Short to Long"
            };
            // Project only validated fields; never persist unknown server fields which might echo an auth header.
            var raw = JsonSerializer.Serialize(new
            {
                trade_id = id, market_id = marketId, type, ask_account_id = Identity(json, json.Property(row, "ask_account_id")),
                bid_account_id = Identity(json, json.Property(row, "bid_account_id")), order_id = orderId,
                size = Text(json, row, "size"), price = Text(json, row, "price"),
                realized_pnl = reportedPnl is not null ? Text(json, row, pnlName) : null,
                timestamp = at.ToUnixTimeMilliseconds(), tx_hash = hash, account_role = role,
                position_size_before = Text(json, row, role + "_position_size_before"),
                fee_rate = hasFee ? (int?)rateValue : null, integrator_fee_rate = integratorRate
            });
            fills.Add(new(id, market.Key, side, direction, price, quantity, 0, collateral, pnl, at, orderId, hash, raw,
                effect, standardTier ? ExecutionFacts.FeeStandardAccountFree : ExecutionFacts.FeeReported,
                ExecutionFacts.PnlGross, marketId));
        }
        return new(fills, missingPnl, fees, selfTrades, liquidations, deleverages, settlements) { Omissions = omissions, ForcedEvents = forced };
    }
}
