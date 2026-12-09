using Vessel.Domain.Common;

namespace Vessel.Domain.Workspace;

/// <summary>
/// Vessel's own words for execution facts. Venue adapters translate into them, so matching, lifecycle and
/// results never read a venue's encoding. The venue's own wording stays beside them for display.
/// </summary>
public static class ExecutionFacts
{
    public const string Buy = "buy", Sell = "sell";

    /// <summary>What a fill did to the position: opened or increased it, reduced or closed it, or flipped it.</summary>
    public const string Open = "open", Close = "close", Flip = "flip", Unknown = "unknown";

    /// <summary>The fee is the venue's reported amount, or zero because the account tier trades fee-free.</summary>
    public const string FeeReported = "reported", FeeStandardAccountFree = "standard-account-free";

    /// <summary>Closed PnL before fees (the fee is reported separately) or with the fee already taken off.</summary>
    public const string PnlGross = "gross", PnlNetOfFee = "net-of-fee";

    public static bool IsSide(string? value) => value is Buy or Sell;
    public static bool IsEffect(string? value) => value is Open or Close or Flip or Unknown;
    public static bool IsFeeBasis(string? value) => value is FeeReported or FeeStandardAccountFree;
    public static bool IsPnlBasis(string? value) => value is PnlGross or PnlNetOfFee;

    /// <summary>The fill reduced, closed or flipped a position.</summary>
    public static bool Closes(string effect) => effect is Close or Flip;
}

// Only the latest coherent observation is retained. Unknown balances remain null.
public sealed class AccountSnapshot : IOwned
{
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    public string ValueScope { get; set; } = null!;
    public decimal? AccountValueUsd { get; set; }
    public decimal? WithdrawableUsd { get; set; }
    // Venue-reported available balance/free collateral, not a withdrawal guarantee.
    public decimal? AvailableMarginUsd { get; set; }
    public decimal? MarginUsedUsd { get; set; }
    /// <summary>
    /// Whether the read that produced <see cref="Positions"/> established every current position in its scope. When false the
    /// rows are the positions that read did return: each is a real observation, but an absent position is not flat and the
    /// list is not the account's whole picture, so counts and sums over it are unknown.
    /// </summary>
    public bool PositionsComplete { get; set; } = true;
    public List<AccountPosition> Positions { get; set; } = [];
    public DateTimeOffset? StablecoinsObservedAtUtc { get; set; }
    public string? AccountMode { get; set; }
    public string? StablecoinScope { get; set; }
    public List<AccountStablecoin> Stablecoins { get; set; } = [];
}

public sealed class AccountStablecoin : IOwned
{
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public int TokenIndex { get; set; }
    public string TokenId { get; set; } = null!;
    public string Symbol { get; set; } = null!;
    public decimal Total { get; set; }
    public decimal Held { get; set; }
    public decimal Available { get; set; }
}

public sealed class AccountPosition : IOwned
{
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public string ContractId { get; set; } = null!;
    public string? VenueContractId { get; set; }
    public decimal SignedQuantity { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal UnrealizedPnlUsd { get; set; }
    public decimal MarginUsedUsd { get; set; }
    public int? Leverage { get; set; }
    /// <summary>The venue's reported liquidation price at this snapshot (Phase 2, item 8a); null when it reports none.</summary>
    public decimal? LiquidationPrice { get; set; }
    /// <summary><c>cross</c> or <c>isolated</c> as the venue reports it; null when it does not.</summary>
    public string? MarginMode { get; set; }
}

/// <summary>
/// Issue #186: an imported fill's identity within its account is the venue trade ID on the venue-native market. The
/// native market is <see cref="ImportedFill.VenueContractId"/>, or the canonical <see cref="ImportedFill.ContractId"/>
/// where an adapter states none because the two are equal (Hyperliquid coins without an alias). Every adapter has stored
/// it that way since it first imported fills, so the derived name never takes part and a remapped canonical key cannot
/// import a trade twice, while a trade ID repeated on two native markets stays two fills.
/// </summary>
public static class FillIdentity
{
    public static string NativeContract(string contractId, string? venueContractId) => venueContractId ?? contractId;

