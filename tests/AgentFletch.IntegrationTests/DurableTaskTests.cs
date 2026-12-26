using AgentFletch.Storage.Sqlite;
using AgentFletch.UnitTests.TestSupport;
using AgentFletch.Workers;
using static AgentFletch.DeliveryKind;

namespace AgentFletch.IntegrationTests;

public sealed partial class LinkedTests
{
    private async Task ClearInterruptedAsync()
    {
        var state = await State();
        Assert.Empty(state.Eligible);
        Assert.NotEmpty(state.Pending);
        var hold = Assert.Single(await _runner.InspectTaskEffectHoldsAsync(_root, Token));
        Assert.True(await _runner.ClearTaskEffectHoldAsync(hold, Guid.NewGuid(), Token));
    }

    [Fact]
    public async Task SqliteReopensEveryClarificationBoundary()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            Dictionary<string, object?> reply = [];
            using var a = new ScriptedChatClient(Assign(), Reply(reply), Say("summary"));
            using var b = new ScriptedChatClient(Ask(), Say("report"));
            _parent = new("a", "", a);
            var registry = new AgentRegistry([new(_parent, ["b"]), new(new AgentDefinition("b", "", b))]);
            async Task Open()
            {
                var store = await SqliteAgentStore.OpenAsync(folder.FullName, Token);
                _runner = AgentRunner.CreateLinked(store, registry, [new("a", "b")]);
                if (_root == default)
                    _root = (await _runner.CreateThreadAsync("a", Token)).Id;
                else
                    await _runner.AttachTaskRootAsync(_root, Token);
            }
            await Open();
            await Prompt();
            var start = await Next(Start);
            await Open();
            await Step(Start);
            var question = await Next(Question);
            Address(reply, question);
            await Open();
            await Step(Question);
            var answer = await Next(Answer);
            await Open();
            await Step(Answer);
            var result = await Next(Result);
            await Open();
            await Step(Result);
            await Open();
            foreach (var item in new[] { start, question, answer, result })
                Assert.Empty(await Deliver(item));
            Assert.Equal(4, (await State()).Receipts.Length);
            Assert.Equal(2, b.Requests.Length);
            Assert.Equal(3, a.Requests.Length);
        }
        finally { folder.Delete(true); }
    }
}
