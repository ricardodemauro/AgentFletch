using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.PostgreSqlTests;

internal sealed class WriterBarrier
{
    public int Id { get; init; }
}

internal static class OwnershipMapping
{
    internal static void Configure(ModelBuilder model)
    {
        var barrier = model.Entity<WriterBarrier>();
        barrier.ToTable("WriterBarrier", t => t.HasCheckConstraint("CK_Singleton", "\"Id\" = 1"));
        barrier.Property(x => x.Id).ValueGeneratedNever();
        barrier.HasData(new WriterBarrier { Id = 1 });

        var root = model.Entity<TaskRootRow>();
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
        run.HasKey(x => x.Run);
        run.HasOne<MemberRow>().WithMany().HasForeignKey(x => new { x.Root, x.Thread }).HasPrincipalKey(x => new { x.Root, x.Thread });
        run.HasOne<RunRow>().WithMany().HasForeignKey(x => new { x.Thread, x.Run }).HasPrincipalKey(x => new { x.ThreadId, x.Id });
        run.HasIndex(x => new { x.Root, x.EffectHold });
        run.HasIndex(x => x.RecoveryOperation).IsUnique();
        run.Property(x => x.OwnerNonce).IsConcurrencyToken();

        var stamp = model.Entity<StampRow>();
        stamp.HasKey(x => x.Operation);
        stamp.HasOne<TaskRootRow>().WithMany().HasForeignKey(x => x.Root);
        stamp.HasIndex(x => new { x.Root, x.ChangeSequence }).IsUnique();
        stamp.HasIndex(x => new { x.Root, x.Run }).IsUnique().HasFilter("\"Kind\" = 'ClearEffectHold'");
        root.ToTable("TaskRoots", t => t.HasCheckConstraint("CK_Root",
            "\"Version\" >= 0 AND \"ChangeSequence\" >= \"Version\" AND \"NextPosition\" >= 0 AND \"NextCreation\" >= 0 AND \"NextAdmission\" >= 0"));
        run.ToTable("TaskRuns");
        stamp.ToTable("TaskCommits", t => t.HasCheckConstraint("CK_Stamp",
            "\"Version\" >= 0 AND \"ChangeSequence\" >= \"Version\" AND (\"Kind\" IN ('Recover','ClearEffectHold')) = (\"ObservationDigest\" IS NOT NULL)"));
        foreach (var entity in new[] { root.Metadata, member.Metadata, run.Metadata, stamp.Metadata })
            foreach (var fk in entity.GetForeignKeys())
                fk.DeleteBehavior = DeleteBehavior.Restrict;
    }
}
