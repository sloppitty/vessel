using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// Fully migrated journals for PostgreSQL tests. The first request in a test process migrates one template database;
/// every later request copies it with <c>CREATE DATABASE … TEMPLATE</c>, so each test still gets its own database
/// without running every migration again. Names carry a fresh GUID, so parallel classes and concurrent runs never share
/// a template or a journal. Only the server named by <c>Vessel_TEST_POSTGRES</c> is used; its role needs CREATEDB.
/// </summary>
internal static class JournalTemplate
{
    /// <summary>The journal schema inside each copied database, as the search path of its connection string.</summary>
    public const string Schema = "vessel_test";

    private static readonly Lazy<Task<string>> Template = new(CreateTemplateAsync);
    private static string? created;

    private static string Admin => Environment.GetEnvironmentVariable("Vessel_TEST_POSTGRES") is { } admin && !string.IsNullOrWhiteSpace(admin)
        ? admin : throw new InvalidOperationException("Set Vessel_TEST_POSTGRES to opt in to isolated PostgreSQL tests.");

    /// <summary>A new database copied from the migrated template. Returns its name and a non-pooled connection string.</summary>
    public static async Task<(string Name, string ConnectionString)> CreateAsync()
    {
        var template = await Template.Value;
        var name = "vessel_test_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE DATABASE {name} TEMPLATE {template}");
        return (name, Connection(name, Schema));
    }

    /// <summary>Drops a database this class created, ending any connection a test left open.</summary>
    public static Task DropAsync(string name) => ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");

    private static string Connection(string database, string? searchPath) =>
        new NpgsqlConnectionStringBuilder(Admin) { Database = database, SearchPath = searchPath, Pooling = false }.ConnectionString;

    private static async Task<string> CreateTemplateAsync()
    {
        var name = "vessel_template_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE DATABASE {name}");
        created = name;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DropTemplate();
        await using (var connection = new NpgsqlConnection(Connection(name, null)))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"CREATE SCHEMA {Schema}", connection);
            await command.ExecuteNonQueryAsync();
        }
        // Pooling is off, so no connection to the template stays open once the migration ends; CREATE DATABASE … TEMPLATE
        // refuses a source with other sessions.
        await using var db = new VesselDbContext(
            new DbContextOptionsBuilder<VesselDbContext>().UseNpgsql(Connection(name, Schema)).Options, new CoreOwner(Guid.NewGuid()));
        await db.Database.MigrateAsync();
        return name;
    }

    private static void DropTemplate()
    {
        if (created is null) return;
        try
        {
            using var connection = new NpgsqlConnection(Admin);
            connection.Open();
            using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS {created} WITH (FORCE)", connection);
            command.ExecuteNonQuery();
        }
        catch (NpgsqlException)
        {
            // The server is disposable; a template left behind by an unreachable server goes with it.
        }
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Admin) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
