using System.Text.Json;
using System.Text.Json.Serialization;
using Vessel.Application.Events;
using Vessel.Application.Sizing;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>
/// Byte-exact wire text of the lifecycle event data the store serializes: property order, casing, exact decimal strings and
/// explicit nulls, as the anonymous payloads in Persistence wrote them before they became typed records (review 2026-12, S2a).
/// The database golden tests (<c>VesselEventGoldenTests</c>) compare the stored events; jsonb does not keep property order.
/// </summary>
public sealed class VesselEventPayloadTests
{
    // VesselEventJson.Options (Persistence): web casing, and an absent value is an explicit null.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };
    private static readonly Guid LinkId = Guid.Parse("0192f0c4-0000-7000-8000-000000000001");
    private static readonly DateTimeOffset At = DateTimeOffset.UnixEpoch.AddYears(56);

    private static string Wire<T>(T value) => JsonSerializer.SerializeToElement(value, Options).GetRawText();

    [Fact]
    public void Link_change_data_keeps_its_wire_text()
    {
        Assert.Equal("""{"linkId":"0192f0c4-0000-7000-8000-000000000001","previous":null,"current":"suggested","role":"entry","source":"automatic"}""",
            Wire(VesselEventPayloads.LinkChanged(LinkId, null, "suggested", OrderLinkRole.Entry, OrderLinkSource.Automatic)));
        Assert.Equal("""{"linkId":"0192f0c4-0000-7000-8000-000000000001","previous":"suggested","current":"linked","role":"stop","source":"owner"}""",
            Wire(VesselEventPayloads.LinkChanged(LinkId, "suggested", "linked", OrderLinkRole.Stop, OrderLinkSource.Owner)));
    }

    [Fact]
    public void Status_change_data_keeps_its_wire_text_and_names_reasons_as_the_api_does()
    {
        var play = NewPlay();
        Assert.Equal("""{"previous":"draft","current":"planned","source":"owner","reason":null}""",
            Wire(VesselEventPayloads.StatusChanged(play.MarkPlanned(At).Change)));
        // F7: the API's name, never the enum's lowercase "changedmind".
        Assert.Equal("""{"previous":"draft","current":"cancelled","source":"owner","reason":"changed-mind"}""",
            Wire(VesselEventPayloads.StatusChanged(NewPlay().Cancel(CancelReason.ChangedMind, null, At))));
        Assert.Equal("""{"previous":"draft","current":"cancelled","source":"owner","reason":"invalidated"}""",
            Wire(VesselEventPayloads.StatusChanged(NewPlay().Cancel(CancelReason.Invalidated, null, At))));
        play.MarkOpen("Entry filled", At);
        Assert.Equal("""{"previous":"open","current":"unresolved","source":"owner","reason":"forced-exit-not-retained"}""",
            Wire(VesselEventPayloads.StatusChanged(play.DeclareUnresolved(UnresolvedReason.ForcedExitNotRetained, "Gone.", "[]", At))));
    }

    [Fact]
    public void Filled_data_keeps_its_wire_text()
    {
        var order = new ImportedOrder { Status = "filled", RemainingSize = 0, OriginalSize = 1.5m, ExternalOrderId = "o1" };
        var first = Fill("buy", 0.5m, 100);
        var second = Fill("buy", 1.0m, 101.5m);
        Assert.Equal("""{"role":"entry","side":"buy","filledQuantity":"1","cumulativeQuantity":"1.5","remainingQuantity":"0","averagePrice":"101","sourceFillCount":1,"sourceFillIdsComplete":true,"complete":true}""",
            Wire(VesselEventPayloads.Filled(OrderLinkRole.Entry, order, [second], [first, second])));
        var resting = new ImportedOrder { Status = "open", RemainingSize = 2.50m, OriginalSize = 3, ExternalOrderId = "o2" };
        Assert.Equal("""{"role":"stop","side":"sell","filledQuantity":"0.5","cumulativeQuantity":"0.5","remainingQuantity":"2.5","averagePrice":"99","sourceFillCount":1,"sourceFillIdsComplete":true,"complete":false}""",
            Wire(VesselEventPayloads.Filled(OrderLinkRole.Stop, resting, [Fill("sell", 0.5m, 99)], [Fill("sell", 0.5m, 99)])));
        Assert.Equal("1.5", VesselEventPayloads.CumulativeQuantity([first, second]));
    }

