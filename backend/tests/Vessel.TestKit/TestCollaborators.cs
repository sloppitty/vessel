using Vessel.Application.Activity;
using Vessel.Application.Common;
using Vessel.Application.Credentials;
using Vessel.Application.MarketData;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Application.Paper;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Review;
using Vessel.Application.Sizing;
using Vessel.Application.Venues;
using Vessel.Application.Workspace;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;
using Vessel.Domain.Plays;
using Vessel.Domain.Workspace;
using Vessel.Infrastructure.Venues.Hyperliquid;
using Vessel.Infrastructure.Venues.Lighter;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// Test-only stand-ins for collaborators that production services require (trk #179). Production hosts register every
/// one of them, so a missing registration fails at startup; a test that does not exercise a collaborator passes one of
/// these instead of relying on a constructor default.
/// </summary>
internal static class TestCollaborators
{
    /// <summary>A registry with no venues: no descriptor, reader or funding for any venue ID.</summary>
    public static IVenueRegistry NoVenues { get; } = new VenueRegistry([], [], [], [], [], [], [], []);

    /// <summary>A request without a journal owner; per-user limits then share the empty owner's bucket.</summary>
    public static IJournalOwnerContext NoOwner { get; } = new CoreOwner(Guid.Empty);

    /// <summary>Paper execution unavailable: every paper call answers 503, as a host without Paper would.</summary>
    public static IPaperTradingService NoPaper { get; } = new UnavailablePaper();

    /// <summary>No discrepancy evaluation: nothing is evaluated, settled or listed.</summary>
    public static IMonitorEvaluator NoEvaluator { get; } = new NothingEvaluated();

    public static IMonitorRunLog NoRunLog { get; } = new UnloggedRuns();

    /// <summary>No imported positions: Review includes none, whatever the query asks.</summary>
    public static IReviewPositionSource NoPositions { get; } = new NoImportedPositions();

    /// <summary>No diary request store: an allocation request fails, as before a diary existed.</summary>
    public static IDiaryStore NoDiary { get; } = new MissingDiary();

    /// <summary>No usable read-only credential for any account.</summary>
    public static IAccountCredentialReader NoCredentials { get; } = new UnusableCredentials();

    /// <summary>An Activity service whose summaries are aggregated from <paramref name="store"/> on every read.</summary>
    public static ActivityService Activity(IActivityStore store, IWorkspaceStore workspace, TimeProvider time,
        IVenueRegistry? venues = null, IActivitySummaryReader? summaries = null, MarketContextCache? marks = null,
        IActivityPageReader? pages = null)
    {
        venues ??= NoVenues;
        return new(store, workspace, time, venues, summaries ?? new UncachedSummaries(store, venues),
            marks ?? new MarketContextCache(time), pages ?? new AggregateActivityPages());
    }

    /// <summary>An Activity service over no retained facts.</summary>
    public static ActivityService NoActivity(TimeProvider time) =>
        Activity(new EmptyActivity(), new MemoryWorkspaceStore(Guid.Empty), time);

    public static ReviewService Review(IReviewStore store, TimeProvider time, IVenueRegistry? venues = null,
        IReviewPositionSource? positionSource = null) =>
        new(store, time, venues ?? NoVenues, positionSource ?? NoPositions);

    public static SizingService Sizing(ISizingStore store, IJournalOwnerContext owner, TimeProvider time, IUnitOfWork unitOfWork,
        ActivityService? activity = null, IVenueRegistry? venues = null) =>
        new(store, owner, time, unitOfWork, activity ?? NoActivity(time), venues ?? NoVenues);

    /// <summary>A Hyperliquid reader with its own catalogue cache on the same clock, as each test reader had before.</summary>
    public static HyperliquidPerpetualReader Hyperliquid(HttpClient client, TimeProvider time, bool builderMarkets = false,
        VenueRequestBudget? budget = null) =>
        new(client, time, budget ?? NoBudget(time), new HyperliquidCatalogueCache(time), builderMarkets);

    /// <summary>
    /// trk #185: a request budget that declares no venue limit, so it takes no weight and needs no database. Each call has
    /// its own in-memory venue deadlines, so a 429 in one test never holds another test's reads.
    /// </summary>
    public static VenueRequestBudget NoBudget(TimeProvider? time = null) =>
        new(new NoBudgetRows(), new MonitorServerState(), [], new VenueBudgetOptions(), time ?? TimeProvider.System);

    private sealed class NoBudgetRows : IVenueBudgetStore
    {
        public Task<VenueBudgetTake> TakeAsync(string venueId, double capacity, double perSecond, double charge, double need,
            double weight, double floor, DateTimeOffset now, CancellationToken ct) =>
            throw new InvalidOperationException("A venue without a declared limit takes no weight.");
    }

    /// <summary>
    /// Play execution over one database context and its shared unit of work, on the system clock, with no usable
    /// credential, the default settings and Activity read from the same journal.
    /// </summary>
    public static ExecutionServices Execution(VesselDbContext db, IVenueRegistry venues, ActivityService? activity = null)
    {
        var unit = TestUnitOfWork.For(db);
        var time = TimeProvider.System;
        return new(new PlayStore(db, unit, time), new ExecutionStore(db, unit), venues, time, unit, NoCredentials,
            new PlayExecutionOptions(), activity ?? Activity(new ActivityStore(db), new WorkspaceStore(db, unit, time), time, venues),
            new DiaryStore(db, unit));
    }

