using System.Text.Json;
using Vessel.Application.Venues;

namespace Vessel.Infrastructure.Venues.Hyperliquid;

/// <summary>
/// trk #185: the weight of each <c>/info</c> request Vessel sends. Hyperliquid's REST limit is 1,200 weight per minute per
/// IP: <c>clearinghouseState</c> and <c>spotClearinghouseState</c> weigh 2 and every other info request 20; fill, order and
/// funding history add 1 per 20 returned items, candles 1 per 60
/// (https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/rate-limits-and-user-limits, recorded in
/// docs/architecture/hyperliquid-capabilities-research.md). Vessel spends 780 per minute by default: with the budget's
/// half-minute burst, the weight taken before requests is at most 1,170 in any rolling minute. The size weight is charged to
/// the shared bucket as each response arrives, so it is never lost, but it is known only afterwards: a minute in which large
/// pages arrive can exceed 1,170 by their size weight (up to 100 for a 2,000-fill page) before the bucket, then below zero,
/// holds the following requests back until it has repaid it. A venue 429 in that case holds every port as usual; a lower
/// <c>Vessel:VenueBudget:WeightPerMinute:hyperliquid</c> widens the margin.
/// </summary>
internal static class HyperliquidRequestWeights
{
    public static readonly VenueRequestLimit Limit = new(HyperliquidPerpetualReader.Id, 780,
        "https://hyperliquid.gitbook.io/hyperliquid-docs/for-developers/api/rate-limits-and-user-limits (1,200 weight per minute per IP)");

    private const int Light = 2, Standard = 20;
    private static readonly HashSet<string> LightTypes = new(StringComparer.Ordinal) { "clearinghouseState", "spotClearinghouseState" };
    private static readonly HashSet<string> PerTwenty = new(StringComparer.Ordinal)
    {
        "userFills", "userFillsByTime", "historicalOrders", "userFunding"
    };

    /// <summary>The weight paid before the request.</summary>
    public static int Base(string type) => LightTypes.Contains(type) ? Light : Standard;

    /// <summary>The weight a response adds for its returned items, or null when its size adds nothing.</summary>
    public static Func<JsonDocument, int>? Extra(string type) =>
        PerTwenty.Contains(type) ? document => Items(document) / 20 :
        type == "candleSnapshot" ? document => Items(document) / 60 : null;

    private static int Items(JsonDocument document) =>
        document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.GetArrayLength() : 0;
}
