using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Vessel.Persistence.Notifications;
using Xunit.Abstractions;

namespace Vessel.Tests;

/// <summary>
/// Issue #178: events carry their run id in a typed, indexed <c>run_id</c> column. The migration backfills it from the
/// retained payloads (canonical UUIDs only) and replaces the text expression index; run grouping reads a page of a run
/// in sequence order from the new index without sorting the run.
/// </summary>
public sealed class EventRunIdPostgresTests(ITestOutputHelper output)
{
    private const string Previous = "20261208194631_NullableOrderSizes";
    private const string Index = "ix_events_run_sequence";
    private sealed record Row(Guid Owner, long Sequence, Guid? RunId);

    [PostgresFact]
    public async Task Migration_backfills_valid_run_ids_leaves_others_null_and_reverses()
    {
        await using var database = await CoreDatabase.CreateAsync(Previous);
        var (owner, stranger, account, run) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.CreateVersion7());
        var payloads = new[]
        {
            $$"""{"runId":"{{run}}"}""",
            $$"""{"runId":"{{run.ToString().ToUpperInvariant()}}"}""",
            """{"runId":"not-a-uuid"}""",
            """{"type":"no run id"}""",
            """{"runId":123}""",
            """{"runId":null}""",
            $$"""{"runId":"{{run}}-trailing"}""",
        };
        foreach (var (payload, index) in payloads.Select((p, i) => (p, i)))
            await ExecuteAsync(database.ConnectionString, $"""
                INSERT INTO events(owner_id,sequence,event_id,type,account_id,detected_at,expires_at,payload)
                VALUES('{owner}',{index + 1},'{Guid.NewGuid()}','execution.filled','{account}',now(),NULL,'{payload}')
                """);
        // An event older than any MaxEventAge can no longer be grouped, so the backfill leaves it alone.
        await ExecuteAsync(database.ConnectionString, $$"""
            INSERT INTO events(owner_id,sequence,event_id,type,account_id,detected_at,expires_at,payload)
            VALUES('{{owner}}',{{payloads.Length + 1}},'{{Guid.NewGuid()}}','execution.filled','{{account}}',now() - interval '40 days',NULL,'{"runId":"{{run}}"}')
            """);
        // Another owner's event of the same run and account keeps its own owner.
        await ExecuteAsync(database.ConnectionString, $$"""
            INSERT INTO events(owner_id,sequence,event_id,type,account_id,detected_at,expires_at,payload)
            VALUES('{{stranger}}',1,'{{Guid.NewGuid()}}','execution.filled','{{account}}',now(),NULL,'{"runId":"{{run}}"}')
            """);
        Assert.Equal(new[] { "ix_events_run" }, await RunIndexesAsync(database.ConnectionString));

        // As an upgrade runs it.
        await MigrateAsync(database, null);
        Assert.Equal(new[] { Index }, await RunIndexesAsync(database.ConnectionString));
        Row[] expected =
        [
            new(owner, 1, run), new(owner, 2, run), new(owner, 3, null), new(owner, 4, null), new(owner, 5, null),
            new(owner, 6, null), new(owner, 7, null), new(owner, 8, null), new(stranger, 1, run),
        ];
        Assert.Equal(expected.OrderBy(r => r.Owner).ThenBy(r => r.Sequence),
            (await RowsAsync(database.ConnectionString)).OrderBy(r => r.Owner).ThenBy(r => r.Sequence));

