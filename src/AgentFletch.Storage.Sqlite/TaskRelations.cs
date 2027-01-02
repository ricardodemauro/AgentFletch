using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

internal static class TaskRelations
{
    internal static void Configure(ModelBuilder model)
    {
        var task = model.Entity<LedgerRow>();
        task.HasKey(x => x.Task);
        task.HasAlternateKey(x => new { x.Root, x.Task });
        task.HasIndex(x => new { x.Root, x.Creation }).IsUnique();
        task.HasIndex(x => x.ChildThread).IsUnique();
        task.HasIndex(x => new { x.ParentThread, x.ParentRun, x.CallId }).IsUnique();
        task.HasIndex(x => new { x.Root, x.Episode });
        task.HasIndex(x => new { x.Root, x.Reserved, x.ParentThread });
        task.HasOne<LedgerRow>().WithMany().HasForeignKey(x => new { x.Root, x.ParentTask }).HasPrincipalKey(x => new { x.Root, x.Task });
        task.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.ChildThread }).HasPrincipalKey(x => new { x.Root, x.Thread });
        task.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.ParentThread }).HasPrincipalKey(x => new { x.Root, x.Thread });
        task.HasOne<RunRow>().WithMany().HasForeignKey(x => new { x.ParentThread, x.ParentRun }).HasPrincipalKey(x => new { x.ThreadId, x.Id });
        task.HasOne<InvocationRow>().WithMany().HasForeignKey(x => new { x.ParentRun, x.CallId });
        var pair = model.Entity<PairRow>();
        pair.HasKey(x => new { x.Task, x.PairPosition });
        pair.HasIndex(x => new { x.Task, x.UserOrdinal }).IsUnique();
        pair.HasOne<LedgerRow>().WithMany().HasForeignKey(x => x.Task);
        var q = model.Entity<QuestionRow>();
        q.HasKey(x => x.Question);
        q.HasAlternateKey(x => new { x.Task, x.Question });
        q.HasOne<LedgerRow>().WithMany().HasForeignKey(x => x.Task);
        q.HasOne<InvocationRow>().WithMany().HasForeignKey(x => new { x.AskingRun, x.CallId });
        q.HasIndex(x => new { x.AskingRun, x.CallId }).IsUnique();

        var d = model.Entity<DeliveryRow>();
        d.HasKey(x => x.Delivery);
        d.HasAlternateKey(x => new { x.Destination, x.Delivery });
        d.HasOne<LedgerRow>().WithMany().HasForeignKey(x => new { x.Root, x.Task }).HasPrincipalKey(x => new { x.Root, x.Task });
        d.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.Destination }).HasPrincipalKey(x => new { x.Root, x.Thread });
        d.HasOne<QuestionRow>().WithMany().HasForeignKey(x => new { x.Task, x.Question }).HasPrincipalKey(x => new { x.Task, x.Question });
        d.HasIndex(x => new { x.Root, x.Position }).IsUnique();
        d.HasIndex(x => new { x.Root, x.State, x.Destination, x.Position });
        var r = model.Entity<ReceiptRow>();
        r.HasKey(x => x.Delivery);
        r.HasOne<DeliveryRow>().WithMany().HasForeignKey(x => new { x.Destination, x.Delivery }).HasPrincipalKey(x => new { x.Destination, x.Delivery });
        r.HasOne<RunRow>().WithMany().HasForeignKey(x => new { x.Destination, x.Run }).HasPrincipalKey(x => new { x.ThreadId, x.Id });
        r.HasOne<TaskRunRow>().WithOne().HasForeignKey<ReceiptRow>(x => x.Run);
        r.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        r.HasIndex(x => new { x.Root, x.Admission }).IsUnique();
        var a = model.Entity<AnswerRow>();
        a.HasKey(x => x.Question);
        a.HasOne<QuestionRow>().WithMany().HasForeignKey(x => new { x.Task, x.Question }).HasPrincipalKey(x => new { x.Task, x.Question });
        a.HasOne<ReceiptRow>().WithOne().HasForeignKey<AnswerRow>(x => x.QuestionDelivery);
        a.HasOne<DeliveryRow>().WithOne().HasForeignKey<AnswerRow>(x => x.AnswerDelivery);
        a.HasOne<InvocationRow>().WithOne().HasForeignKey<AnswerRow>(x => new { x.ParentRun, x.CallId });
        foreach (var entity in new[] { task.Metadata, pair.Metadata, q.Metadata, d.Metadata, r.Metadata, a.Metadata })
            foreach (var fk in entity.GetForeignKeys())
                fk.DeleteBehavior = DeleteBehavior.Restrict;
    }
}

internal sealed class LedgerRow
{
    public Guid Task { get; set; }
    public Guid Root { get; set; }
    public Guid ParentThread { get; set; }
    public Guid ParentRun { get; set; }
    public Guid ChildThread { get; set; }
    public Guid Episode { get; set; }
    public Guid? ParentTask { get; set; }
    public long Creation { get; set; }
    public DelegationMode Mode { get; set; }
    public string CallId { get; set; } = null!;
    public string TargetId { get; set; } = null!;
    public string Objective { get; set; } = null!;
    public string RelevantContext { get; set; } = null!;
    public string PriorDecisions { get; set; } = null!;
    public string Constraints { get; set; } = null!;
    public string ExpectedResult { get; set; } = null!;
    public int Depth { get; set; }
    public int Questions { get; set; }
    public bool WorkerOwned { get; set; }
    public bool ContinueParent { get; set; }
    public bool Attached { get; set; }
    public bool Reserved { get; set; }
    public DelegationStatus Status { get; set; }
    public DelegationStatus? ClosingStatus { get; set; }
    public RunFailure? ClosingFailure { get; set; }
    public RunFailure? Failure { get; set; }
    public string? ClosingText { get; set; }
    public string? OutcomeText { get; set; }
}

internal sealed class PairRow
{
    public Guid Task { get; set; }
    public long PairPosition { get; set; }
    public long UserOrdinal { get; set; }
    public string UserMessage { get; set; } = null!;
    public string FinalMessage { get; set; } = null!;
}

internal sealed class QuestionRow
{
    public Guid Question { get; set; }
    public Guid Task { get; set; }
    public Guid AskingRun { get; set; }
    public string CallId { get; set; } = null!;
    public string Text { get; set; } = null!;
    public string State { get; set; } = null!;
}

internal sealed class DeliveryRow
{
    public Guid Delivery { get; set; }
    public Guid Root { get; set; }
    public Guid Task { get; set; }
    public Guid Destination { get; set; }
    public long Position { get; set; }
    public DeliveryKind Kind { get; set; }
    public Guid? Question { get; set; }
    public string? Text { get; set; }
    public string State { get; set; } = null!;
    public bool Requested { get; set; }
}

internal sealed class ReceiptRow
{
    public Guid Delivery { get; set; }
    public Guid Destination { get; set; }
    public Guid Run { get; set; }
    public Guid Root { get; set; }
    public long Admission { get; set; }
    public bool Authorized { get; set; }
}

internal sealed class AnswerRow
{
    public Guid Question { get; set; }
    public Guid Task { get; set; }
    public Guid QuestionDelivery { get; set; }
    public Guid ParentRun { get; set; }
    public Guid AnswerDelivery { get; set; }
    public string CallId { get; set; } = null!;
}
