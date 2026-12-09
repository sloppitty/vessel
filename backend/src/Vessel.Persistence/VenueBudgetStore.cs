using Npgsql;
using NpgsqlTypes;
using Vessel.Application.Venues;

namespace Vessel.Persistence;

/// <summary>
/// trk #185: the shared per-venue token buckets. One autocommit statement per request on an independent connection, so the
/// row lock lasts only that statement and every API and worker replica spends the same bucket.
/// <para>The database's clock (<c>statement_timestamp()</c>) times every refill, so replicas whose clocks disagree still share
/// one timeline: a replica whose clock runs fast cannot move <c>refilled_at</c> ahead of the others and refill nothing for
/// them. Only a test that injects its own <see cref="TimeProvider"/> times the bucket with it instead.</para>
/// </summary>
public sealed class VenueBudgetStore(NpgsqlDataSource data, TimeProvider time) : IVenueBudgetStore
{
    // The refill's time: the database clock, or a test's injected clock. Venue deadlines are stored on the callers' clock and
    // are compared with it, as everywhere else.
    private const string At = "COALESCE(@clock, statement_timestamp())";
    // The refilled bucket before this take, from the row's last take (a clock behind it refills nothing).
    private const string Refill = $"""
        (LEAST(@capacity, b.tokens + GREATEST(0, EXTRACT(EPOCH FROM ({At} - b.refilled_at))::double precision) * @rate) - @charge)
        """;
    private const string Open = $"""
        NOT EXISTS (SELECT 1 FROM server_venue_deadlines d WHERE d.venue_id = @venue AND d.retry_after_until > @now)
        """;

    public async Task<VenueBudgetTake> TakeAsync(string venueId, double capacity, double perSecond, double charge, double need,
        double weight, double floor, DateTimeOffset now, CancellationToken ct)
    {
        // A new venue's bucket starts full. `available` keeps the tokens before the take, so the result shows whether it took.
        await using var command = data.CreateCommand($"""
            INSERT INTO server_venue_budgets AS b (venue_id, tokens, available, refilled_at)
            SELECT @venue, CASE WHEN s.ok THEN @capacity - @charge - @weight ELSE @capacity - @charge END, @capacity - @charge, {At}
            FROM (SELECT {Open} AND @capacity - @charge - @need >= @floor AS ok) s
            ON CONFLICT (venue_id) DO UPDATE SET
                available = {Refill},
                tokens = CASE WHEN {Open} AND {Refill} - @need >= @floor THEN {Refill} - @weight ELSE {Refill} END,
                refilled_at = GREATEST(b.refilled_at, {At})
            RETURNING tokens, available,
                (SELECT d.retry_after_until FROM server_venue_deadlines d WHERE d.venue_id = @venue)
            """);
        command.Parameters.AddWithValue("venue", venueId);
        command.Parameters.Add(new NpgsqlParameter<double>("capacity", NpgsqlDbType.Double) { TypedValue = capacity });
        command.Parameters.Add(new NpgsqlParameter<double>("rate", NpgsqlDbType.Double) { TypedValue = perSecond });
        command.Parameters.Add(new NpgsqlParameter<double>("charge", NpgsqlDbType.Double) { TypedValue = charge });
        command.Parameters.Add(new NpgsqlParameter<double>("need", NpgsqlDbType.Double) { TypedValue = need });
        command.Parameters.Add(new NpgsqlParameter<double>("weight", NpgsqlDbType.Double) { TypedValue = weight });
        command.Parameters.Add(new NpgsqlParameter<double>("floor", NpgsqlDbType.Double) { TypedValue = floor });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset>("now", NpgsqlDbType.TimestampTz) { TypedValue = now });
        // On the system clock (every deployment) the database's own clock times the refill.
        command.Parameters.Add(new NpgsqlParameter("clock", NpgsqlDbType.TimestampTz)
        {
            Value = ReferenceEquals(time, TimeProvider.System) ? DBNull.Value : now
        });
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) throw new InvalidOperationException("The venue budget row was not written.");
        var tokens = row.GetDouble(0);
        return new(tokens < row.GetDouble(1), tokens, row.IsDBNull(2) ? null : row.GetFieldValue<DateTimeOffset>(2));
    }
}