    /// <summary>
    /// Whether two copies of one trade ID are the same trade: on the same native market, or, where either copy states no
    /// venue contract, under the same canonical contract. A venue contract newly stated where none was is not a new trade,
    /// whatever it names.
    /// </summary>
    public static bool SameTrade(string contractId, string? venueContractId, string otherContractId, string? otherVenueContractId) =>
        NativeContract(contractId, venueContractId) == NativeContract(otherContractId, otherVenueContractId) ||
        (venueContractId is null || otherVenueContractId is null) && contractId == otherContractId;
}

public sealed class ImportedFill : IOwned
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    /// <summary>Vessel's instrument key.</summary>
    public string ContractId { get; set; } = null!;
    /// <summary>The venue's own identifier when it differs from the key, e.g. a numeric market ID.</summary>
    public string? VenueContractId { get; set; }
    public string SourceFillId { get; set; } = null!;
    /// <summary><see cref="ExecutionFacts.Buy"/> or <see cref="ExecutionFacts.Sell"/>.</summary>
    public string Side { get; set; } = null!;
    /// <summary>The venue's own wording, for display.</summary>
    public string Direction { get; set; } = null!;
    public string PositionEffect { get; set; } = ExecutionFacts.Unknown;
    public decimal Price { get; set; }
    public decimal Quantity { get; set; }
    public decimal Fee { get; set; }
    public string FeeToken { get; set; } = null!;
    public string FeeBasis { get; set; } = ExecutionFacts.FeeReported;
    public decimal ClosedPnlUsd { get; set; }
    public string PnlBasis { get; set; } = ExecutionFacts.PnlGross;
    public DateTimeOffset OccurredAtUtc { get; set; }
    /// <summary>The venue's order ID. A fill belongs to the order with the same account, contract and external ID.</summary>
    public string ExternalOrderId { get; set; } = null!;
    public string TransactionHash { get; set; } = null!;
    /// <summary>
    /// The position leverage the venue reported on this execution, when it reports one as a whole number (RISEx).
    /// Null when the venue does not report it; never derived from margin or notional.
    /// </summary>
    public int? Leverage { get; set; }
    /// <summary>
    /// Phase 2, item 6b: first retained by an owner-started backfill. Its provenance only: a Play it opens or closes is
    /// recorded as history, never announced as news.
    /// </summary>
    public bool Backfilled { get; set; }
}

/// <summary>
/// A venue-reported position leverage seen by a refresh, kept after the latest snapshot replaces it so a closed
/// position's leverage is not lost. Recorded only when a position appears or its quantity, entry price or leverage
/// changes. An observation, never a correction of fills or snapshots.
/// </summary>
public sealed class LeverageObservation : IOwned
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public string ContractId { get; set; } = null!;
    public string? VenueContractId { get; set; }
    /// <summary>The snapshot's observation time (when Vessel read the venue), not an execution time.</summary>
    public DateTimeOffset ObservedAtUtc { get; set; }
    public decimal SignedQuantity { get; set; }
    public decimal EntryPrice { get; set; }
    public int Leverage { get; set; }
}

/// <summary>
/// A position's venue-reported risk context (Phase 2, item 8a): its liquidation price and margin mode as the venue reported
/// them, kept when the position appears, when its quantity, entry price or margin mode changes, or when its market
/// receives new executions, so a later review still sees them. The current snapshot always holds the latest figures; a
/// cross-margin liquidation price that only drifts with the account is not kept again. An observation, never an estimate.
/// </summary>
public sealed class RiskObservation : IOwned
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public string ContractId { get; set; } = null!;
    public string? VenueContractId { get; set; }
    /// <summary>The snapshot's observation time (when Vessel read the venue), not an execution time.</summary>
    public DateTimeOffset ObservedAtUtc { get; set; }
    public decimal SignedQuantity { get; set; }
    public decimal EntryPrice { get; set; }
    public decimal? LiquidationPrice { get; set; }
    public string? MarginMode { get; set; }
}

