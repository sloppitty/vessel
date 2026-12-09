using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>Issue #186: which two copies of one venue trade ID are the same trade.</summary>
public sealed class FillIdentityTests
{
    [Theory]
    // Hyperliquid: an unaliased coin is its own native market; a changed mapping keeps the native coin.
    [InlineData("kFOO", null, "1000FOO", "kFOO", true)]
    [InlineData("1000FOO", "kFOO", "kFOO", null, true)]
    [InlineData("BTC", null, "ETH", null, false)]
    // RISEx: one canonical key on two native markets is two trades; the same market is one.
    [InlineData("DOGE", "13", "DOGE", "14", false)]
    [InlineData("DOGE", "13", "DOGE", "13", true)]
    [InlineData("DOGE", "13", "PEPE", "13", true)]
    // A venue contract newly stated where none was, under the same contract, is the same trade.
    [InlineData("BTC", null, "BTC", "0", true)]
    [InlineData("BTC", null, "ETH", "0", false)]
    public void Same_trade_is_the_native_market_or_an_unstated_venue_contract_under_one_contract(
        string contract, string? venue, string otherContract, string? otherVenue, bool same)
    {
        Assert.Equal(same, FillIdentity.SameTrade(contract, venue, otherContract, otherVenue));
        Assert.Equal(same, FillIdentity.SameTrade(otherContract, otherVenue, contract, venue));
    }
}
