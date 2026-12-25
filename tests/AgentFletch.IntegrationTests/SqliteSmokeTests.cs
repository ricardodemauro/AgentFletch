using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

public class SqliteSmokeTests
{
    [Fact]
    public void CanReadDataAfterReopeningDisposableDatabase()
    {
        var folder = Directory.CreateTempSubdirectory("agentfletch-");
        try
        {
            var path = Path.Combine(folder.FullName, "smoke.db");
            var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false
            };
            var options = new DbContextOptionsBuilder().UseSqlite(connection.ToString()).Options;
            using (var writer = new DbContext(options))
            {
                writer.Database.ExecuteSqlRaw("CREATE TABLE smoke (value TEXT NOT NULL)");
                writer.Database.ExecuteSqlRaw("INSERT INTO smoke VALUES ('hello')");
            }

            using var reader = new DbContext(options);
            Assert.Equal("hello", reader.Database.SqlQueryRaw<string>("SELECT value AS Value FROM smoke").Single());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