/// <summary>
/// A retained fill that the venue later reported with different facts (Phase 2, item 14c, F-12). The first stored copy is
/// kept and never overwritten. This records only which venue fields differed, never either payload, so Account detail can
/// say so. There is one row per retained fill: later differing reports widen the field set and add to the count.
/// </summary>
public sealed class FillImportConflict : IOwned
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    /// <summary>The retained fill whose first copy is kept.</summary>
    public Guid FillId { get; set; }
    public string ContractId { get; set; } = null!;
    public string SourceFillId { get; set; } = null!;
    /// <summary>The venue field names that differed, comma-separated in <c>FillConflictFields.All</c> order.</summary>
    public string Fields { get; set; } = null!;
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }
    /// <summary>Refreshes that reported a differing copy.</summary>
    public int Reports { get; set; }
}

/// <summary>
/// The venue facts compared when a retained fill ID is reported again. Vessel's own readings (position effect, fee and
/// P&amp;L bases) are left out: they follow Vessel's rules, not the venue's report. The canonical contract is compared
/// (issue #186): the fill's identity (<see cref="FillIdentity"/>) uses the native market instead, so a trade reported
/// under another canonical key keeps its first copy and is a conflict. The venue contract and leverage count only when
/// both copies state one; a value newly reported where none was is not a change.
/// </summary>
public static class FillConflictFields
{
    public const string Contract = "contract", Side = "side", Price = "price", Quantity = "quantity", Fee = "fee", FeeToken = "feeToken",
        ClosedPnl = "closedPnl", Time = "time", OrderId = "orderId", TransactionHash = "transactionHash",
        VenueContract = "venueContract", Leverage = "leverage", Direction = "direction";

    public static readonly IReadOnlyList<string> All =
        [Contract, Side, Direction, Price, Quantity, Fee, FeeToken, ClosedPnl, Time, OrderId, TransactionHash, VenueContract, Leverage];
}

/// <summary>
/// The only order properties the shared missing-executions rule may read (its other input is the order's retained fills).
/// The rule takes this type, so reading anything else does not compile; the journal search projection watches exactly these
/// members, so a change to one re-projects the order's Plays (#92).
/// </summary>
public interface IMissingExecutionsInputs
{
    bool ExecutionsOmitted { get; }
    string Status { get; }
    decimal? OriginalSize { get; }
    bool IsPositionTpsl { get; }
}

// The latest known state of a venue order that could belong to a Play. A fact, not trading intent.
public sealed class ImportedOrder : IOwned, IMissingExecutionsInputs
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    /// <summary>Vessel's instrument key.</summary>
    public string ContractId { get; set; } = null!;
    /// <summary>The venue's own identifier when it differs from the key, e.g. a numeric market ID.</summary>
    public string? VenueContractId { get; set; }
    /// <summary>The venue's order ID; unique per account and contract.</summary>
    public string ExternalOrderId { get; set; } = null!;
    /// <summary><see cref="ExecutionFacts.Buy"/> or <see cref="ExecutionFacts.Sell"/>.</summary>
    public string Side { get; set; } = null!;
    public string OrderType { get; set; } = null!;
    public decimal LimitPrice { get; set; }
    public decimal? TriggerPrice { get; set; }
    public bool ReduceOnly { get; set; }
    public bool IsPositionTpsl { get; set; }
    /// <summary>Null when the venue did not report the size (unknown, never zero).</summary>
    public decimal? OriginalSize { get; set; }
    public decimal? RemainingSize { get; set; }
    public DateTimeOffset PlacedAtUtc { get; set; }
    /// <summary>open, filled, triggered, canceled, rejected or other.</summary>
    public string Status { get; set; } = null!;
    public string VenueStatus { get; set; } = null!;
    public DateTimeOffset StatusAtUtc { get; set; }
    public DateTimeOffset ObservedAtUtc { get; set; }
    /// <summary>
    /// Phase 2, item 7: an import left out one of this order's executions (an omission marker names it). Its executions
    /// are then known to be missing whatever its status, under the shared rule; a later read never clears it.
    /// </summary>
    public bool ExecutionsOmitted { get; set; }
}

