using Microsoft.EntityFrameworkCore;
using Vessel.Application.Monitoring;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>
/// #184: a refresh asks the adapter for fills from the newest fill known before it minus the overlap
/// (<c>Vessel:Monitor:FillReadOverlap</c>, 10 minutes by default), and for the full newest window on a first import,
/// while a history gap is open, and while a recent omission marker may still be imported. A window read that does not
/// return the newest stored fill again is replaced by the full read in the same run.
/// </summary>
public sealed partial class MonitorPostgresTests
{
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(10);

    /// <summary>How a misbehaving venue answers a window read.</summary>
    private enum WindowFault { None, Empty, LaterThanStart }

    /// <summary>
    /// A venue with a time-window read: below its cap the window is read to its end, at the cap the full read replaces it.
    /// <see cref="Fault"/> makes it answer a window as a venue misreading its start would: nothing, or only rows well after it.
    /// </summary>
    private sealed class WindowReader(VenueHistory venue, Clock clock) : IPerpetualVenueReader
    {
        public List<DateTimeOffset?> Starts { get; } = [];
        public List<string> Reads { get; } = [];
        public IReadOnlyList<VenueOmission> Omissions { get; set; } = [];
        public WindowFault Fault { get; set; }
        /// <summary>Thrown by a full read that replaces a window read, e.g. Vessel's budget refusing it.</summary>
        public Exception? ReplacementFailure { get; set; }
        public string VenueId => "hyperliquid";
        public Task<IReadOnlyList<VenueInstrument>> ReadInstrumentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<VenueInstrument>>([]);
        public Task<PerpetualVenueReadResult> ReadAsync(string source, CancellationToken ct) => throw new InvalidOperationException("The monitor passes its start.");
        public Task<PerpetualVenueReadResult> ReadAsync(Account account, DateTimeOffset? fillsFromUtc, CancellationToken ct)
        {
            Starts.Add(fillsFromUtc);
            var read = new PerpetualVenueReadResult(new(clock.Now, "synthetic", 100, 100, 0, []), [], [], "Synthetic notice",
                PositionsComplete: true) { Omissions = Omissions };
            var window = fillsFromUtc is { } from ? Fault switch
            {
                WindowFault.Empty => [],
                WindowFault.LaterThanStart => venue.Fills.Where(f => f.OccurredAtUtc >= from + TimeSpan.FromMinutes(30)).ToArray(),
                _ => venue.Fills.Where(f => f.OccurredAtUtc >= from).ToArray()
            } : null;
            if (window is null || window.Length >= venue.Cap)
            {
                Reads.Add("full");
                if (fillsFromUtc is null && Reads.Count > 1 && Reads[^2] == "window" && ReplacementFailure is { } failure)
                    return Task.FromException<PerpetualVenueReadResult>(failure);
                return Task.FromResult(venue.Shape(read, clock.Now));
            }
            Reads.Add("window");
            return Task.FromResult(read with
            {
                Fills = window, FillHistoryTruncated = false,
                OldestRawFillAtUtc = window.Length == 0 ? null : window.Min(f => f.OccurredAtUtc)
            });
        }
    }

    [PostgresFact]
    public async Task Refreshes_read_from_the_newest_stored_fill_minus_the_overlap_and_dedupe_the_overlap()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory { Cap = 50 };
        foreach (var minutes in new[] { 60, 30, 5 }) venue.Add("BTC", start.AddMinutes(-minutes));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        async Task Refresh(TimeSpan after)
        {
            clock.Now += after;
            await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        }

        // First import: no stored fill, so the full newest window, as before.
        await Refresh(TimeSpan.Zero);
        // Idle: the window from the newest stored fill minus the overlap re-reads that fill, which is not stored twice.
        await Refresh(TimeSpan.FromMinutes(10));
        // One new fill: the window still starts at the stored boundary, then at the new fill.
        venue.Add("BTC", start.AddMinutes(12));
        await Refresh(TimeSpan.FromMinutes(10));
        await Refresh(TimeSpan.FromMinutes(10));

