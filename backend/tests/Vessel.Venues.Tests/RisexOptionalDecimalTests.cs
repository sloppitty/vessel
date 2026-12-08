using System.Text.Json.Nodes;
using Vessel.Application.Venues;

namespace Vessel.Tests;

/// <summary>Review F8: an optional RISEx decimal that is missing or empty is unknown (null), and a JSON number is refused.</summary>
public sealed partial class RisexAdapterTests
{
    private static async Task<VenueOrder> TpslOrder(Action<JsonObject> change)
    {
        var root = JsonNode.Parse(Tpsl)!;
        var row = root["data"]!["orders"]![0]!.AsObject();
        change(row);
        var read = await Reader(new() { ["/v1/orders/tpsl"] = root.ToJsonString() }).Reader.ReadOrdersAsync(Address, default);
        return read.Orders.Single(o => o.OrderId == "0xtpsl1");
    }

    [Fact]
    public async Task A_percentage_tpsl_without_a_reported_size_has_an_unknown_size()
    {
        foreach (var size in new JsonNode?[] { JsonValue.Create("0"), JsonValue.Create(""), null })
        {
            var order = await TpslOrder(row =>
            {
                if (size is null) row.Remove("size"); else row["size"] = size;
                row["size_percent_bps"] = 5000;
                row["status"] = "TPSL_ORDER_STATUS_SUCCESS";
            });
            Assert.False(order.IsPositionTpsl);
            Assert.Null(order.OriginalSize);
            Assert.Null(order.RemainingSize);
            Assert.Equal(VenueOrderStatus.Filled, order.Status);
        }
    }

    [Fact]
    public async Task A_fixed_size_tpsl_keeps_its_exact_size_and_a_missing_filled_size_leaves_the_remainder_unknown()
    {
        var order = await TpslOrder(row => { row["size"] = "0.0100"; row.Remove("size_percent_bps"); });
        Assert.Equal(((decimal?)0.01m, (decimal?)null), (order.OriginalSize, order.RemainingSize));
        order = await TpslOrder(row => { row["size"] = "0.0100"; row["filled_size"] = "0.004"; row.Remove("size_percent_bps"); });
        Assert.Equal(((decimal?)0.01m, (decimal?)0.006m), (order.OriginalSize, order.RemainingSize));
    }

    [Fact]
    public async Task A_whole_position_tpsl_with_an_empty_size_is_still_whole_position()
    {
        var order = await TpslOrder(row => row["size"] = "");
        Assert.True(order.IsPositionTpsl);
        Assert.Equal((decimal?)0m, order.OriginalSize);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("filled_size")]
    [InlineData("limit_price")]
    public async Task An_optional_decimal_sent_as_a_json_number_is_refused(string field)
    {
        await Assert.ThrowsAsync<VenueReadException>(() => TpslOrder(row => row[field] = 1));
    }

    [Fact]
    public async Task A_regular_order_with_a_numeric_stop_price_is_refused()
    {
        var root = JsonNode.Parse(Orders)!;
        root["data"]!["orders"]![0]!["stop_price"] = 80000;
        await Assert.ThrowsAsync<VenueReadException>(() =>
            Reader(new() { ["/v1/orders"] = root.ToJsonString() }).Reader.ReadOrdersAsync(Address, default));
    }
}
