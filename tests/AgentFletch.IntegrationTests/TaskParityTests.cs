using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommonNestedHistoryAndLineageSurviveIndependentTurns(bool durable)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var a = new ScriptedChatClient(Say("frozen"), Assign(proceed: true, count: 1), Say("continued"), Say("received"));
            using var b = new ScriptedChatClient(Assign(target: "c"), Say("synthesized"));
            using var c = new ScriptedChatClient(Say("nested"));
            _parent = new("a", "", a);
            var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b), ["c"]), new(new AgentDefinition("c", "", c))]);
            var limits = new LinkedLimits(2, 2, 2, 1);
            IDelegationTaskStore store = durable ? await SqliteAgentStore.OpenAsync(folder.FullName, Token) : _store;
            AgentRunner Create() => AgentRunner.CreateLinked(store, registry, [new("a", "b", 1), new("b", "c")], limits);
            _runner = Create();
            _root = (await _runner.CreateThreadAsync("a", Token)).Id;
            await Prompt("shared");
            await Prompt("private");
            await Step(ContinueParent);
            foreach (var kind in new[] { Start, Start, Result, Result })
            {
                if (durable)
                {
                    store = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
                    _runner = Create();
                    await _runner.AttachTaskRootAsync(_root, Token);
                }
                await Step(kind);
            }
            var state = await State();
            Assert.Equal(2, state.Tasks.Length);
            Assert.Equal(state.Tasks[0].Link.TaskId, state.Tasks[1].Link.ParentTaskId);
            Assert.Equal(state.Tasks[0].Link.ChildThreadId, state.Tasks[1].Link.ParentThreadId);
            Assert.Equal(0, Assert.Single(state.Tasks[0].SharedUserOrdinals));
            Assert.Equal("synthesized", state.Tasks[0].Outcome!.Text);
            Assert.Equal("nested", state.Tasks[1].Outcome!.Text);
            var context = string.Join(" ", b.Requests[0].Messages.Select(m => m.Text));
            Assert.Contains("shared", context);
            Assert.Contains("frozen", context);
            Assert.DoesNotContain("private", context);
            var image = store is IPersistentTaskStore db ? (await db.ReadViewAsync(_root, Token)).Image : ((IAtomicTaskStore)store).Load(_root);
            Assert.Single(image.Nodes.Values.Select(n => n.Episode).Distinct());
            Assert.All(image.Nodes.Values, n => Assert.False(n.Reserved));
            Assert.Empty(state.Pending);
            Assert.Equal(5, state.Receipts.Length);
        }
        finally { folder.Delete(true); }
    }
}