        Assert.Equal([null, start.AddMinutes(-5) - Overlap, start.AddMinutes(-5) - Overlap, start.AddMinutes(12) - Overlap], reader.Starts);
        Assert.Equal(["full", "window", "window", "window"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Equal(4, await db.Fills.CountAsync());
        Assert.Equal(4, await db.Fills.Select(f => f.SourceFillId).Distinct().CountAsync());
        var row = await MonitorRowAsync(db);
        Assert.False(row.HasHistoryGap);
        Assert.Equal(start.AddMinutes(12), row.NewestFillAtUtc);
        Assert.Empty(await db.Set<AccountHistoryGap>().AsNoTracking().ToListAsync());
        // Every window joins what was known before it: continuous coverage, no gap span.
        var coverage = await db.Set<FillCoverageRecord>().AsNoTracking().ToListAsync();
        Assert.NotEmpty(coverage);
        Assert.All(coverage, record => Assert.Null(record.GapFromUtc));
    }

    [PostgresFact]
    public async Task A_window_past_the_page_bound_falls_back_to_the_full_read_and_its_gap_keeps_later_reads_full()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory { Cap = 50 };
        venue.Add("BTC", start.AddMinutes(-1));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);

        // Ten days and 60 fills later the window holds more than the bound: the full latest-50 read, capped past the
        // stored boundary, records the gap exactly as a read without a start would.
        for (var i = 0; i < 60; i++) venue.Add("BTC", start.AddDays(9).AddMinutes(i));
        clock.Now = start.AddDays(10);
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        Assert.True((await MonitorRowAsync(db)).HasHistoryGap);

