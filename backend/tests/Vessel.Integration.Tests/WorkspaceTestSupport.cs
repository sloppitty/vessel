using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vessel.Persistence;

namespace Vessel.Tests;

/// <summary>
/// A test's own journal. Fully migrated journals are copies of <see cref="JournalTemplate"/> in their own database;
/// a journal at an earlier migration is migrated into a fresh schema of the test database, as a migration test needs.
/// </summary>
internal sealed class CoreDatabase(Func<Task> drop, string connectionString) : IAsyncDisposable
{
    public string ConnectionString => connectionString;
    public VesselDbContext Context(Guid owner) => new(new DbContextOptionsBuilder<VesselDbContext>().UseNpgsql(connectionString).Options, new CoreOwner(owner));
    public static async Task<CoreDatabase> CreateAsync(string? targetMigration = null)
    {
        if (targetMigration is null)
        {
            var (name, connection) = await JournalTemplate.CreateAsync();
            return new CoreDatabase(() => JournalTemplate.DropAsync(name), connection);
        }
        var admin = Environment.GetEnvironmentVariable("Vessel_TEST_POSTGRES")!;
        var schema = "vessel_test_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(admin, $"CREATE SCHEMA {schema}");
        var db = new CoreDatabase(() => ExecuteAsync(admin, $"DROP SCHEMA {schema} CASCADE"),
            new NpgsqlConnectionStringBuilder(admin) { SearchPath = schema, Pooling = false }.ConnectionString);
        try
        {
            await using var context = db.Context(Guid.NewGuid());
            var migrator = context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync(targetMigration);
            return db;
        }
        catch { await db.DisposeAsync(); throw; }
    }
    public async ValueTask DisposeAsync() => await drop();
    private static async Task ExecuteAsync(string admin, string sql)
    {
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

internal static class ActivityTestSupport
{
    public static Vessel.Application.Activity.ActivityService Activity(VesselDbContext db, TimeProvider? time = null) =>
        TestCollaborators.Activity(new ActivityStore(db), new WorkspaceStore(db, TestUnitOfWork.For(db), TimeProvider.System), time ?? TimeProvider.System);

    /// <summary>The first 100 operations of an account (or all enabled accounts), newest first.</summary>
    public static Task<Vessel.Application.Activity.ActivityPageDto> PageAsync(this Vessel.Application.Activity.ActivityService service,
        Guid? accountId = null) => service.PageAsync(new(AccountId: accountId, PageSize: "100"), default);
}
