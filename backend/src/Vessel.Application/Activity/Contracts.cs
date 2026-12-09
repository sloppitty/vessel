using System.Numerics;
using System.Text.Json.Serialization;
using Vessel.Application.Workspace;
using Vessel.Domain.Accounts;
using Vessel.Domain.Numerics;
using Vessel.Domain.Workspace;
using Vessel.Application.Sizing;
using Vessel.Domain.Common;

namespace Vessel.Application.Activity;

public sealed record ActivityFacts(IReadOnlyList<Account> Accounts, IReadOnlyList<ImportedFill> Fills,
    IReadOnlyList<AccountSnapshot> Snapshots, IReadOnlyDictionary<Guid, Guid> FillPlayIds)
{
    public IReadOnlyList<FundingPayment> FundingPayments { get; init; } = [];
    public IReadOnlyList<AccountFundingState> FundingStates { get; init; } = [];
    public IReadOnlyList<LeverageObservation> LeverageObservations { get; init; } = [];
    public IReadOnlyList<PaperPlayFacts> PaperPlays { get; init; } = [];
    /// <summary>
    /// Phase 2, item 7b: every durable omission marker (forced events included, since each also leaves one), with only what
    /// the walk needs: its time or read window and its market.
    /// </summary>
    public IReadOnlyList<ActivityOmission> Omissions { get; init; } = [];
    /// <summary>
    /// Phase 2, item 7b: venue-forced executions, shown with their exclusion. A store may read only the newest
    /// <see cref="ActivityService.MaxForcedEventRows"/>, with <see cref="ForcedEventCounts"/> counting every retained one.
    /// </summary>
    public IReadOnlyList<ForcedEvent> ForcedEvents { get; init; } = [];
    /// <summary>Retained forced events per account when <see cref="ForcedEvents"/> holds only the newest; null when it holds all.</summary>
    public IReadOnlyDictionary<Guid, int>? ForcedEventCounts { get; init; }
    /// <summary>
    /// Phase 2, item 9b: the owner's Activity facts revision these facts were read at, in the same snapshot; null when the
    /// facts do not come from the store. Every change to fills, orders, links, snapshots, funding, markers or forced events
    /// moves it in its own transaction.
    /// </summary>
    public long? Revision { get; init; }
}

/// <summary>
/// Issue #107: the facts the Activity aggregate reads besides retained history: the scoped enabled accounts, their latest
/// snapshots with positions and their funding coverage. Every monitor check rewrites some of them, so a cached aggregate is
/// rebased onto the current ones (<see cref="ActivityService.Rebase"/>) instead of being read and walked again.
/// </summary>
public sealed record ActivityObservations(IReadOnlyList<Account> Accounts, IReadOnlyList<AccountSnapshot> Snapshots,
    IReadOnlyList<AccountFundingState> FundingStates);

/// <summary>
/// Phase 2, item 7b: an omitted execution as Activity reads it (Sol round 1 on 7b): its market, canonical and native, either
/// possibly null, and its time, or the read window it lies in when the venue gave none. Never money, order or reason.
/// </summary>
public sealed record ActivityOmission(Guid Id, Guid AccountId, string? ContractId, string? VenueContractId,
    DateTimeOffset? OccurredAtUtc, DateTimeOffset? UncertainFromUtc, DateTimeOffset? UncertainToUtc)
{
    public static ActivityOmission From(ExecutionOmission marker) => new(marker.Id, marker.AccountId, marker.ContractId,
        marker.VenueContractId, marker.OccurredAtUtc, marker.UncertainFromUtc, marker.UncertainToUtc);
}
public interface IActivitySummaryReader
{
    Task<ActivitySummaries> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct, IReadOnlySet<Guid>? accountIds = null);
}

