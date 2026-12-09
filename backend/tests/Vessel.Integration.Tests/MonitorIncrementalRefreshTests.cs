using Microsoft.EntityFrameworkCore;
using Vessel.Application.Venues;
using Vessel.Domain.Accounts;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Workspace;

namespace Vessel.Tests;

/// <summary>
/// #184: a refresh asks the adapter for fills from the newest fill known before it minus the overlap
/// (<c>Vessel:Monitor:FillReadOverlap</c>, 10 minutes by default), and for the full newest window on a first import,
/// while a history gap is open, and right after an import recorded a new omission marker.
/// </summary>
public sealed partial class MonitorPostgresTests
{
    private static readonly TimeSpan Overlap = TimeSpan.FromMinutes(10);

    /// <summary>A venue with a time-window read: below its cap the window is read to its end, at the cap the full read replaces it.</summary>
    private sealed class WindowReader(VenueHistory venue, Clock clock) : IPerpetualVenueReader
    {
        public List<DateTimeOffset?> Starts { get; } = [];
        public List<string> Reads { get; } = [];
        public IReadOnlyList<VenueOmission> Omissions { get; set; } = [];
        public string VenueId => "hyperliquid";
        public Task<IReadOnlyList<VenueInstrument>> ReadInstrumentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<VenueInstrument>>([]);
        public Task<PerpetualVenueReadResult> ReadAsync(string source, CancellationToken ct) => throw new InvalidOperationException("The monitor passes its start.");
        public Task<PerpetualVenueReadResult> ReadAsync(Account account, DateTimeOffset? fillsFromUtc, CancellationToken ct)
        {
            Starts.Add(fillsFromUtc);
            var read = new PerpetualVenueReadResult(new(clock.Now, "synthetic", 100, 100, 0, []), [], [], "Synthetic notice",
                PositionsComplete: true) { Omissions = Omissions };
            var window = fillsFromUtc is { } from ? venue.Fills.Where(f => f.OccurredAtUtc >= from).ToArray() : null;
            if (window is null || window.Length >= venue.Cap)
            {
                Reads.Add("full");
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
    public async Task A_newly_recorded_omission_makes_the_next_read_full_once()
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
        await Refresh();
        // This read leaves out a row on a market Vessel does not recognize; its marker is new.
        reader.Omissions = [new("777", ExecutionOmission.UnrecognizedMarket, "unrecognized market", null, "NEW", null, start.AddMinutes(15))];
        await Refresh();
        // The next read is the full window, which sees the row again but records nothing new; then windows resume.
        await Refresh();
        reader.Omissions = [];
        await Refresh();

        var boundary = start.AddMinutes(-30) - Overlap;
        Assert.Equal([null, boundary, boundary, null, boundary], reader.Starts);
        db.ChangeTracker.Clear();
        Assert.Single(await db.ExecutionOmissions.AsNoTracking().ToListAsync());
        Assert.Equal(1, await db.Fills.CountAsync());
    }
}
