using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

public sealed partial class SqliteAgentStore
{
    // Compare the actual DDL with this assembly's migrations, including filtered
    // indexes and CHECK expressions that model drift detection alone cannot see.
    private static readonly Lazy<Dictionary<string, string>> ExpectedSchema = new(() =>
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var reference = new ConversationDb(new DbContextOptionsBuilder<ConversationDb>().UseSqlite(connection).Options);
        reference.Database.Migrate();
        return Schema(connection);
    });

    private static Dictionary<string, string> Schema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name,sql FROM sqlite_schema WHERE type IN ('table','index') AND name NOT GLOB 'sqlite_*' AND name NOT GLOB '__EF*' AND sql IS NOT NULL";
        using var reader = command.ExecuteReader();
        Dictionary<string, string> rows = new(StringComparer.Ordinal);
        while (reader.Read())
            rows.Add(reader.GetString(0), reader.GetString(1).ReplaceLineEndings("\n"));
        return rows;
    }

    private static async Task MigrateAsync(ConversationDb db, bool existing, CancellationToken token)
    {
        var known = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(token)).ToArray();
        if (existing && applied.Length == 0)
            throw new InvalidDataException("Missing store migration history.");
        Require(known.Take(applied.Length).SequenceEqual(applied));
        if (applied.Length != known.Length)
            await db.Database.MigrateAsync(token);
        await db.Database.OpenConnectionAsync(token);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var actual = Schema(connection);
        Require(ExpectedSchema.Value.All(entry => actual.TryGetValue(entry.Key, out var sql) && sql == entry.Value));
        using var check = connection.CreateCommand();
        check.CommandText = "PRAGMA foreign_key_check";
        using var reader = await check.ExecuteReaderAsync(token);
        Require(!await reader.ReadAsync(token));
    }
}