/// <summary>
/// Issue #108: the Activity read model. It serves a real page from per-account operation rows built by the same aggregate.
/// Issue #182: the worker rebuilds accounts whose retained history or observations changed; a read builds only an account
/// never built, and serves an out-of-date one from its last build with a coverage notice. Null means it could not settle
/// on built rows (writes kept racing), and the caller falls back to the in-memory aggregate.
/// </summary>
/// <remarks>
/// Issue #183: Overview, the sizing fallback and Review read their real-mode summaries from the same stored operations
/// (<see cref="ResultsAsync"/>, <see cref="ClosedOperationsAsync"/>), always from current parts, so they equal the in-memory
/// aggregate's figures without reading every retained fill. Null again means the caller falls back to the aggregate.
/// </remarks>
public interface IActivityPageReader
{
    Task<ActivityProjectedPage?> PageAsync(IReadOnlySet<Guid> accountIds, ActivityFilter filter, int page, int pageSize, CancellationToken ct);

    /// <summary>Overview's realized-result inputs for these real accounts, the period being exits (else last executions) in [from, asOf].</summary>
    Task<ActivityResultFacts?> ResultsAsync(IReadOnlySet<Guid> accountIds, DateTimeOffset asOf, DateTimeOffset? from, CancellationToken ct);

    /// <summary>
    /// The closed operations with an exit time of these enabled real accounts (all when null), with the missing-execution
    /// and allocated-fill rules applied in the store.
    /// </summary>
    Task<IReadOnlyList<ActivityClosedOperation>?> ClosedOperationsAsync(IReadOnlySet<Guid>? accountIds, IReadOnlySet<Guid> allocatedFillIds,
        CancellationToken ct);

    /// <summary>
    /// One operation's stored list row from the current part of an enabled real account (<see cref="ActivityStoredOperation.Summary"/>
    /// null when the part has no such operation), or null when the read model cannot answer.
    /// </summary>
    Task<ActivityStoredOperation?> OperationAsync(Guid accountId, string operationId, CancellationToken ct);
}

/// <summary>Issue #183: a stored operation's canonical contract and list row (as the version hashes it); both null when absent.</summary>
public sealed record ActivityStoredOperation(string? ContractId, string? Summary);

/// <summary>
/// <c>Vessel:Activity:ReadModel=Memory</c>: no read model, so every page and summary comes from the in-memory aggregate.
/// Registered explicitly by that mode in place of the read model.
/// </summary>
public sealed class AggregateActivityPages : IActivityPageReader
{
    public Task<ActivityProjectedPage?> PageAsync(IReadOnlySet<Guid> accountIds, ActivityFilter filter, int page, int pageSize,
        CancellationToken ct) => Task.FromResult<ActivityProjectedPage?>(null);

    public Task<ActivityResultFacts?> ResultsAsync(IReadOnlySet<Guid> accountIds, DateTimeOffset asOf, DateTimeOffset? from,
        CancellationToken ct) => Task.FromResult<ActivityResultFacts?>(null);

    public Task<IReadOnlyList<ActivityClosedOperation>?> ClosedOperationsAsync(IReadOnlySet<Guid>? accountIds,
        IReadOnlySet<Guid> allocatedFillIds, CancellationToken ct) => Task.FromResult<IReadOnlyList<ActivityClosedOperation>?>(null);

    public Task<ActivityStoredOperation?> OperationAsync(Guid accountId, string operationId, CancellationToken ct) =>
        Task.FromResult<ActivityStoredOperation?>(null);
}

/// <summary>
/// Issue #183: one account's closed and incomplete operations in an Overview period: <see cref="Incomplete"/> operations,
/// closed ones whose exit or net result is <see cref="Unknown"/>, closed ones with a known result (<see cref="Known"/>, summed
/// exactly in <see cref="KnownNetUsd"/>, null when there are none) and known ones left out for known missing executions.
/// </summary>
public sealed record ActivityAccountResult(Guid AccountId, int Incomplete, int Unknown, int Known, int Missing, string? KnownNetUsd);

