using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

internal static class DeliveryMapping
{
    internal static void Configure(ModelBuilder model)
    {
        TaskRelations.Configure(model);
        var task = model.Entity<LedgerRow>();
        task.ToTable("Tasks", t =>
        {
            t.HasCheckConstraint("CK_Task", "\"Mode\" IN (0,1) AND \"Creation\" >= 0 AND \"Depth\" > 0 AND \"Questions\" >= 0 AND \"Status\" BETWEEN 0 AND 8 AND (\"Mode\" = 0 OR (\"ParentTask\" IS NULL AND NOT \"ContinueParent\"))");
            t.HasCheckConstraint("CK_Outcome", "(\"Status\" = 5) = (\"OutcomeText\" IS NOT NULL) AND (\"Status\" = 6) = (\"Failure\" IS NOT NULL) AND (\"Status\" = 4) = (\"ClosingStatus\" IS NOT NULL) AND (\"ClosingStatus\" IS NULL OR \"ClosingStatus\" BETWEEN 5 AND 8) AND (\"ClosingStatus\" IS NOT DISTINCT FROM 5) = (\"ClosingText\" IS NOT NULL) AND (\"ClosingStatus\" IS NOT DISTINCT FROM 6) = (\"ClosingFailure\" IS NOT NULL)");
        });
        var pair = model.Entity<PairRow>();
        pair.ToTable("FrozenPairs", t => t.HasCheckConstraint("CK_Pair", "\"PairPosition\" >= 0 AND \"UserOrdinal\" >= 0"));
        var q = model.Entity<QuestionRow>();
        q.ToTable("Questions", t => t.HasCheckConstraint("CK_Question", "\"State\" IN ('Open','Answered','Invalidated')"));
        q.HasIndex(x => x.Task).IsUnique().HasFilter("\"State\" = 'Open'");
        var d = model.Entity<DeliveryRow>();
        d.ToTable("Deliveries", t => t.HasCheckConstraint("CK_Delivery", "\"Kind\" BETWEEN 0 AND 4 AND \"Position\" >= 0 AND \"State\" IN ('Pending','Consumed','Retired') AND (NOT \"Requested\" OR \"State\" = 'Pending') AND (\"Kind\" IN (2,3)) = (\"Question\" IS NOT NULL) AND (\"Kind\" IN (2,3)) = (\"Text\" IS NOT NULL)"));
        d.HasIndex(x => new { x.Task, x.Kind }).IsUnique().HasFilter("\"Kind\" IN (0,4)");
        d.HasIndex(x => new { x.Task, x.Question, x.Kind }).IsUnique().HasFilter("\"Kind\" IN (2,3)");
        var r = model.Entity<ReceiptRow>();
        r.ToTable("Receipts", t => t.HasCheckConstraint("CK_Receipt", "\"Admission\" >= 0"));
        var a = model.Entity<AnswerRow>();
        a.ToTable("Answers");
        task.Property(x => x.Objective).HasConversion<Payload>();
        task.Property(x => x.RelevantContext).HasConversion<Payload>();
        task.Property(x => x.PriorDecisions).HasConversion<Payload>();
        task.Property(x => x.Constraints).HasConversion<Payload>();
        task.Property(x => x.ExpectedResult).HasConversion<Payload>();
        task.Property(x => x.OutcomeText).HasConversion<Payload>();
        task.Property(x => x.ClosingText).HasConversion<Payload>();
        pair.Property(x => x.UserMessage).HasConversion<Payload>();
        pair.Property(x => x.FinalMessage).HasConversion<Payload>();
        q.Property(x => x.Text).HasConversion<Payload>();
        d.Property(x => x.Text).HasConversion<Payload>();
    }
}
