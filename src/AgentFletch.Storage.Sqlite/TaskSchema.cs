using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Storage.Sqlite;

internal sealed partial class ConversationDb
{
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

        TaskRelations.Configure(model);
        var task = model.Entity<LedgerRow>();
        task.ToTable("Tasks", t =>
        {
            t.HasCheckConstraint("CK_Task", "Mode IN (0,1) AND Creation >= 0 AND Depth > 0 AND Questions >= 0 AND Status BETWEEN 0 AND 8 AND (Mode = 0 OR (ParentTask IS NULL AND ContinueParent = 0)) AND WorkerOwned IN (0,1) AND ContinueParent IN (0,1) AND Attached IN (0,1) AND Reserved IN (0,1)");
            t.HasCheckConstraint("CK_Outcome", "(Status = 5) = (OutcomeText IS NOT NULL) AND (Status = 6) = (Failure IS NOT NULL) AND (Status = 4) = (ClosingStatus IS NOT NULL) AND (ClosingStatus IS NULL OR ClosingStatus BETWEEN 5 AND 8) AND (ClosingStatus IS 5) = (ClosingText IS NOT NULL) AND (ClosingStatus IS 6) = (ClosingFailure IS NOT NULL)");
        });
        var pair = model.Entity<PairRow>();
        pair.ToTable("FrozenPairs", t => t.HasCheckConstraint("CK_Pair", "PairPosition >= 0 AND UserOrdinal >= 0"));
        var q = model.Entity<QuestionRow>();
        q.ToTable("Questions", t => t.HasCheckConstraint("CK_Question", "State IN ('Open','Answered','Invalidated')"));
        q.HasIndex(x => x.Task).IsUnique().HasFilter("State = 'Open'");
        var d = model.Entity<DeliveryRow>();
        d.ToTable("Deliveries", t => t.HasCheckConstraint("CK_Delivery", "Kind BETWEEN 0 AND 4 AND Position >= 0 AND State IN ('Pending','Consumed','Retired') AND (Requested = 0 OR (Requested = 1 AND State = 'Pending')) AND (Kind IN (2,3)) = (Question IS NOT NULL) AND (Kind IN (2,3)) = (Text IS NOT NULL)"));
        d.HasIndex(x => new { x.Task, x.Kind }).IsUnique().HasFilter("Kind IN (0,4)");
        d.HasIndex(x => new { x.Task, x.Question, x.Kind }).IsUnique().HasFilter("Kind IN (2,3)");
        var r = model.Entity<ReceiptRow>();
        r.ToTable("Receipts", t => t.HasCheckConstraint("CK_Receipt", "Admission >= 0 AND Authorized IN (0,1)"));
        var a = model.Entity<AnswerRow>();
        a.ToTable("Answers");
        var stamp = model.Entity<StampRow>();
        stamp.ToTable("TaskCommits", t => t.HasCheckConstraint("CK_Stamp", "Version >= 0 AND ChangeSequence >= Version AND (Kind IN ('Recover','ClearEffectHold')) = (ObservationDigest IS NOT NULL)"));
        stamp.HasKey(x => x.Operation);
        stamp.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        stamp.HasIndex(x => new { x.Root, x.ChangeSequence }).IsUnique();
        stamp.HasIndex(x => new { x.Root, x.Run }).IsUnique().HasFilter("Kind = 'ClearEffectHold'");
        foreach (var entity in new[] { root.Metadata, member.Metadata, run.Metadata, stamp.Metadata })
            foreach (var fk in entity.GetForeignKeys())
                fk.DeleteBehavior = DeleteBehavior.Restrict;
    }
}