/// <summary>
/// Issue #183: what Overview reads besides the workspace's accounts: the latest snapshots, the Activity coverage and funding
/// coverage of the scoped enabled accounts, their retained fill counts, and each account's period results (an account
/// without a closed or incomplete operation in the period has none).
/// </summary>
public sealed record ActivityResultFacts(IReadOnlyList<AccountSnapshot> Snapshots, IReadOnlyList<ActivityCoverageDto> Coverage,
    IReadOnlyList<AccountFundingState> FundingStates, IReadOnlyDictionary<Guid, int> FillCounts,
    IReadOnlyDictionary<Guid, ActivityAccountResult> Results);

/// <summary>
/// Issue #183: a closed operation as the sizing fallback and Review read it: the list row with its exact entry notional, and
/// whether it holds an execution of an order with known missing executions or an allocated fill.
/// </summary>
public sealed record ActivityClosedOperation(ActivityOperationDto Operation, bool MissingExecutions, bool Allocated);

/// <summary>
/// Issue #108: one read model page, as <see cref="ActivityService.PageAsync"/> builds it from the aggregate: the clamped page,
/// counts, version, facets and coverage, every unattributed funding payment, and the observed accounts and snapshots the
/// unrealized marks read. <see cref="Rows"/> carry only what the list and the marks read, never constituent executions.
/// </summary>
public sealed record ActivityProjectedPage(IReadOnlyList<ActivityOperationDto> Rows, int Page, int TotalCount, int ScopeCount,
    int RetainedFillCount, string Version, ActivityFacetsDto Facets, IReadOnlyList<ActivityCoverageDto> Coverage,
    IReadOnlyList<OperationFundingDto> UnassignedFunding, ActivityFacts Observed);

public interface IActivityStore
{
    // All retained facts, not the overview's most recent 100; owner-scoped and enabled accounts only.
    // An optional account set restricts every fact query; an empty set reads no facts.
    Task<ActivityFacts> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct, IReadOnlySet<Guid>? accountIds = null);
    /// <summary>
    /// Issue #183: one enabled real account's facts on the markets connected to <paramref name="contractId"/>
    /// (<see cref="ActivitySlice"/>), with its observations and every omission marker, in one snapshot. No accounts when the
    /// account is disabled; 404 when it is missing or foreign.
    /// </summary>
    Task<ActivityFacts> ReadContractAsync(Guid accountId, string contractId, CancellationToken ct);
    /// <summary>
    /// The titles of the owner's Plays among <paramref name="playIds"/>, read for the rows of one Activity page. Other
    /// owners' Plays, and Plays that no longer exist, are left out.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> PlayTitlesAsync(IReadOnlyCollection<Guid> playIds, CancellationToken ct);
}
public sealed record OperationFillDto(FillDto Fill, string Role, string Quantity, string Fee, string ClosedPnlUsd);
public sealed record OperationFeeDto(string Token, string Amount);
public sealed record OperationFundingDto(Guid Id, Guid AccountId, string SourceId, string ContractId, string? VenueContractId,
    DateTimeOffset OccurredAtUtc, string Amount, string Asset, string? OccurredAtUnixNanoseconds);
