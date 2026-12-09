using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Vessel.Application.MarketData;
using Vessel.Application.Common;
using Vessel.Application.Monitoring;
using Vessel.Application.Ownership;
using Vessel.Application.Paper;
using Vessel.Application.Venues;
using Vessel.Domain.Numerics;
using Vessel.Persistence;

namespace Vessel.Worker;

public sealed class PaperWorkerOptions
{
    public const string Section = "Vessel:Paper";
    public int SchedulerTickSeconds { get; set; } = 30;
    public int MaxCandlesPerRead { get; set; } = 1440;
    public int MaxPlaysPerTick { get; set; } = 200;
    public string HeartbeatFile { get; set; } = "/tmp/vessel-paper-heartbeat";
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>The same server-wide read ceiling as real monitoring, never a separate paper budget.</summary>
    public int VenueReadConcurrency { get; private set; } = 4;

    public void Validate()
    {
        if (SchedulerTickSeconds is < 5 or > 300 || MaxCandlesPerRead is < 1 or > 4000 ||
            MaxPlaysPerTick is < 1 or > 1000 || VenueReadConcurrency is < 1 or > 64 || string.IsNullOrWhiteSpace(HeartbeatFile) ||
            HeartbeatTimeout < TimeSpan.FromSeconds(SchedulerTickSeconds * 2) || HeartbeatTimeout > TimeSpan.FromMinutes(15))
            throw new InvalidOperationException("Paper worker scheduling or heartbeat options are outside the supported bounds.");
    }

    public static PaperWorkerOptions From(IConfiguration config)
    {
        var value = new PaperWorkerOptions();
        config.GetSection(Section).Bind(value);
        value.VenueReadConcurrency = config.GetValue<int?>("Vessel:Monitor:VenueReadConcurrency") ?? 4;
        value.Validate();
        return value;
    }
}