    [Fact]
    public void Closed_data_keeps_its_wire_text_with_known_fees()
    {
        var counted = new List<LinkedFill>
        {
            new(OrderLinkRole.Entry, Fill("buy", 0.5m, 100, fee: 0.005m)),
            new(OrderLinkRole.Exit, Fill("sell", 0.5m, 101, fee: 0.005m, pnl: 0.5m)),
            new(OrderLinkRole.Stop, Fill("sell", 0, 101, fee: 1, token: "HYPE")),
        };
        Assert.Equal("""{"enteredQuantity":"0.5","exitedQuantity":"0.5","closedPnlUsd":"0.5","closedPnlBasis":"gross","fees":[{"token":"HYPE","amount":"1"},{"token":"USDC","amount":"0.01"}],"feesComplete":true}""",
            Wire(VesselEventPayloads.Closed(counted, allocated: false)));
        // An allocated fill: the venue's closed P&L cannot be split, so it is unknown.
        Assert.Equal("""{"enteredQuantity":"0.5","exitedQuantity":"0.5","closedPnlUsd":null,"closedPnlBasis":"gross","fees":[{"token":"HYPE","amount":"1"},{"token":"USDC","amount":"0.01"}],"feesComplete":true}""",
            Wire(VesselEventPayloads.Closed(counted, allocated: true)));
        Assert.Equal("""{"enteredQuantity":"0","exitedQuantity":"0","closedPnlUsd":"0","closedPnlBasis":"gross","fees":[],"feesComplete":true}""",
            Wire(VesselEventPayloads.Closed([], allocated: false)));
        Assert.Equal("mixed", VesselEventPayloads.Closed([counted[0], new(OrderLinkRole.Exit, Fill("sell", 0.5m, 101, pnlBasis: ExecutionFacts.PnlNetOfFee))], false).ClosedPnlBasis);
    }

    // F6a: a manual fact without a fee projects as fee 0 with basis "unknown" and a blank token. It is left out of the fees,
    // never a known zero under a blank token, and the close says its fees are incomplete.
    [Fact]
    public void Closed_data_leaves_an_unknown_fee_out_and_marks_the_fees_incomplete()
    {
        var counted = new List<LinkedFill>
        {
            new(OrderLinkRole.Entry, Fill("buy", 1, 100, fee: 0, token: "", basis: "unknown")),
            new(OrderLinkRole.Exit, Fill("sell", 1, 101, fee: 0.10m, pnl: 1)),
        };
        Assert.Equal("""{"enteredQuantity":"1","exitedQuantity":"1","closedPnlUsd":"1","closedPnlBasis":"gross","fees":[{"token":"USDC","amount":"0.1"}],"feesComplete":false}""",
            Wire(VesselEventPayloads.Closed(counted, allocated: false)));
        Assert.Equal("""[]""", Wire(VesselEventPayloads.Closed([counted[0]], false).Fees));
        Assert.False(VesselEventPayloads.Closed([counted[0]], false).FeesComplete);
    }

    private static Play NewPlay() => TestPlays.Create(new Account(Guid.NewGuid(), Guid.NewGuid(), "hyperliquid", "Synthetic", TradingMode.Real),
        new("hyperliquid", "BTC"));

    private static ImportedFill Fill(string side, decimal quantity, decimal price, decimal fee = 0, string token = "USDC",
        string basis = ExecutionFacts.FeeReported, decimal pnl = 0, string pnlBasis = ExecutionFacts.PnlGross) => new()
    {
        Id = Guid.NewGuid(), ContractId = "BTC", SourceFillId = Guid.NewGuid().ToString(), Side = side, Direction = "",
        PositionEffect = side == "buy" ? ExecutionFacts.Open : ExecutionFacts.Close, Price = price, Quantity = quantity, Fee = fee,
        FeeToken = token, FeeBasis = basis, ClosedPnlUsd = pnl, PnlBasis = pnlBasis, OccurredAtUtc = At,
        ExternalOrderId = "o1", TransactionHash = ""
    };
}