    /// <summary>A Lighter reader for <paramref name="exchange"/> (mainnet by default), with its own catalogue cache on the same clock.</summary>
    public static LighterReader Lighter(HttpClient client, TimeProvider time, IAccountCredentialReader credentials,
        LighterExchange? exchange = null, LighterCatalogueCache? cache = null, VenueRequestBudget? budget = null)
    {
        exchange ??= LighterExchange.Mainnet;
        return new(client, time, budget ?? NoBudget(time), credentials, cache ?? new LighterCatalogueCache(time, exchange.VenueId), exchange);
    }

    /// <summary>Aggregates the store's facts on every read, without a cache.</summary>
    public sealed class UncachedSummaries(IActivityStore store, IVenueRegistry venues) : IActivitySummaryReader
    {
        public async Task<ActivitySummaries> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct,
            IReadOnlySet<Guid>? accountIds = null) =>
            ActivityService.Aggregate(await store.ReadAsync(accountId, tradingMode, ct, accountIds), tradingMode, accountId, accountIds, venues);
    }

    private sealed class EmptyActivity : IActivityStore
    {
        public Task<ActivityFacts> ReadAsync(Guid? accountId, TradingMode tradingMode, CancellationToken ct, IReadOnlySet<Guid>? accountIds = null) =>
            Task.FromResult(new ActivityFacts([], [], [], new Dictionary<Guid, Guid>()));

        public Task<ActivityFacts> ReadContractAsync(Guid accountId, string contractId, CancellationToken ct) =>
            Task.FromResult(new ActivityFacts([], [], [], new Dictionary<Guid, Guid>()));

        public Task<IReadOnlyDictionary<Guid, string>> PlayTitlesAsync(IReadOnlyCollection<Guid> playIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
    }

    private sealed class MissingDiary : IDiaryStore
    {
        private static InvalidOperationException Missing() => new("Allocation requests need the diary request store.");
        public Task<T> WithRequestLockAsync<T>(Guid requestId, Func<Task<T>> action, CancellationToken ct) => throw Missing();
        public Task<DiaryRequest?> RequestAsync(Guid requestId, CancellationToken ct) => throw Missing();
        public Task<List<ManualExecution>> ManualAsync(Guid playId, CancellationToken ct) => throw Missing();
        public Task<List<ManualExecutionHistory>> ManualHistoryAsync(Guid playId, CancellationToken ct) => throw Missing();
        public Task<ActivityFacts> ActivityAsync(Guid accountId, CancellationToken ct) => throw Missing();
        public Task<List<ImportedOrder>> OrdersAsync(Guid accountId, CancellationToken ct) => throw Missing();
        public Task<List<PlayOrderLink>> LinksAsync(Guid accountId, CancellationToken ct) => throw Missing();
        public Task<List<ImportedOrder>> OrdersAsync(Guid accountId, IReadOnlyCollection<OrderKey> orders, CancellationToken ct) => throw Missing();
        public Task<List<PlayOrderLink>> LinksAsync(Guid accountId, IReadOnlyCollection<Guid> orderIds, CancellationToken ct) => throw Missing();
        public Task<IReadOnlySet<Guid>> AllocatedFillIdsAsync(IReadOnlyCollection<Guid> fillIds, CancellationToken ct) => throw Missing();
        public void Add(ManualExecution execution) => throw Missing();
        public void Add(ManualExecutionHistory history) => throw Missing();
        public void Add(DiaryRequest request) => throw Missing();
        public void Add(PlayOrderLink link) => throw Missing();
    }

    private sealed class UnavailablePaper : IPaperTradingService
    {
        private static ProblemException Unavailable() => new(503, "Paper execution is unavailable.");
        public Task ArmAsync(Play play, CancellationToken ct) => throw Unavailable();
        public Task ActivateRevisionAsync(Play play, CancellationToken ct) => throw Unavailable();
        public Task SuspendAsync(Play play, CancellationToken ct) => throw Unavailable();
        public Task SuspendAccountAsync(Guid accountId, CancellationToken ct) => throw Unavailable();
        public Task<PaperExecutionProof> GetExecutionProofAsync(Guid playId, CancellationToken ct) => throw Unavailable();
    }

    private sealed class NothingEvaluated : IMonitorEvaluator
    {
        public Task<MonitorEvaluationResult> EvaluateAsync(MonitorEvaluation observation, CancellationToken ct) =>
            Task.FromResult(new MonitorEvaluationResult(null));
        public Task<IReadOnlyList<MonitorDiscrepancyDto>> ReadAsync(Guid accountId, Guid? playId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MonitorDiscrepancyDto>>([]);
        public Task<MonitorDiscrepancyList> ReadListAsync(Guid accountId, Guid? playId, CancellationToken ct) =>
            Task.FromResult(new MonitorDiscrepancyList([], false));
        public Task SettleAsync(Account account, Guid runId, string trigger, bool interrupted, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class UnloggedRuns : IMonitorRunLog
    {
        public void Failed(MonitorLease lease, string errorType) { }
    }

    private sealed class NoImportedPositions : IReviewPositionSource
    {
        public Task<IReadOnlyList<ReviewPosition>> ReadAsync(IReadOnlySet<Guid> accountIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReviewPosition>>([]);
    }

    private sealed class UnusableCredentials : IAccountCredentialReader
    {
        public Task<string?> ReadAsync(Guid accountId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> IsUsableAsync(Account account, CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<CredentialAttempt?> ReadAttemptAsync(Guid accountId, CancellationToken cancellationToken) =>
            Task.FromResult<CredentialAttempt?>(null);
        public Task MarkRefusedAsync(Guid accountId, string attemptedRevision, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