public sealed record ActivityOperationDto(string Id, Guid AccountId, string ContractId, string? Direction, string Status,
    DateTimeOffset? OpenedAtUtc, DateTimeOffset? ClosedAtUtc, DateTimeOffset LastOccurredAtUtc,
    string? Quantity, string? TotalEnteredQuantity, string? TotalExitedQuantity, string? OpenQuantity,
    string? AverageEntryPrice, string? AverageExitPrice, int EntryOrderCount, int ExitOrderCount, int FillCount,
    string ReportedClosedPnlUsd, string StablecoinFeesNominalUsd, IReadOnlyList<OperationFeeDto> OtherFees,
    string? NetResultUsd, string PnlBasis, Guid? PlayId, string PlayAssociation,
    IReadOnlyList<string> Coverage, IReadOnlyList<OperationFillDto> Fills, int OmittedFillCount = 0)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradingMode? TradingMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionSource { get; init; }
    [JsonIgnore]
    public IReadOnlyList<PaperExecutionDto> PaperExecutions { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PaperExecutionCount { get; init; }
    // Comparable before-fee P&L for display. The venue-reported facts above remain unchanged.
    public string? GrossClosedPnlUsd { get; init; }
    public string? TotalResultUsd { get; init; }
    public string? FundingNetUsd { get; init; }
    public string FundingStatus { get; init; } = "unavailable";
    public string FundingPnlBasis { get; init; } = FundingFacts.Unknown;
    public DateTimeOffset? FundingAsOfUtc { get; init; }
    public int FundingPaymentCount { get; init; }
    /// <summary>
    /// The latest venue-reported position leverage observed during the operation, with the lowest and highest when it
    /// changed. All three are null when no observation falls inside the operation. Only the latest is null, with the range
    /// kept, when the latest observation time reports conflicting values. Never inferred from margin, notional or a plan.
    /// </summary>
    public int? Leverage { get; init; }
    public int? LeverageMin { get; init; }
    public int? LeverageMax { get; init; }
    internal IReadOnlyList<FundingPayment> FundingPayments { get; init; } = [];
    // Why funding is not complete, for Phase 2, item 9b: a settlement shares a boundary's precision bucket, or one of the
    // attributed settlements is in an asset outside the nominal stablecoin list.
    internal bool FundingAmbiguous { get; init; }
    internal bool FundingUnsupported { get; init; }
    // The first retained execution, the lower bound for observations when opening entries are missing.
    internal DateTimeOffset FirstOccurredAtUtc { get; init; }
    // Leverage reported on this operation's executions, excluding split flip allocations.
    internal IReadOnlyList<(DateTimeOffset At, int Leverage)> FillLeverages { get; init; } = [];
    // The exact entry notional, Σ allocated entry quantity × fill price as 10^-56 units (never rounded), for the sizing
    // fallback's return.
    internal BigInteger? ExactEntryNotional { get; init; }
    // The imported executions behind the allocations, read lazily (order keys for sizing) without building row DTOs.
    internal IEnumerable<ImportedFill> SourceFills { get; init; } = [];
    // Internal partition identity, never the canonical display key or a serialized API field.
    internal ActivityContractKey ContractKey { get; init; }
    // Issue #90: the remaining quantity's average-cost basis for unrealized P&L; null when unknown. Never serialized.
    internal CostBasis? RemainingBasis { get; init; }
}
public sealed record ActivityCoverageDto(Guid AccountId, string? ContractId, string Notice);
public sealed record PaperExecutionDto(Guid Id, string EntryId, string? LevelId, string Role, string Price, string Quantity,
    string PnlUsd, DateTimeOffset OccurredAtUtc, DateTimeOffset CandleOpenAtUtc, DateTimeOffset CandleCloseAtUtc);

