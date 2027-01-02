using Microsoft.EntityFrameworkCore;

// Retain the original CLR names for the SQLite migration snapshot.
namespace AgentFletch.Storage.Sqlite;

internal abstract class ConversationModel(DbContextOptions options) : DbContext(options)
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

    public DbSet<AgentRevision> AgentRevisions => Set<AgentRevision>();
    public DbSet<HandoffRow> Handoffs => Set<HandoffRow>();
    public DbSet<ThreadRow> Threads => Set<ThreadRow>();
    public DbSet<RunRow> Runs => Set<RunRow>();
    public DbSet<MessageRow> Messages => Set<MessageRow>();
    public DbSet<InvocationRow> ToolInvocations => Set<InvocationRow>();
    public DbSet<InputRow> QueuedInputs => Set<InputRow>();

    protected static void ConfigureConversations(ModelBuilder model)
    {
        var thread = model.Entity<ThreadRow>();
        thread.Property(t => t.Revision).IsConcurrencyToken();
        thread.Property(t => t.ActiveRunId).IsConcurrencyToken();

        var run = model.Entity<RunRow>();
        run.HasOne<ThreadRow>().WithMany().HasForeignKey(r => r.ThreadId);
        run.HasIndex(r => new { r.ThreadId, r.Position }).IsUnique();

        var message = model.Entity<MessageRow>();
        message.HasKey(m => new { m.ThreadId, m.Ordinal });
        message.HasOne<RunRow>().WithMany().HasForeignKey(m => new { m.ThreadId, m.RunId })
            .HasPrincipalKey(r => new { r.ThreadId, r.Id });

        var call = model.Entity<InvocationRow>();
        call.HasKey(c => new { c.RunId, c.CallId });
        call.HasOne<RunRow>().WithMany().HasForeignKey(c => c.RunId);
        call.HasIndex(c => new { c.RunId, c.Position }).IsUnique();

        var change = model.Entity<HandoffRow>();
        change.HasKey(c => new { c.ThreadId, c.RunId });
        change.HasOne<RunRow>().WithMany().HasForeignKey(c => new { c.ThreadId, c.RunId })
            .HasPrincipalKey(r => new { r.ThreadId, r.Id });
        change.HasOne<InvocationRow>().WithMany().HasForeignKey(c => new { c.RunId, c.CallId });
        run.HasIndex(r => r.ContinuationOf).IsUnique();
        run.HasOne<HandoffRow>().WithMany().HasForeignKey(r => new { r.ThreadId, r.ContinuationOf });

        var queue = model.Entity<InputRow>();
        queue.HasKey(i => new { i.ThreadId, i.Position });
        queue.HasOne<ThreadRow>().WithMany().HasForeignKey(i => i.ThreadId);
    }
}

internal sealed class ThreadRow
{
    public Guid Id { get; init; }
    public required string AgentId { get; set; }
    public string? RootId { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public long Revision { get; set; }
    public Guid? ActiveRunId { get; set; }
    public AgentThread Snapshot() => new(Id, AgentId, Revision, ActiveRunId);
}

internal sealed class RunRow
{
    public Guid Id { get; init; }
    public Guid ThreadId { get; init; }
    public long Position { get; init; }
    public Guid? ContinuationOf { get; init; }
    public required string Input { get; init; }
    public RunStatus Status { get; set; }
    public int ModelCalls { get; set; }
    public int ToolCalls { get; set; }
    public RunFailure? Failure { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? EndedUtc { get; set; }
    public Run Snapshot() => new(Id, ThreadId, Input, Status, ModelCalls, ToolCalls, Failure) { ContinuationOf = ContinuationOf };
}

internal sealed class MessageRow
{
    public Guid ThreadId { get; init; }
    public Guid RunId { get; init; }
    public long Ordinal { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public MessageRole Role { get; init; }
    public required string Content { get; init; }
}

internal sealed class InvocationRow
{
    public Guid RunId { get; init; }
    public required string CallId { get; init; }
    public int Position { get; init; }
    public required string Name { get; init; }
    public required string Arguments { get; init; }
    public InvocationStatus Status { get; set; }
    public DateTimeOffset RequestedUtc { get; init; }
    public DateTimeOffset? StartedUtc { get; set; }
    public DateTimeOffset? EndedUtc { get; set; }
    public string? Result { get; set; }
}

internal sealed class InputRow
{
    public Guid ThreadId { get; init; }
    public long Position { get; init; }
    public QueuedInputKind Kind { get; init; }
    public required string Text { get; init; }
    public string? CommandId { get; init; }
    public required string State { get; set; }
    public QueuedInput Snapshot() => new(Position, Kind, Text, CommandId);
}

internal sealed class HandoffRow
{
    public Guid ThreadId { get; init; }
    public Guid RunId { get; init; }
    public required string CallId { get; init; }
    public required string FromId { get; init; }
    public required string ToId { get; init; }
    public bool IsReturn { get; init; }
    public required string Ordinals { get; init; }
    public int RemainingSwitches { get; init; }
    public int RemainingQueuedRuns { get; init; }
}