        // Down restores the expression index and drops the column; Up again backfills again.
        await MigrateAsync(database, Previous);
        Assert.Equal(new[] { "ix_events_run" }, await RunIndexesAsync(database.ConnectionString));
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString,
            "SELECT count(*) FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='events' AND column_name='run_id'"));
        await MigrateAsync(database, null);
        Assert.Equal(3L, await ScalarAsync(database.ConnectionString, $"SELECT count(*) FROM events WHERE run_id='{run}'"));
    }

    [PostgresFact]
    public async Task Run_pages_read_the_run_and_its_sequence_bound_from_one_index()
    {
        await using var database = await CoreDatabase.CreateAsync(Previous);
        Guid[] owners = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        // Three owners with 30,000 events each, on five accounts: short runs of 40 events, and one long run (every fifth
        // event, 6,000 in all, one account) of the kind a large import writes.
        await ExecuteAsync(database.ConnectionString, $"""
            INSERT INTO event_subscription_registrations(name,module,filters,filter_fingerprint,registered_at)
            VALUES('notifications','notifications','{"{"}{"}"}',repeat('0',64),now());
            CREATE TEMP TABLE seed_owner(n int, id uuid);
            INSERT INTO seed_owner VALUES (0,'{owners[0]}'),(1,'{owners[1]}'),(2,'{owners[2]}');
            INSERT INTO event_cursors(owner_id,sequence,retention_floor) SELECT id,30000,0 FROM seed_owner;
            INSERT INTO event_subscriptions(owner_id,name,module,filters,filter_fingerprint,responsible_from,low_water_mark,status,
                registered_at,updated_at)
            SELECT id,'notifications','notifications','{"{"}{"}"}',repeat('0',64),0,0,'active',now(),now() FROM seed_owner;
            INSERT INTO events(owner_id,sequence,event_id,type,account_id,detected_at,expires_at,payload)
            SELECT o.id, s, gen_random_uuid(), 'execution.filled', md5('account' || o.n || '-' || s % 5)::uuid, now(), NULL,
                jsonb_build_object('runId', CASE WHEN s % 5 = 0 THEN md5('long-run' || o.n)::uuid
                    ELSE md5('run' || o.n || '-' || s / 40)::uuid END::text, 'sequence', s::text)
            FROM seed_owner o CROSS JOIN generate_series(1, 30000) s;
            """);
        await ExecuteAsync(database.ConnectionString, "ANALYZE");
        var sql = (string)typeof(NotificationStore).GetField("RunCandidatesSql", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetRawConstantValue()!;
        // The statement before this change filtered the payload text.
        var previousSql = sql.Replace("e.run_id=@run", "e.payload->>'runId'=@run", StringComparison.Ordinal);
        // Pages as the hub reads them for each event of a run: the first page of a short run and of the long run, and a
        // later page of the long run. On a later page the payload filter could not bound the run by sequence: the
        // planner then read the owner's events past the bound by primary key and discarded every other run's rows.
        var pages = new List<(string Name, Guid Run, Guid Account, long After)>();
        foreach (var (name, run, account, after) in new[]
                 {
                     ("short run, first page", "run0-100", "account0-1", 0L), ("long run, first page", "long-run0", "account0-0", 0L),
                     ("long run, later page", "long-run0", "account0-0", 15000L),
                 })
            pages.Add((name, await UuidAsync(database.ConnectionString, run), await UuidAsync(database.ConnectionString, account), after));
        NpgsqlParameter[] Parameters(object run, Guid account, long after) =>
        [
            new("owner", owners[0]), new("subscription", "notifications"), new("run", run), new("account", account),
            new("after", after), new("limit", 200),
        ];
        var before = new List<string>();
        foreach (var page in pages)
            before.Add(await ExplainAsync(database.ConnectionString, previousSql, Parameters(page.Run.ToString("D"), page.Account, page.After)));

        await MigrateAsync(database, null);
        Assert.Equal(0L, await ScalarAsync(database.ConnectionString, "SELECT count(*) FROM events WHERE run_id IS NULL"));
        await ExecuteAsync(database.ConnectionString, "ANALYZE");
        foreach (var (page, index) in pages.Select((p, i) => (p, i)))
        {
            var after = await ExplainAsync(database.ConnectionString, sql, Parameters(page.Run, page.Account, page.After));
            output.WriteLine($"--- {page.Name}, before\n{before[index]}\n--- {page.Name}, after\n{after}");
            // The run and the sequence bound are conditions of one index: only the run's own rows past the bound are read.
            Assert.Matches(new Regex($@"Index Scan (using|on) {Index}\b"), after);
            Assert.Matches(new Regex($@"Index Cond: \(.*run_id = '{page.Run}'::uuid\).*sequence > '{page.After}'::bigint"), after);
        }
    }

    private static async Task<Guid> UuidAsync(string connection, string seed) =>
        (Guid)(await ScalarObjectAsync(connection, $"SELECT md5('{seed}')::uuid"))!;

    private static async Task MigrateAsync(CoreDatabase database, string? target)
    {
        await using var db = database.Context(Guid.NewGuid());
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task<List<Row>> RowsAsync(string connection)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT owner_id,sequence,run_id FROM events ORDER BY owner_id,sequence", open);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<Row>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        return rows;
    }

    private static async Task<List<string>> RunIndexesAsync(string connection)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT indexname FROM pg_indexes WHERE schemaname=current_schema() AND tablename='events' AND indexname LIKE 'ix_events_run%'
            ORDER BY indexname
            """, open);
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        return names;
    }

    private static async Task<string> ExplainAsync(string connection, string sql, NpgsqlParameter[] parameters)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + sql, open);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return string.Join('\n', lines);
    }

    private static async Task<long> ScalarAsync(string connection, string sql) =>
        Convert.ToInt64(await ScalarObjectAsync(connection, sql), System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<object?> ScalarObjectAsync(string connection, string sql)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand(sql, open);
        return await command.ExecuteScalarAsync();
    }

    private static async Task ExecuteAsync(string connection, string sql)
    {
        await using var open = new NpgsqlConnection(connection);
        await open.OpenAsync();
        await using var command = new NpgsqlCommand(sql, open) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }
}