        // While the gap is open the monitor asks for the full window itself.
        clock.Now += TimeSpan.FromMinutes(10);
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        Assert.Equal([null, start.AddMinutes(-1) - Overlap, null], reader.Starts);
        Assert.Equal(["full", "full", "full"], reader.Reads);
        var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == id);
        Assert.StartsWith("Synthetic notice", account.HistoryNotice);
    }

    [PostgresFact]
    public Task An_empty_window_is_replaced_by_the_full_read() => UnanchoredWindowAsync(WindowFault.Empty);

    [PostgresFact]
    public Task A_window_without_the_newest_stored_fill_is_replaced_by_the_full_read() => UnanchoredWindowAsync(WindowFault.LaterThanStart);

    private static async Task UnanchoredWindowAsync(WindowFault fault)
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory();
        venue.Add("BTC", start.AddMinutes(-30));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);

        // The venue misreads the start: nothing comes back, or only a fill well after it. The run reads the full window
        // again and imports both new fills instead of recording coverage from the boundary.
        venue.Add("BTC", start.AddMinutes(5));
        venue.Add("BTC", start.AddMinutes(25));
        reader.Fault = fault;
        clock.Now += TimeSpan.FromMinutes(30);
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);

        Assert.Equal([null, start.AddMinutes(-30) - Overlap, null], reader.Starts);
        Assert.Equal(["full", "window", "full"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Equal(3, await db.Fills.CountAsync());
        var row = await MonitorRowAsync(db);
        Assert.False(row.HasHistoryGap);
        Assert.Equal(start.AddMinutes(25), row.NewestFillAtUtc);
    }

    /// <summary>
    /// trk #210 review: the shared budget refusing the full read that replaces an unanchored window read leaves nothing
    /// imported from the window. The Refresh is answered "venue busy" without a sync failure, and its retry imports the fills.
    /// </summary>
    [PostgresFact]
    public async Task A_budget_refusal_of_the_read_replacing_an_unanchored_window_imports_nothing_and_answers_venue_busy()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory();
        venue.Add("BTC", start.AddMinutes(-30));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);

        venue.Add("BTC", start.AddMinutes(5));
        venue.Add("BTC", start.AddMinutes(25));
        reader.Fault = WindowFault.LaterThanStart;
        reader.ReplacementFailure = new VenueRateLimitException(start.AddMinutes(30).AddSeconds(15)) { SharedBudget = true };
        clock.Now += TimeSpan.FromMinutes(30);
        var busy = await Assert.ThrowsAsync<MonitorAdmissionException>(() => MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock));
        Assert.Equal((true, 15), (busy.VenueBusy, busy.RetryAfter));
        Assert.Equal(["full", "window", "full"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Equal(1, await db.Fills.CountAsync());
        var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.Id == id);
        Assert.NotEqual("error", account.SyncStatus);
        Assert.Null(account.LastSyncError);
        Assert.Equal(start.AddMinutes(-30), (await MonitorRowAsync(db)).NewestFillAtUtc);

        reader.ReplacementFailure = null;
        clock.Now += TimeSpan.FromSeconds(15);
        await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        Assert.Equal(["full", "window", "full", "window", "full"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Equal(3, await db.Fills.CountAsync());
        Assert.False((await MonitorRowAsync(db)).HasHistoryGap);
    }

    [PostgresFact]
    public async Task A_transiently_omitted_row_keeps_reads_full_until_a_later_read_imports_it()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory();
        venue.Add("BTC", start.AddMinutes(-30));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        async Task Refresh()
        {
            clock.Now += TimeSpan.FromMinutes(10);
            await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        }

        await Refresh();
        // The venue reports a trade without its realized P&L: the read leaves it out and records a marker.
        reader.Omissions = [new("777", ExecutionOmission.MissingPnl, "no reported realized P&L", "BTC", null, "order-777", start.AddMinutes(15))];
        await Refresh();
        // The venue has not fixed it yet: the full window reads it again.
        await Refresh();
        // The venue now reports the P&L: the full read imports the row, which resolves the marker; windows resume.
        reader.Omissions = [];
        venue.Add("BTC", start.AddMinutes(15), id: "777", order: "order-777");
        await Refresh();
        await Refresh();

        var boundary = start.AddMinutes(-30) - Overlap;
        Assert.Equal([null, boundary, null, null, start.AddMinutes(15) - Overlap], reader.Starts);
        Assert.Equal(["full", "window", "full", "full", "window"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Contains("777", await db.Fills.Select(f => f.SourceFillId).ToListAsync());
        Assert.Single(await db.ExecutionOmissions.AsNoTracking().ToListAsync());
        Assert.False((await MonitorRowAsync(db)).HasHistoryGap);
    }

    [PostgresFact]
    public async Task Markers_past_the_reread_period_or_venue_forced_do_not_keep_reads_full()
    {
        await using var database = await CoreDatabase.CreateAsync();
        var owner = Guid.NewGuid(); var id = (await AccountsAsync(database, owner, 1)).Single();
        var start = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new Clock(start);
        await using var db = database.Context(owner);
        await SeedPlannedAsync(db, clock.Now);
        var venue = new VenueHistory();
        venue.Add("BTC", start.AddMinutes(-30));
        var reader = new WindowReader(venue, clock);
        var venues = TestVenues.With(reader, new Orders());
        async Task Refresh(TimeSpan after)
        {
            clock.Now += after;
            await MonitorTestPaths.RefreshAsync(db, owner, venues, id, time: clock);
        }

        await Refresh(TimeSpan.FromMinutes(10));
        // A row on a market Vessel does not recognize stays omitted on every read.
        reader.Omissions = [new("777", ExecutionOmission.UnrecognizedMarket, "unrecognized market", null, "NEW", null, start.AddMinutes(15))];
        await Refresh(TimeSpan.FromMinutes(10));
        await Refresh(TimeSpan.FromMinutes(10));
        // Three days after it was first recorded (the default period) the marker no longer keeps the read full.
        await Refresh(new MonitorOptions().OmissionRereadPeriod);
        // A venue-forced marker never does: a liquidation never becomes a fill.
        reader.Omissions = [new("888", ExecutionOmission.Forced, "liquidation", "BTC", null, null, clock.Now.AddMinutes(-1))];
        await Refresh(TimeSpan.FromMinutes(10));
        await Refresh(TimeSpan.FromMinutes(10));

        var boundary = start.AddMinutes(-30) - Overlap;
        Assert.Equal([null, boundary, null, boundary, boundary, boundary], reader.Starts);
        Assert.Equal(["full", "window", "full", "window", "window", "window"], reader.Reads);
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ExecutionOmissions.CountAsync());
        Assert.Equal(1, await db.Fills.CountAsync());
    }
}
