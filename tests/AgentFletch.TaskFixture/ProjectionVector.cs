using AgentFletch.Storage.Sqlite;

namespace AgentFletch.TaskFixture;

// Only produced from a new synthetic SQLite store. No connection settings or arbitrary table names.
internal sealed record ProjectionVector(TaskState[] Expected, ThreadRow[] Threads, RunRow[] Runs,
    MessageRow[] Messages, InvocationRow[] Invocations, TaskRootRow[] Roots, MemberRow[] Members,
    TaskRunRow[] Owners, StampRow[] Stamps, LedgerRow[] Tasks, PairRow[] Pairs,
    QuestionRow[] Questions, DeliveryRow[] Deliveries, ReceiptRow[] Receipts, AnswerRow[] Answers);
