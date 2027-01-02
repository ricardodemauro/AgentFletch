using System.Data;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;
using AgentFletch.TaskFixture;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentFletch.PostgreSqlTests;

internal static class DeliveryProjection
{
    internal static async Task ExerciseAsync(Bootstrap store, string root, bool seed, string stamp)
    {
        await using var db = await store.OpenAsync(stamp);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        var file = new FileInfo(Path.Join(root, "deliveries.json"));
        if (file.LinkTarget != null || file.Length is <= 0 or > 262144)
            throw new InvalidDataException("Expected bounded synthetic task history.");
        await using var stream = file.OpenRead();
        var sample = await JsonSerializer.DeserializeAsync<ProjectionVector>(stream) ?? throw new InvalidDataException();
        Assert.Equal(2, sample.Expected.Length);
        Assert.Single(sample.Pairs);
        Assert.Single(sample.Questions);
        Assert.Single(sample.Answers);
        Assert.Equal(6, sample.Receipts.Length);
        if (seed) await SeedAsync(store, sample);
        foreach (var expected in sample.Expected)
        {
            var task = Assert.Single(expected.Tree.Tasks);
            var id = task.Link.RootThreadId;
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var view = await LedgerView.ReadAsync(db, id, tx.Commit, default);
            var state = view.Image.Read(view.Threads[id]);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected), JsonSerializer.SerializeToElement(state)));
            Assert.Empty(state.Tree.Eligible);
            Assert.Empty(state.Tree.Pending);
            var linked = task.Link.Mode == DelegationMode.Linked;
            var actual = Assert.Single(state.Tree.Tasks);
            Assert.Equal(linked ? "test 🌐" : "background", actual.Outcome!.Text);
            Assert.Equal(linked ? 1 : 0, actual.SharedUserOrdinals.Length);
            DeliveryKind[] kinds = linked ? [DeliveryKind.Start, DeliveryKind.Question, DeliveryKind.Answer, DeliveryKind.Result]
                : [DeliveryKind.Start, DeliveryKind.Result];
            Assert.Equal(kinds, state.Tree.Receipts.Select(r => r.Delivery.Kind));
            foreach (var receipt in state.Tree.Receipts)
            {
                Assert.Equal(RunStatus.Completed, receipt.Status);
                Assert.Equal(task.Link.TaskId, receipt.Delivery.TaskId);
                var target = view.Threads[receipt.Delivery.ToThreadId];
                var run = Assert.Single(target.Runs, r => r.Id == receipt.RunId);
                Assert.Equal(receipt.Delivery.DeliveryId, run.DeliveryId);
            }
            if (linked)
            {
                var question = state.Tree.Receipts[1].Delivery;
                var reply = state.Tree.Receipts[2].Delivery;
                Assert.NotNull(question.QuestionId);
                Assert.Equal(question.QuestionId, reply.QuestionId);
                Assert.Equal("Which environment?", question.Text);
                Assert.Equal("test", reply.Text);
            }
        }
        var denied = await Assert.ThrowsAsync<PostgresException>(() => db.Receipts
            .Where(r => r.Run == sample.Receipts[0].Run).ExecuteUpdateAsync(x => x.SetProperty(r => r.Authorized, false)));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
    }

    private static async Task SeedAsync(Bootstrap store, ProjectionVector sample)
    {
        // Seed only through the disposable DDL role. Normal fixture sessions get SELECT only.
        await using var db = await store.ConnectAsync(true);
        await using (var tx = await OwnershipProbe.EnterAsync(db))
        {
            db.Threads.AddRange(sample.Threads);
            db.Runs.AddRange(sample.Runs);
            db.Messages.AddRange(sample.Messages);
            db.ToolInvocations.AddRange(sample.Invocations);
            db.TaskRoots.AddRange(sample.Roots);
            db.TaskMembers.AddRange(sample.Members);
            db.TaskRuns.AddRange(sample.Owners);
            db.TaskCommits.AddRange(sample.Stamps);
            db.Tasks.AddRange(sample.Tasks);
            db.FrozenPairs.AddRange(sample.Pairs);
            db.Questions.AddRange(sample.Questions);
            db.Deliveries.AddRange(sample.Deliveries);
            db.Receipts.AddRange(sample.Receipts);
            db.Answers.AddRange(sample.Answers);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        db.ChangeTracker.Clear();
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        await using (var tx = await OwnershipProbe.EnterAsync(db))
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Tasks.ExecuteUpdateAsync(x => x.SetProperty(t => t.ClosingText, "unexpected")));
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("CK_Outcome", error.ConstraintName);
            await tx.RollbackAsync();
        }
        await using (var tx = await OwnershipProbe.EnterAsync(db))
        {
            var delivery = sample.Receipts[0];
            Assert.Equal(1, await db.Deliveries.Where(d => d.Delivery == delivery.Delivery)
                .ExecuteUpdateAsync(x => x.SetProperty(d => d.State, "Pending")));
            await Assert.ThrowsAsync<InvalidDataException>(() => LedgerView.ReadAsync(db, delivery.Root, () => { }, default).AsTask());
            await tx.RollbackAsync();
        }
    }
}
