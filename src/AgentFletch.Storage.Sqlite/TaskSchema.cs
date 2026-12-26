using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

internal sealed partial class ConversationDb
{
    internal DbSet<TaskRootRow> TaskRoots => Set<TaskRootRow>();
    internal DbSet<MemberRow> TaskMembers => Set<MemberRow>();
    internal DbSet<TaskRunRow> TaskRuns => Set<TaskRunRow>();
    internal DbSet<LedgerRow> Tasks => Set<LedgerRow>();
    internal DbSet<PairRow> FrozenPairs => Set<PairRow>();
    internal DbSet<QuestionRow> Questions => Set<QuestionRow>();
    internal DbSet<DeliveryRow> Deliveries => Set<DeliveryRow>();
    internal DbSet<ReceiptRow> Receipts => Set<ReceiptRow>();
    internal DbSet<AnswerRow> Answers => Set<AnswerRow>();
    internal DbSet<StampRow> TaskCommits => Set<StampRow>();

    private static void ConfigureTasks(ModelBuilder model)
    {
        var root = model.Entity<TaskRootRow>();
        root.ToTable("TaskRoots", t => t.HasCheckConstraint("CK_Root", "Version >= 0 AND ChangeSequence >= Version AND NextPosition >= 0 AND NextCreation >= 0 AND NextAdmission >= 0 AND Paused IN (0,1) AND WakeCompletion IN (0,1) AND WakeClarification IN (0,1) AND Factory IN (0,1)"));
        root.HasKey(x => x.Root);
        root.HasOne<ThreadRow>().WithOne().HasForeignKey<TaskRootRow>(x => x.Root);
        root.Property(x => x.Version).IsConcurrencyToken();
        root.Property(x => x.ChangeSequence).IsConcurrencyToken();
        var member = model.Entity<MemberRow>();
        member.ToTable("TaskMembers");
        member.HasKey(x => x.Thread);
        member.HasAlternateKey(x => new { x.Root, x.Thread });
        member.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        member.HasOne<ThreadRow>().WithOne().HasForeignKey<MemberRow>(x => x.Thread);
        var run = model.Entity<TaskRunRow>();
        run.ToTable("TaskRuns", t => t.HasCheckConstraint("CK_TaskRun", "EffectHold IN (0,1) AND StopRequested IN (0,1) AND AtQueueCap IN (0,1)"));
        run.HasKey(x => x.Run);
        run.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.Thread }).HasPrincipalKey(x => new { x.Root, x.Thread });
        run.HasOne<RunRow>().WithMany().HasForeignKey(x => new { x.Thread, x.Run }).HasPrincipalKey(x => new { x.ThreadId, x.Id });
        run.HasIndex(x => new { x.Root, x.EffectHold });
        run.HasIndex(x => x.RecoveryOperation).IsUnique();
        run.Property(x => x.OwnerNonce).IsConcurrencyToken();

        var task = model.Entity<LedgerRow>();
        task.ToTable("Tasks", t =>
        {
            t.HasCheckConstraint("CK_Task", "Mode IN (0,1) AND Creation >= 0 AND Depth > 0 AND Questions >= 0 AND Status BETWEEN 0 AND 8 AND (Mode = 0 OR (ParentTask IS NULL AND ContinueParent = 0)) AND WorkerOwned IN (0,1) AND ContinueParent IN (0,1) AND Attached IN (0,1) AND Reserved IN (0,1)");
            t.HasCheckConstraint("CK_Outcome", "(Status = 5) = (OutcomeText IS NOT NULL) AND (Status = 6) = (Failure IS NOT NULL) AND (Status = 4) = (ClosingStatus IS NOT NULL) AND (ClosingStatus IS NULL OR ClosingStatus BETWEEN 5 AND 8) AND (ClosingStatus IS 5) = (ClosingText IS NOT NULL) AND (ClosingStatus IS 6) = (ClosingFailure IS NOT NULL)");
        });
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
        pair.ToTable("FrozenPairs", t => t.HasCheckConstraint("CK_Pair", "PairPosition >= 0 AND UserOrdinal >= 0"));
        pair.HasKey(x => new { x.Task, x.PairPosition });
        pair.HasIndex(x => new { x.Task, x.UserOrdinal }).IsUnique();
        pair.HasOne<LedgerRow>().WithMany().HasForeignKey(x => x.Task);
        var q = model.Entity<QuestionRow>();
        q.ToTable("Questions", t => t.HasCheckConstraint("CK_Question", "State IN ('Open','Answered','Invalidated')"));
        q.HasKey(x => x.Question);
        q.HasAlternateKey(x => new { x.Task, x.Question });
        q.HasOne<LedgerRow>().WithMany().HasForeignKey(x => x.Task);
        q.HasOne<InvocationRow>().WithMany().HasForeignKey(x => new { x.AskingRun, x.CallId });
        q.HasIndex(x => new { x.AskingRun, x.CallId }).IsUnique();
        q.HasIndex(x => x.Task).IsUnique().HasFilter("State = 'Open'");

        var d = model.Entity<DeliveryRow>();
        d.ToTable("Deliveries", t => t.HasCheckConstraint("CK_Delivery", "Kind BETWEEN 0 AND 4 AND Position >= 0 AND State IN ('Pending','Consumed','Retired') AND (Requested = 0 OR (Requested = 1 AND State = 'Pending')) AND (Kind IN (2,3)) = (Question IS NOT NULL) AND (Kind IN (2,3)) = (Text IS NOT NULL)"));
        d.HasKey(x => x.Delivery);
        d.HasAlternateKey(x => new { x.Destination, x.Delivery });
        d.HasOne<LedgerRow>().WithMany().HasForeignKey(x => new { x.Root, x.Task }).HasPrincipalKey(x => new { x.Root, x.Task });
        d.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.Destination }).HasPrincipalKey(x => new { x.Root, x.Thread });
        d.HasOne<QuestionRow>().WithMany().HasForeignKey(x => new { x.Task, x.Question }).HasPrincipalKey(x => new { x.Task, x.Question });
        d.HasIndex(x => new { x.Root, x.Position }).IsUnique();
        d.HasIndex(x => new { x.Task, x.Kind }).IsUnique().HasFilter("Kind IN (0,4)");
        d.HasIndex(x => new { x.Task, x.Question, x.Kind }).IsUnique().HasFilter("Kind IN (2,3)");
        d.HasIndex(x => new { x.Root, x.State, x.Destination, x.Position });
        var r = model.Entity<ReceiptRow>();
        r.ToTable("Receipts", t => t.HasCheckConstraint("CK_Receipt", "Admission >= 0 AND Authorized IN (0,1)"));
        r.HasKey(x => x.Delivery);
        r.HasOne<DeliveryRow>().WithMany().HasForeignKey(x => new { x.Destination, x.Delivery }).HasPrincipalKey(x => new { x.Destination, x.Delivery });
        r.HasOne<RunRow>().WithMany().HasForeignKey(x => new { x.Destination, x.Run }).HasPrincipalKey(x => new { x.ThreadId, x.Id });
        r.HasOne<TaskRunRow>().WithOne().HasForeignKey<ReceiptRow>(x => x.Run);
        r.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        r.HasIndex(x => new { x.Root, x.Admission }).IsUnique();
        var a = model.Entity<AnswerRow>();
        a.ToTable("Answers");
        a.HasKey(x => x.Question);
        a.HasOne<QuestionRow>().WithMany().HasForeignKey(x => new { x.Task, x.Question }).HasPrincipalKey(x => new { x.Task, x.Question });
        a.HasOne<ReceiptRow>().WithOne().HasForeignKey<AnswerRow>(x => x.QuestionDelivery);
        a.HasOne<DeliveryRow>().WithOne().HasForeignKey<AnswerRow>(x => x.AnswerDelivery);
        a.HasOne<InvocationRow>().WithOne().HasForeignKey<AnswerRow>(x => new { x.ParentRun, x.CallId });
        var stamp = model.Entity<StampRow>();
        stamp.ToTable("TaskCommits", t => t.HasCheckConstraint("CK_Stamp", "Version >= 0 AND ChangeSequence >= Version AND (Kind IN ('Recover','ClearEffectHold')) = (ObservationDigest IS NOT NULL)"));
        stamp.HasKey(x => x.Operation);
        stamp.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        stamp.HasIndex(x => new { x.Root, x.ChangeSequence }).IsUnique();
        stamp.HasIndex(x => new { x.Root, x.Run }).IsUnique().HasFilter("Kind = 'ClearEffectHold'");
        foreach (var entity in new[] { root.Metadata, member.Metadata, run.Metadata, task.Metadata,
            pair.Metadata, q.Metadata, d.Metadata, r.Metadata, a.Metadata, stamp.Metadata })
            foreach (var fk in entity.GetForeignKeys())
                fk.DeleteBehavior = DeleteBehavior.Restrict;
    }
}

