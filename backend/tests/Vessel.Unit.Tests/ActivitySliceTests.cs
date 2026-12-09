using Vessel.Application.Activity;

namespace Vessel.Tests;

/// <summary>Issue #183: an expanded row reads the markets connected to its contract through any fact naming both.</summary>
public sealed class ActivitySliceTests
{
    [Fact]
    public void The_component_follows_native_markets_shared_between_canonical_contracts_and_stops_at_unrelated_ones()
    {
        (string, string?)[] pairs =
        [
            ("SOL", "SOL"), ("SOL", "xyz:SOL"), ("SOL", null),
            // A native market renamed to another canonical key pulls that contract in, and its other native market too.
            ("SOLX", "xyz:SOL"), ("SOLX", "abc:SOLX"),
            ("BTC", "BTC"), ("ETH", null)
        ];
        var (contracts, natives) = ActivitySlice.Component(pairs, "SOL");
        Assert.Equal(["SOL", "SOLX"], contracts.Order(StringComparer.Ordinal));
        Assert.Equal(["SOL", "abc:SOLX", "xyz:SOL"], natives.Order(StringComparer.Ordinal));
        Assert.True(ActivitySlice.Contains(contracts, natives, "OTHER", "abc:SOLX"));
        Assert.False(ActivitySlice.Contains(contracts, natives, "BTC", "BTC"));
        Assert.False(ActivitySlice.Contains(contracts, natives, "ETH", null));
    }

    [Fact]
    public void A_contract_without_facts_is_its_own_component()
    {
        var (contracts, natives) = ActivitySlice.Component([("BTC", "BTC")], "DOGE");
        Assert.Equal(["DOGE"], contracts);
        Assert.Empty(natives);
    }
}