/// <summary>
/// Phase 2, item 7: an in-scope execution an import read but left out (forced, fee-bearing, missing reported P&amp;L, on
/// a market Vessel does not recognize, or a well-formed row with a value Vessel does not recognize). A durable marker, deduplicated by its native trade ID and kind: a later read that
/// no longer returns the row cannot erase it. It carries no money. Without a reported time, the read's window bounds it.
/// </summary>
public sealed class ExecutionOmission : IOwned
{
    public const string Forced = "forced", Fee = "fee", MissingPnl = "missing-pnl", UnrecognizedMarket = "unrecognized-market",
        UnrecognizedRow = "unrecognized-row";
    public static readonly IReadOnlyList<string> Kinds = [Forced, Fee, MissingPnl, UnrecognizedMarket, UnrecognizedRow];
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public string Kind { get; set; } = null!;
    /// <summary>Why it was left out, in plain words, for example "liquidation" or "fee-bearing or unverified fee".</summary>
    public string Reason { get; set; } = null!;
    public string SourceId { get; set; } = null!;
    /// <summary>The canonical contract; null when the market is one Vessel does not recognize.</summary>
    public string? ContractId { get; set; }
    public string? VenueContractId { get; set; }
    /// <summary>The native order ID, when the venue gives one.</summary>
    public string? OrderId { get; set; }
    public DateTimeOffset? OccurredAtUtc { get; set; }
    /// <summary>When no time was reported: the read's window the execution lies in.</summary>
    public DateTimeOffset? UncertainFromUtc { get; set; }
    public DateTimeOffset? UncertainToUtc { get; set; }
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }

    /// <summary>
    /// Whether a marker names a retained order (Sol round 1): the same venue order ID on the same market, by the order's
    /// identity rule. A marker on a recognized market names its canonical contract's order; when both name a native market
    /// they must agree, and a disagreement is null, a conflict that fails closed like a known order reported on another
    /// market. A marker on a market Vessel does not recognize names the order on that native market. A marker without
    /// any market names every order with its ID, since nothing rules one out.
    /// </summary>
    public static bool? Names(string? contractId, string? venueContractId, string orderId, ImportedOrder order)
    {
        if (order.ExternalOrderId != orderId) return false;
        if (contractId is not null)
        {
            if (contractId != order.ContractId) return false;
            return venueContractId is not null && order.VenueContractId is not null && venueContractId != order.VenueContractId ? null : true;
        }
        return venueContractId is null || venueContractId == (order.VenueContractId ?? order.ContractId);
    }
}

/// <summary>
/// Phase 2, item 7: a venue-forced execution (a Lighter liquidation, deleverage or market settlement), kept beside the
/// imported fills and never one of them: no link, no lifecycle change and no scored result. Money the venue did not
/// report or Vessel cannot verify stays null.
/// </summary>
public sealed class ForcedEvent : IOwned
{
    public const string Liquidation = "liquidation", Deleverage = "deleverage", Settlement = "settlement";
    public static readonly IReadOnlyList<string> Kinds = [Liquidation, Deleverage, Settlement];
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid AccountId { get; set; }
    public string SourceId { get; set; } = null!;
    public string Kind { get; set; } = null!;
    public string ContractId { get; set; } = null!;
    public string? VenueContractId { get; set; }
    /// <summary>The account's side of the execution, buy or sell.</summary>
    public string Side { get; set; } = null!;
    public decimal Quantity { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public string? OrderId { get; set; }
    public decimal? Fee { get; set; }
    public decimal? RealizedPnl { get; set; }
    /// <summary>Why it is not scored, in plain words.</summary>
    public string Exclusion { get; set; } = null!;
    public DateTimeOffset FirstSeenAtUtc { get; set; }
    public DateTimeOffset LastSeenAtUtc { get; set; }
}