internal sealed class TaskRootRow
{
    public Guid Root { get; set; }
    public bool Factory { get; set; }
    public bool Paused { get; set; }
    public bool WakeCompletion { get; set; }
    public bool WakeClarification { get; set; }
    public string Policy { get; set; } = null!;
    public long Version { get; set; }
    public long ChangeSequence { get; set; }
    public long NextPosition { get; set; }
    public long NextCreation { get; set; }
    public long NextAdmission { get; set; }
}

internal sealed class MemberRow
{
    public Guid Thread { get; set; }
    public Guid Root { get; set; }
}

internal sealed class TaskRunRow
{
    public Guid Run { get; set; }
    public Guid Root { get; set; }
    public Guid Thread { get; set; }
    public Guid Episode { get; set; }
    public Guid OwnerNonce { get; set; }
    public bool StopRequested { get; set; }
    public bool AtQueueCap { get; set; }
    public bool EffectHold { get; set; }
    public Guid? RecoveryOperation { get; set; }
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

internal sealed class StampRow
{
    public Guid Operation { get; set; }
    public Guid Root { get; set; }
    public long ChangeSequence { get; set; }
    public long Version { get; set; }
    public string Kind { get; set; } = null!;
    public string Digest { get; set; } = null!;
    public Guid? Run { get; set; }
    public long? Revision { get; set; }
    public string? ObservationDigest { get; set; }
}
