using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.UnitTests;

public partial class ToolLoopTests
{
    [Fact]
    public async Task FixedDeclarationsLoadOnlyAllowedRecipesAndDoNotCarryGuidanceAcrossRuns()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "review-v1", "private-v2" })
                File.WriteAllText(root.CreateSubdirectory(name).FullName + "/SKILL.md", "Instructions for " + name);
            bool granted = true;
            static FunctionCallContent Load(string callId, string skill = "review-v1") =>
                new(callId, "load_skill", new Dictionary<string, object?> { ["skill_id"] = skill });
            var read = new Probe("read_file");
            using var model = new ScriptedChatClient(
                Round(new FunctionCallContent("list", "list_skills", new Dictionary<string, object?>())),
                Round(Load("first")), Round(Load("again"), Call("read", "read_file")),
                Round(Load("private", "private-v2"), Call("direct"), new FunctionCallContent("proxy", "call_tool",
                    new Dictionary<string, object?> { ["name"] = "echo", ["arguments"] = new { input = "x" } })),
                Answer(), Round(Load("revoked")), Answer());
            var registry = new AgentRegistry([new(new("lead", "base", model, [_tool, read]),
                allowedSkills: ["private-v2", "review-v1"])
            {
                OnDemand = new([new("review-v1", "Review a change"), new("private-v2", "Private title")],
                    (_, id) => granted && id == "review-v1")
            }], root.FullName);
            var lead = registry.Get("lead").Definition;
            var runner = new AgentRunner(_store);
            var thread = await runner.CreateThreadAsync(lead.Id, Token);
            var first = await runner.RunAsync(lead, thread.Id, "review", Token);
            Assert.Equal(RunStatus.Completed, first.Run.Status);
            Assert.Equal(7, first.Run.ToolCalls);
            var receipts = first.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>().ToArray();
            Assert.Equal([false, false, false, false, true, true, true], receipts.Select(r => r.IsError));
            Assert.Contains("Review a change", receipts[0].Text);
            Assert.DoesNotContain("Private", receipts[0].Text);
            Assert.DoesNotContain("Instructions", receipts[0].Text);
            Assert.Contains("Instructions for review-v1", receipts[1].Text);
            Assert.Equal(receipts[1].Text, receipts[2].Text);
            Assert.Empty(_tool.Calls);
            Assert.Equal("read", Assert.Single(read.Calls).CallId);
            granted = false;
            var second = await runner.RunAsync(lead, thread.Id, "again", Token);
            Assert.True(Assert.Single(second.Messages.SelectMany(m => m.Content).OfType<ToolResultBlock>()).IsError);
            Assert.All(model.Requests, request =>
            {
                Assert.Equal(["list_skills", "load_skill", "read_file", "call_tool"], request.Options!.Tools!.Select(t => t.Name));
                Assert.Contains("base\n\n## Skills", request.Messages[0].Text);
                Assert.DoesNotContain("call_tool", request.Messages[0].Text);
                Assert.DoesNotContain("Instructions for", request.Messages[0].Text);
            });
            Assert.DoesNotContain(model.Requests[^1].Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
                r => r.Result?.ToString()?.Contains("Instructions for") == true);
        }
        finally { root.Delete(true); }
    }
}
