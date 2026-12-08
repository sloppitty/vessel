using Npgsql;

namespace Vessel.Persistence.Notifications;

/// <summary>
/// Reviewed system store: only deployment health, never journal data or an owner's transaction.
/// Monitor and notification health use separate tables; only the notifications module writes this one.
/// </summary>
public sealed class NotificationWorkerState(NpgsqlDataSource data)
{
    public async Task<DateTimeOffset?> HeartbeatAsync(CancellationToken ct)
    {
        await using var command = data.CreateCommand("SELECT max(seen_at) FROM server_notification_heartbeats");
        return await command.ExecuteScalarAsync(ct) is DateTime seen ? new DateTimeOffset(seen) : null;
    }

    public async Task RecordAsync(string deployment, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = data.CreateCommand("""
            INSERT INTO server_notification_heartbeats (deployment, seen_at) VALUES (@deployment, @now)
            ON CONFLICT (deployment) DO UPDATE SET seen_at = GREATEST(server_notification_heartbeats.seen_at, EXCLUDED.seen_at)
            """);
        command.Parameters.AddWithValue("deployment", deployment);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(ct);
    }
}