/// <summary>
/// A broker-free, opt-in worker in the existing binary. Public candles are shared per instrument; decisions and
/// ledger/checkpoint/lifecycle mutations use owner scopes and the same account transaction as owner commands.
/// </summary>
/// <remarks>The tick's lock session holds its connection while it borrows journal and directory connections, so it is a
/// dedicated, unpooled one (<see cref="DatabasePools"/>): it can never wait for a pool it is holding.</remarks>
public sealed class PaperScheduler(IOwnerScopeFactory scopes, IJournalOwnerDirectory owners,
    [FromKeyedServices(DatabasePools.Dedicated)] NpgsqlDataSource data,
    IServerStateStore server, PaperWorkerOptions options, TimeProvider time, ILogger<PaperScheduler> logger,
    WorkerProgress progress) : BackgroundService
{
    private Guid? afterOwner;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
                await WriteHeartbeatAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                logger.LogWarning("Paper scheduling failed with {ErrorType}; no healthy heartbeat was written.", e.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(options.SchedulerTickSeconds), time, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await using var connection = await data.OpenConnectionAsync(ct);
        // Verify explicit migration even when the owner directory has no active owners.
        await using (var schema = new NpgsqlCommand("SELECT 1 FROM paper_settings LIMIT 0", connection))
            await schema.ExecuteScalarAsync(ct);
        // ponytail: one bounded paper scan per server, rather than a lease renewal protocol. Account locks still
        // fence every write; replace this with sharded scan leases only if one scan becomes a throughput limit.
        await using var claim = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended('vessel-paper-scheduler',0))", connection);
        if (await claim.ExecuteScalarAsync(ct) is not true) return;
        try
        {
            var now = time.GetUtcNow();
            var settledThrough = PaperTradingService.SettledThrough(now);
            var accounts = new List<PaperAccountCandidate>();
            var seen = new HashSet<(Guid Owner, Guid Account)>();
            var playBudget = 0;
            // The budget is soft between accounts. Keyset reads expand EVERY sibling of an admitted account;
            // neither the discovery page nor this tick's remaining budget can split a shared capital timeline.
            var page = await owners.ActiveOwnersAsync(afterOwner, 100, ct);
            if (page.Count == 0)
            {
                afterOwner = null;
                page = await owners.ActiveOwnersAsync(null, 100, ct);
            }
            foreach (var owner in page)
            {
                afterOwner = owner;
                if (await owners.StatusAsync(owner, ct) != JournalOwnerStatus.Active) continue;
                await using var scope = scopes.Create(owner);
                var candidates = await scope.Services.GetRequiredService<IPaperStore>()
                    .DueAsync(now, Math.Max(1, options.MaxPlaysPerTick - playBudget), ct);
                foreach (var candidate in candidates)
                {
                    if (!seen.Add((owner, candidate.AccountId))) continue;
                    try
                    {
                        var account = await scope.Services.GetRequiredService<PaperTradingService>().PrepareAccountAsync(candidate.AccountId, ct);
                        if (account.Plays.Count == 0) continue;
                        accounts.Add(account);
                        playBudget += account.Plays.Count;
                    }
                    catch (Exception error) when (AccountDataFailure(error))
                    {
                        // A malformed account must not prevent other owners' work; shared database failures still escape.
                        logger.LogWarning("Paper account preparation failed with {ErrorType}; other accounts remain eligible.", error.GetType().Name);
                        playBudget++;
                    }
                    if (playBudget >= options.MaxPlaysPerTick) break;
                }
                if (playBudget >= options.MaxPlaysPerTick) break;
            }
            // Each account reads its own venue's public candles, under that venue's backoff and read budget. Venues are
            // independent: one in backoff or at capacity never holds another's accounts, and none share candle reads.
            var misconfigured = new List<string>();
            foreach (var venue in accounts.GroupBy(a => a.VenueId, StringComparer.Ordinal))
                await EvaluateVenueAsync(connection, venue.Key, venue.ToList(), now, settledThrough, misconfigured, ct);
            // A venue without its reader or capability is a server configuration fault, not an account one: the other
            // venues still ran, but health must fail (no heartbeat) so operators and the watchdog see it.
            if (misconfigured.Count > 0)
                throw new InvalidOperationException("Paper venues without a public candle reader with paper execution: " +
                    string.Join(", ", misconfigured) + ".");
        }
        finally
        {
            // Explicit unlock before returning the physical connection to the pool, including cancellation.
            await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended('vessel-paper-scheduler',0))", connection);
            await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    private async Task EvaluateVenueAsync(NpgsqlConnection connection, string venueId, IReadOnlyList<PaperAccountCandidate> accounts,
        DateTimeOffset now, DateTimeOffset settledThrough, List<string> misconfigured, CancellationToken ct)
    {
        if (await server.VenueRetryAtAsync(venueId, ct) is { } retry && retry > now) return;
        // A failed account must not pin other owners to its oldest batch. Share only the same bounded
        // request, including failures, and fetch every needed symbol before entering an account transaction.
        var cache = new Dictionary<(string Contract, DateTimeOffset From, DateTimeOffset Through),
            (IReadOnlyList<PaperCandle>? Candles, Exception? Failure)>();
        foreach (var account in accounts)
        {
            if (await owners.StatusAsync(account.OwnerId, ct) != JournalOwnerStatus.Active) continue;
            var from = account.Plays.Min(p => p.FromUtc);
            var through = new[] { settledThrough, from.AddMinutes(options.MaxCandlesPerRead) }.Min();
            if (through <= from) continue;
            var shared = new Dictionary<string, IReadOnlyList<PaperCandle>>(StringComparer.Ordinal);
            var failed = false;
            var deterministic = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in account.Plays.Where(p => p.FromUtc < through).GroupBy(p => p.ContractId, StringComparer.Ordinal))
            {
                var key = (Contract: group.Key, From: group.Min(p => p.FromUtc), Through: through);
                if (!cache.TryGetValue(key, out var window))
                {
                    await using var readScope = scopes.Create(account.OwnerId);
                    var registry = readScope.Services.GetRequiredService<IVenueRegistry>();
                    // Creation and arming check the capability; a venue that has since lost it, or its reader, is skipped
                    // with its checkpoints retained, so it cannot hold the other venues' accounts. The tick still fails.
                    if (registry.Descriptor(venueId)?.Capabilities.PaperExecution != true || registry.Candles(venueId) is not { } reader)
                    {
                        logger.LogWarning("Paper venue {VenueId} has no public candle reader with paper execution; its accounts were skipped.", venueId);
                        misconfigured.Add(venueId);
                        return;
                    }
                    try
                    {
                        var raw = await ReadWithinVenueCapacityAsync(connection, reader, venueId, key.Contract, key.From, through, ct);
                        if (raw is null) return;
                        if (raw.Count > options.MaxCandlesPerRead + 1)
                            throw new FormatException("Paper candle read exceeded its bound.");
                        window = (raw.Where(x => x.OpenTime >= key.From.ToUnixTimeMilliseconds() &&
                                x.OpenTime < through.ToUnixTimeMilliseconds())
                            .Select(ParseCandle).OrderBy(x => x.OpenAtUtc).ToArray(), null);
                    }
                    catch (VenueRateLimitException limited) when (limited.SharedBudget)
                    {
                        // trk #185: the venue's shared request budget, above the monitor's reserve, is spent. Nothing was read
                        // and nothing failed: this venue's accounts keep their checkpoints until a later tick.
                        return;
                    }
                    catch (Exception error) when (error is VenueReadException or HttpRequestException or FormatException or OverflowException ||
                        error is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        window = (null, error);
                        // Only a genuine venue rate limit changes that venue's server-wide deadline.
                        if (error is VenueRateLimitException limited)
                            await server.DeferVenueAsync(venueId, limited.RetryAtUtc, now, ct);
                        logger.LogWarning("Paper public candle read failed with {ErrorType}; account checkpoints were retained.", error.GetType().Name);
                    }
                    cache.Add(key, window);
                    // A tick reads one bounded window after another (each within the 20-second venue read deadline):
                    // a finished read, failed or not, is progress for the stale-worker watchdog, not for health.
                    progress.Advance("paper");
                }
                if (window.Candles is { } candles) shared.Add(key.Contract, candles);
                else
                {
                    failed = true;
                    if (window.Failure is FormatException or OverflowException or VenueReadException { IsDeterministicSourceFailure: true })
                        deterministic.Add(key.Contract);
                }
                if (window.Failure is VenueRateLimitException) break;
            }
            if (failed)
            {
                await RecordAccountFailureAsync(account, readFailure: true, ct, deterministic);
                if (await server.VenueRetryAtAsync(venueId, ct) is { } deadline && deadline > now) return;
                continue;
            }
            try
            {
                await using var scope = scopes.Create(account.OwnerId);
                await scope.Services.GetRequiredService<PaperTradingService>().EvaluateAccountAsync(account, shared, through, ct);
            }
            catch (Exception error) when (AccountDataFailure(error))
            {
                logger.LogWarning("Paper account evaluation failed with {ErrorType}; other accounts remain eligible.", error.GetType().Name);
                // The failed unit was rolled back. A fresh scope records retry health without reusing tracked mutations.
                await RecordAccountFailureAsync(account, readFailure: false, ct);
            }
        }
    }

    private static bool AccountDataFailure(Exception error) =>
        error is ArithmeticException or FormatException or JsonException or ProblemException;

    private async Task RecordAccountFailureAsync(PaperAccountCandidate account, bool readFailure, CancellationToken ct,
        IReadOnlySet<string>? deterministic = null)
    {
        try
        {
            await using var retry = scopes.Create(account.OwnerId);
            var service = retry.Services.GetRequiredService<PaperTradingService>();
            if (readFailure) await service.RecordAccountReadFailureAsync(account, ct, deterministic);
            else await service.RecordAccountEvaluationFailureAsync(account, ct);
        }
        catch (Exception error) when (AccountDataFailure(error))
        {
            logger.LogWarning("Paper account retry state could not be recorded ({ErrorType}); other accounts remain eligible.", error.GetType().Name);
        }
    }

    private async Task<IReadOnlyList<VenueCandle>?> ReadWithinVenueCapacityAsync(NpgsqlConnection connection, ICandleReader reader,
        string venueId, string contractId, DateTimeOffset from, DateTimeOffset through, CancellationToken ct)
    {
        // The same keys as monitor admission (MonitorStore.ReadCapacityAsync), scoped to this account's venue.
        var budgetKey = "vessel-venue-budget:" + venueId;
        var paperKey = "vessel-venue-paper-read:" + venueId;
        // Monitor admission takes the venue budget key until its lease commits; count running leases under it. The
        // read itself holds only the paper read key, which admission counts as one used slot instead of waiting for it,
        // so no row lock ever waits on this venue call.
        await using var claim = TryLockKey(connection, budgetKey);
        if (await claim.ExecuteScalarAsync(ct) is not true) return null;
        var reading = false;
        try
        {
            try
            {
                await using var capacity = new NpgsqlCommand("""
                    SELECT COUNT(*) FROM monitor_accounts m JOIN accounts a
                      ON a."Id"=m."AccountId" AND a."OwnerId"=m."OwnerId"
                    WHERE a."VenueId"=@venue AND a."TradingMode"='real'
                      AND m."ManualState"='running' AND m."LeaseUntilUtc">@now
                    """, connection);
                capacity.Parameters.AddWithValue("venue", venueId);
                capacity.Parameters.AddWithValue("now", time.GetUtcNow());
                if ((long)(await capacity.ExecuteScalarAsync(ct))! >= options.VenueReadConcurrency) return null;
                await using var read = TryLockKey(connection, paperKey);
                if (await read.ExecuteScalarAsync(ct) is not true) return null;
                reading = true;
            }
            finally
            {
                await using var release = UnlockKey(connection, budgetKey);
                await release.ExecuteScalarAsync(CancellationToken.None);
            }
            return await reader.ReadCandlesAsync(contractId, "1m", from.ToUnixTimeMilliseconds(), through.ToUnixTimeMilliseconds() - 1, ct);
        }
        finally
        {
            if (reading)
            {
                await using var release = UnlockKey(connection, paperKey);
                await release.ExecuteScalarAsync(CancellationToken.None);
            }
        }
    }

    private static NpgsqlCommand TryLockKey(NpgsqlConnection connection, string key) =>
        new("SELECT pg_try_advisory_lock(hashtextextended(@key,0))", connection) { Parameters = { new NpgsqlParameter("key", key) } };

    private static NpgsqlCommand UnlockKey(NpgsqlConnection connection, string key) =>
        new("SELECT pg_advisory_unlock(hashtextextended(@key,0))", connection) { Parameters = { new NpgsqlParameter("key", key) } };

    public static PaperCandle ParseCandle(VenueCandle candle)
    {
        var open = DateTimeOffset.FromUnixTimeMilliseconds(candle.OpenTime);
        var close = open.AddMinutes(1);
        // Venues report the inclusive millisecond end (Hyperliquid) or the exclusive boundary; accept those, nothing else.
        if (candle.CloseTime != close.ToUnixTimeMilliseconds() - 1 && candle.CloseTime != close.ToUnixTimeMilliseconds())
            throw new FormatException("A closed one-minute candle is required.");
        if (candle.Trades is not { } trades || trades < 0)
            throw new FormatException("An explicit trade count is required.");
        // Exact venue text only: a value a decimal cannot hold exactly is unusable source data, never rounded.
        static decimal Number(string text) => !text.StartsWith('-') && ExactDecimal.TryParseVenue(text, out var value)
            ? value : throw new FormatException("A candle value is not an exact nonnegative decimal.");
        var result = new PaperCandle(open, close, Number(candle.Open), Number(candle.High), Number(candle.Low), Number(candle.Close), trades);
        if (trades == 0 && (result.Open != result.High || result.Open != result.Low ||
            result.Open != result.Close || Number(candle.Volume) != 0))
            throw new FormatException("A reported no-trade candle must have flat carried prices and zero volume.");
        return result;
    }

    private async Task WriteHeartbeatAsync(CancellationToken ct)
    {
        // Paper keeps its last heartbeat on a failed write; it goes stale on its own.
        await HeartbeatFile.WriteAsync(options.HeartbeatFile, time.GetUtcNow(), options.HeartbeatTimeout, ct);
        progress.Advance("paper");
    }
}
