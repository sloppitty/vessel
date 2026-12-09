using Microsoft.EntityFrameworkCore;
using Vessel.Application.Plays.Execution;
using Vessel.Application.Risk;
using Vessel.Domain.Common;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Plays;
using Vessel.Domain.Risk;

namespace Vessel.Persistence;

public sealed class RiskStore(VesselDbContext db, UnitOfWork unitOfWork) : IOpenRiskStore
{
    private static readonly PlayStatus[] Active = [PlayStatus.Planned, PlayStatus.Paused, PlayStatus.Open, PlayStatus.Unresolved];

    public async Task<List<OpenRiskFacts>> ActivePlaysAsync(IReadOnlyCollection<Guid>? playIds, CancellationToken ct)
    {
        // Named Plays (the editor's preview) are read whatever their status or account state, so their executions always
        // count; only the aggregate keeps to active Plays on enabled accounts.
        var query = playIds is not null
            ? db.Plays.Where(p => p.TradingMode == TradingMode.Real && playIds.Contains(p.Id))
            : db.Plays.Where(p => p.TradingMode == TradingMode.Real && Active.Contains(p.Status) &&
                db.Accounts.Any(a => a.Id == p.AccountId && a.IsEnabled && a.TradingMode == TradingMode.Real));
        var plays = await query.AsNoTracking().ToListAsync(ct);
        if (plays.Count == 0) return [];
        var ids = plays.Select(p => p.Id).ToList();
        var ledgers = PlayLedgerBuilder.Build(ids, await PlayLedgerReader.ReadAsync(db, ids, ct));
        var manual = (await db.ManualExecutions.Where(r => ids.Contains(r.PlayId)).AsNoTracking().ToListAsync(ct)).ToLookup(r => r.PlayId);
        var coverage = (await db.Set<MonitorCoverage>().Where(c => ids.Contains(c.PlayId)).AsNoTracking().ToListAsync(ct)).ToDictionary(c => c.PlayId);
        return plays.Select(play => manual[play.Id].Any() ? OpenRiskLedger.Manual(play, manual[play.Id])
            : OpenRiskLedger.Linked(play, ledgers[play.Id], coverage.GetValueOrDefault(play.Id))).ToList();
    }

    public Task<Play?> PlayAsync(Guid id, CancellationToken ct) => db.Plays.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);

    public Task<RiskSettings?> SettingsAsync(CancellationToken ct) => db.RiskSettings.SingleOrDefaultAsync(ct);

    public async Task<RiskSettings> SettingsForUpdateAsync(RiskSettings initial, CancellationToken ct)
    {
        unitOfWork.RequireActive();
        if (initial.OwnerId != db.CurrentOwnerId) throw new InvalidOperationException("Risk settings belong to the current owner.");
        // A concurrent first write waits on the conflicting insert, then both read and lock the one committed row.
        await db.Database.ExecuteSqlInterpolatedAsync($@"INSERT INTO risk_settings(""OwnerId"", ""OpenRiskLimitPercent"", ""UpdatedAtUtc"")
            VALUES({initial.OwnerId}, {initial.OpenRiskLimitPercent}, {initial.UpdatedAtUtc}) ON CONFLICT DO NOTHING", ct);
        return await db.RiskSettings.FromSqlInterpolated(
            $@"SELECT * FROM risk_settings WHERE ""OwnerId"" = {db.CurrentOwnerId} FOR UPDATE").SingleAsync(ct);
    }

    public Task SaveAsync(CancellationToken ct) => unitOfWork.SaveChangesAsync(ct);
}
