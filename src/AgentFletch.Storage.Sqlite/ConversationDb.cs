using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentFletch.IntegrationTests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("AgentFletch.TaskFixture")]

namespace AgentFletch.Storage.Sqlite;

internal sealed partial class ConversationDb(DbContextOptions<ConversationDb> options) : ConversationModel(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        ConfigureTasks(model);
        ConfigureSchedules(model);
        RevisionLedger.ConfigureRevisions(model);
        ConfigureConversations(model);
        model.Entity<RunRow>().HasIndex(r => r.ThreadId).IsUnique().HasFilter($"Status = {(int)RunStatus.Running}");
        model.Entity<InputRow>().ToTable(t =>
        {
            t.HasCheckConstraint("CK_Input_Position", "Position >= 0");
            t.HasCheckConstraint("CK_Input_Kind", "Kind IN (0,1)");
            t.HasCheckConstraint("CK_Input_State", "State IN ('Pending','Claimed','Cleared')");
        });
    }
}

internal sealed class DesignFactory : IDesignTimeDbContextFactory<ConversationDb>
{
    public ConversationDb CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ConversationDb>().UseSqlite("Data Source=:memory:").Options);
}