/// <summary>An Activity list row: every operation metric, without its constituent execution rows.</summary>
public sealed record ActivityOperationSummaryDto(string Id, Guid AccountId, string ContractId, string? Direction, string Status,
    DateTimeOffset? OpenedAtUtc, DateTimeOffset? ClosedAtUtc, DateTimeOffset LastOccurredAtUtc,
    string? Quantity, string? TotalEnteredQuantity, string? TotalExitedQuantity, string? OpenQuantity,
    string? AverageEntryPrice, string? AverageExitPrice, int EntryOrderCount, int ExitOrderCount, int FillCount,
    string ReportedClosedPnlUsd, string StablecoinFeesNominalUsd, IReadOnlyList<OperationFeeDto> OtherFees,
    string? NetResultUsd, string PnlBasis, Guid? PlayId, string PlayAssociation,
    IReadOnlyList<string> Coverage, string? GrossClosedPnlUsd)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradingMode? TradingMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionSource { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PaperExecutionCount { get; init; }
    public string? TotalResultUsd { get; init; }
    public string? FundingNetUsd { get; init; }
    public string FundingStatus { get; init; } = "unavailable";
    public string FundingPnlBasis { get; init; } = FundingFacts.Unknown;
    public DateTimeOffset? FundingAsOfUtc { get; init; }
    public int FundingPaymentCount { get; init; }
    public int? Leverage { get; init; }
    public int? LeverageMin { get; init; }
    public int? LeverageMax { get; init; }
    /// <summary>The linked Play's title, read for the page's rows only; null when unlinked or not readable.</summary>
    public string? PlayTitle { get; init; }
    /// <summary>
    /// The remaining position's unrealized P&amp;L for an open operation on this page, before fees and funding: the venue's
    /// current mark (<c>mark</c>, with the price) or the latest snapshot's venue-reported figure (<c>snapshot</c>), with
    /// the time it was read. Null when closed, incomplete or unmarked. Read per page; never part of the version.
    /// </summary>
    public string? UnrealizedPnlUsd { get; init; }
    public string? UnrealizedPnlSource { get; init; }
    public string? UnrealizedPnlMarkPrice { get; init; }
    public DateTimeOffset? UnrealizedPnlAsOfUtc { get; init; }
    public static ActivityOperationSummaryDto From(ActivityOperationDto o) => new(o.Id, o.AccountId, o.ContractId, o.Direction, o.Status,
        o.OpenedAtUtc, o.ClosedAtUtc, o.LastOccurredAtUtc, o.Quantity, o.TotalEnteredQuantity, o.TotalExitedQuantity, o.OpenQuantity,
        o.AverageEntryPrice, o.AverageExitPrice, o.EntryOrderCount, o.ExitOrderCount, o.FillCount, o.ReportedClosedPnlUsd,
        o.StablecoinFeesNominalUsd, o.OtherFees, o.NetResultUsd, o.PnlBasis, o.PlayId, o.PlayAssociation, o.Coverage, o.GrossClosedPnlUsd)
    {
        TotalResultUsd = o.TotalResultUsd, FundingNetUsd = o.FundingNetUsd, FundingStatus = o.FundingStatus,
        FundingPnlBasis = o.FundingPnlBasis, FundingAsOfUtc = o.FundingAsOfUtc, FundingPaymentCount = o.FundingPaymentCount,
        Leverage = o.Leverage, LeverageMin = o.LeverageMin, LeverageMax = o.LeverageMax,
        TradingMode = o.TradingMode, ExecutionSource = o.ExecutionSource, PaperExecutionCount = o.PaperExecutionCount
    };
}
public sealed record ActivityFacetsDto(IReadOnlyList<Guid> AccountIds, IReadOnlyList<string> Contracts);
/// <summary>
/// One page of operations after server-side filters. <c>ScopeCount</c> counts the scope before filters; <c>Version</c>
/// identifies the scoped operation set so a client can notice that later pages describe changed history.
/// </summary>
public sealed record ActivityPageDto(IReadOnlyList<ActivityOperationSummaryDto> Operations, int Page, int PageSize, int TotalCount,
    int ScopeCount, int RetainedFillCount, DateTimeOffset AsOfUtc, string Version, ActivityFacetsDto Facets,
    IReadOnlyList<ActivityCoverageDto> Coverage, string ScopeNote)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradingMode? TradingMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PaperExecutionCount { get; init; }
    public IReadOnlyList<OperationFundingDto> UnassignedFundingPayments { get; init; } = [];
    public int OmittedUnassignedFundingPaymentCount { get; init; }
}
/// <summary>Query-string values exactly as sent; <see cref="ActivityService"/> validates them.</summary>
public sealed record ActivityQuery(Guid? AccountId = null, string? Scope = null, string? Account = null, string? Portfolio = null,
    string? Contract = null, string? Direction = null, string? Status = null, string? Period = null, string? From = null,
    string? To = null, string? Page = null, string? PageSize = null, string? TradingMode = null);
/// <summary>One operation's constituent rows, chronological, earliest kept when capped.</summary>
public sealed record OperationFillsDto(string OperationId, IReadOnlyList<OperationFillDto> Fills, int OmittedFillCount)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TradingMode? TradingMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PaperExecutionDto>? PaperExecutions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OmittedPaperExecutionCount { get; init; }
    public IReadOnlyList<OperationFundingDto> FundingPayments { get; init; } = [];
    public int OmittedFundingPaymentCount { get; init; }
}
