using System.Text.Json;

namespace AgentFletch.UnitTests;

public class AgentMessageTests
{
    private readonly Guid _threadId = Guid.NewGuid();
    private readonly Guid _runId = Guid.NewGuid();
    private readonly DateTimeOffset _created = new(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));

    [Fact]
    public void MixedAssistantContentRetainsOrderAndCorrelatesResultsById()
    {
        AgentMessage assistant;
        AgentMessage success;
        using (var document = JsonDocument.Parse("""[{"city":"Paris"},{"city":"Rome"},{"degrees":18}]"""))
        {
            var values = document.RootElement;
            var blocks = new List<MessageBlock>
            {
                new TextBlock("Checking Paris."),
                new ToolCallBlock("a", "weather", values[0]),
                new TextBlock("And Rome."),
                new ToolCallBlock("b", "weather", values[1])
            };
            assistant = new AgentMessage(_threadId, _runId, 41, _created, MessageRole.Assistant, blocks);
            blocks.Clear();
            success = new AgentMessage(_threadId, _runId, 42, _created, MessageRole.Tool,
                [new ToolResultBlock("a", "weather", "18 C", false, values[2])]);
        }

        var error = new AgentMessage(_threadId, _runId, 43, _created, MessageRole.Tool,
            [new ToolResultBlock("b", "weather", "Denied", true)]);
        var history = new[] { assistant, success, error };
        Assert.Equal([41L, 42L, 43L], history.Select(message => message.Ordinal));
        Assert.All(history, message =>
        {
            Assert.Equal(_threadId, message.ThreadId);
            Assert.Equal(_runId, new MessageEnded(message).RunId);
            Assert.True(_created.ToUniversalTime().EqualsExact(message.CreatedUtc));
        });
        Assert.Collection(assistant.Content,
            block => Assert.Equal("Checking Paris.", Assert.IsType<TextBlock>(block).Text),
            block => Assert.Equal("a", Assert.IsType<ToolCallBlock>(block).CallId),
            block => Assert.Equal("And Rome.", Assert.IsType<TextBlock>(block).Text),
            block => Assert.Equal("b", Assert.IsType<ToolCallBlock>(block).CallId));

        var calls = assistant.Content.OfType<ToolCallBlock>().ToDictionary(call => call.CallId);
        var result = Assert.IsType<ToolResultBlock>(Assert.Single(success.Content));
        var rejection = Assert.IsType<ToolResultBlock>(Assert.Single(error.Content));
        Assert.Equal("weather", calls[result.CallId].Name);
        Assert.Equal("Paris", calls[result.CallId].Arguments.GetProperty("city").GetString());
        Assert.False(result.IsError);
        Assert.Equal(18, result.Details!.Value.GetProperty("degrees").GetInt32());
        Assert.Equal("Rome", calls[rejection.CallId].Arguments.GetProperty("city").GetString());
        Assert.True(rejection.IsError);
        Assert.Equal("Denied", rejection.Text);
    }

    [Fact]
    public void RejectsIncompleteCallsDuplicateIdsAndMixedRoles()
    {
        var args = JsonSerializer.SerializeToElement(new { id = 1 });
        var call = new ToolCallBlock("a", "lookup", args);
        var result = new ToolResultBlock("a", "lookup", "ok", false);
        Assert.Throws<ArgumentException>(() => new ToolCallBlock("", "lookup", args));
        Assert.Throws<ArgumentException>(() => new ToolCallBlock("a", "lookup", default));
        Assert.Throws<ArgumentException>(() => new ToolCallBlock("a", "lookup", JsonSerializer.SerializeToElement("partial")));
        Assert.Throws<ArgumentException>(() => new AgentMessage(_threadId, _runId, 0, _created, MessageRole.Assistant, [call, call]));
        Assert.Throws<ArgumentException>(() => new AgentMessage(_threadId, _runId, 0, _created, MessageRole.Assistant, [result]));
        Assert.Throws<ArgumentException>(() => new AgentMessage(_threadId, _runId, 0, _created, MessageRole.Tool, [call]));
        Assert.Throws<ArgumentException>(() => new AgentMessage(_threadId, _runId, 0, _created, MessageRole.User, [call]));
    }
}
