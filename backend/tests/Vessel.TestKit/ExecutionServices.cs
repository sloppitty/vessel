using Vessel.Application.Activity;
using Vessel.Application.Credentials;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Application.Plays;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;

namespace Vessel.Tests;

/// <summary>
/// The four Play execution services built over one set of collaborators, as the host's scope composes them, so a test drives
/// reads, owner link commands, allocations and the monitor import through one handle. Test-only: each method forwards to
/// the production service that owns it.
/// </summary>
public sealed class ExecutionServices(IPlayStore plays, IPlayExecutionStore store, IVenueRegistry venues, TimeProvider time,
    IUnitOfWork unitOfWork, IAccountCredentialReader credentials, PlayExecutionOptions executionOptions, ActivityService activity,
    IDiaryStore diary) : IMonitorImporter
{
    public PlayExecutionQueries Queries { get; } = new(plays, store, venues, time, credentials, executionOptions, activity);
    public ExecutionReconciler Reconciler { get; } = new(plays, store, venues, time);
    public PlayLinkCommands Links => new(plays, store, time, unitOfWork, Queries);
    public FillAllocationService Allocations => new(plays, store, time, unitOfWork, diary, Queries);

    public Task<PlayExecutionDto> GetAsync(Guid playId, CancellationToken ct) => Queries.GetAsync(playId, ct);
    public Task<SharedFillsPageDto> SharedFillsAsync(Guid playId, int offset, CancellationToken ct) => Queries.SharedFillsAsync(playId, offset, ct);
    public Task<IReadOnlyList<LinkRecordDto>> LinkRecordAsync(Guid playId, CancellationToken ct) => Queries.LinkRecordAsync(playId, ct);

    public Task<PlayExecutionDto> LinkAsync(Guid playId, LinkOrderRequest request, CancellationToken ct) => Links.LinkAsync(playId, request, ct);
    public Task<PlayExecutionDto> RejectOrderAsync(Guid playId, RejectOrderRequest request, CancellationToken ct) =>
        Links.RejectOrderAsync(playId, request, ct);
    public Task<PlayExecutionDto> UnlinkAsync(Guid playId, Guid linkId, CancellationToken ct) => Links.UnlinkAsync(playId, linkId, ct);
    public Task<PlayDto> RebindAsync(Guid playId, Guid linkId, RebindLevelRequest request, CancellationToken ct) =>
        Links.RebindAsync(playId, linkId, request, ct);
    public Task<PlayDto> DeclareUnresolvedAsync(Guid playId, DeclareUnresolvedRequest request, CancellationToken ct) =>
        Links.DeclareUnresolvedAsync(playId, request, ct);
    public Task<PlayDto> ReturnToOpenAsync(Guid playId, ReturnToOpenRequest request, CancellationToken ct) =>
        Links.ReturnToOpenAsync(playId, request, ct);

    public Task<PlayExecutionDto> AllocateAsync(Guid playId, AllocateFillRequest request, CancellationToken ct) =>
        Allocations.AllocateAsync(playId, request, ct);

    public Task RetainAsync(Account account, VenueOrderReadResult orders, CancellationToken ct) => Reconciler.RetainAsync(account, orders, ct);
    public Task ReconcileImportedAsync(Account account, VenueOrderReadResult orders, IReadOnlyList<VenueInstrument> instruments,
        CancellationToken ct) => Reconciler.ReconcileImportedAsync(account, orders, instruments, ct);
    Task IMonitorImporter.ReconcileAsync(Account account, VenueOrderReadResult orders, IReadOnlyList<VenueInstrument> instruments,
        CancellationToken ct) => Reconciler.ReconcileImportedAsync(account, orders, instruments, ct);
}
