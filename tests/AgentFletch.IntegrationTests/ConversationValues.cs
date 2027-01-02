using AgentFletch.Storage.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.IntegrationTests;

// Same rows and queries on both engines. Seed before closing the store.
internal static class ConversationValues
{
    private static readonly DateTimeOffset Tie = DateTimeOffset.UnixEpoch.AddDays(1).AddTicks(-1);
    private const string Input = "before\0after\r\n🧪 e\u0301";
    private const string Arguments = """{ "z":1.00, "a":"\u0000", "a":"é" }""";
    private const string Result = "[\n  \"a\\/b\", true\n]\n";
    private static readonly Guid First = new("00000001-0000-0000-0000-000000000000");
    private static readonly Guid Second = new("80000000-0000-0000-0000-000000000000");

    internal static async Task SeedAsync(ConversationModel db)
    {
        foreach (var id in new[] { Second, First })
        {
            db.Threads.Add(new ThreadRow { Id = id, AgentId = "Parity", CreatedUtc = Tie, UpdatedUtc = Tie });
            db.Runs.Add(new RunRow
            {
                Id = id,
                ThreadId = id,
                StartedUtc = Tie,
                Input = Input,
                Status = RunStatus.Completed,
                EndedUtc = Tie.AddTicks(1)
            });
            for (var i = 0; i < 3; ++i)
                db.Messages.Add(new MessageRow
                {
                    ThreadId = id,
                    RunId = id,
                    Ordinal = i,
                    CreatedUtc = i == 2 ? Tie.AddTicks(1) : Tie,
                    Content = i == 0 ? Input : Result,
                    Role = MessageRole.Assistant
                });
            db.ToolInvocations.Add(new InvocationRow
            {
                RunId = id,
                CallId = "same-call",
                Name = "synthetic",
                Arguments = Arguments,
                Status = InvocationStatus.Succeeded,
                RequestedUtc = Tie,
                StartedUtc = Tie,
                EndedUtc = Tie.AddTicks(1),
                Result = Result
            });
        }
        await db.SaveChangesAsync();
    }

    internal static async Task VerifyAsync(ConversationModel db)
    {
        var threads = await db.Threads.Where(t => t.AgentId == "Parity").OrderBy(t => t.Id)
            .Select(t => t.Id).ToArrayAsync();
        Assert.Equal(new[] { First, Second }, threads);
        var run = await db.Runs.SingleAsync(r => r.Id == First);
        Assert.Equal(Input, run.Input);
        Assert.True(Tie.EqualsExact(run.StartedUtc));
        Assert.True(Tie.AddTicks(1).EqualsExact(run.EndedUtc!.Value));
        var receipt = await db.ToolInvocations.SingleAsync(i => i.RunId == First && i.CallId == "same-call");
        Assert.Equal(Arguments, receipt.Arguments);
        Assert.Equal(Result, receipt.Result);
        Assert.True(Tie.EqualsExact(receipt.StartedUtc!.Value));
        Assert.True(Tie.AddTicks(1).EqualsExact(receipt.EndedUtc!.Value));

        // The persisted ordinal is the cursor, including across equal timestamps.
        Task<MessageRow[]> Page(Guid thread, long after) => db.Messages
            .Where(m => m.ThreadId == thread && m.Ordinal > after)
            .OrderBy(m => m.Ordinal).Take(2).ToArrayAsync();
        var page = await Page(First, -1);
        Assert.Equal(new long[] { 0, 1 }, page.Select(m => m.Ordinal));
        Assert.Equal(Input, page[0].Content);
        Assert.All(page, m => { Assert.Equal(First, m.ThreadId); Assert.True(Tie.EqualsExact(m.CreatedUtc)); });
        var last = Assert.Single(await Page(First, page[^1].Ordinal));
        Assert.Equal(First, last.ThreadId);
        Assert.Equal(2, last.Ordinal);
        Assert.True(Tie.AddTicks(1).EqualsExact(last.CreatedUtc));
        Assert.Empty(await Page(First, last.Ordinal));
    }
}
