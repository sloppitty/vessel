using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vessel.Domain.Accounts;
using Vessel.Domain.Common;

namespace Vessel.Tests;

/// <summary>Each test's journal is its own fully migrated copy of the run's template, and is gone after disposal.</summary>
public sealed class JournalTemplateTests
{
    [PostgresFact]
    public async Task Concurrent_copies_are_fully_migrated_isolated_and_dropped()
    {
        var journals = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => CoreDatabase.CreateAsync()));
        var names = journals.Select(j => new NpgsqlConnectionStringBuilder(j.ConnectionString).Database!).ToArray();
        try
        {
            Assert.Equal(names.Length, names.Distinct().Count());
            var owner = Guid.NewGuid();
            await using (var first = journals[0].Context(owner))
            {
                first.Accounts.Add(new Account(Guid.NewGuid(), owner, "manual", "Only in the first copy", TradingMode.Real));
                await first.SaveChangesAsync();
            }
            foreach (var journal in journals)
            {
                await using var db = journal.Context(owner);
                Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
                Assert.False(db.Database.HasPendingModelChanges());
                Assert.Equal(journal == journals[0] ? 1 : 0, await db.Accounts.IgnoreQueryFilters().CountAsync());
            }
        }
        finally
        {
            foreach (var journal in journals) await journal.DisposeAsync();
        }
        Assert.Empty(await ExistingAsync(names));
    }

    private static async Task<List<string>> ExistingAsync(string[] names)
    {
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("Vessel_TEST_POSTGRES"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT datname FROM pg_database WHERE datname = ANY(@names)", connection);
        command.Parameters.AddWithValue("names", names);
        await using var reader = await command.ExecuteReaderAsync();
        var found = new List<string>();
        while (await reader.ReadAsync()) found.Add(reader.GetString(0));
        return found;
    }
}
