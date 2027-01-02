using AgentFletch.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

public sealed class ConversationValuesTests
{
    [Fact]
    public async Task MigratedSqlitePreservesConversationValuesAfterReopen()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var options = new DbContextOptionsBuilder<ConversationDb>().UseSqlite(
                new SqliteConnectionStringBuilder { DataSource = Path.Join(dir.FullName, "values.db"), Pooling = false }.ToString()).Options;
            await using (var db = new ConversationDb(options))
            {
                await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
                await ConversationValues.SeedAsync(db);
            }
            await using var reopened = new ConversationDb(options);
            await ConversationValues.VerifyAsync(reopened);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
