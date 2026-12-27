using System.Text.Json;
using AgentFletch;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;

internal static class Authoring
{
    internal const string Instructions = "Draft one instruction skill.";

    internal static readonly string Evidence = LoadEvidence();

    private static string LoadEvidence()
    {
        using var source = typeof(Authoring).Assembly.GetManifestResourceStream("search-contract.json")
            ?? throw new InvalidDataException();
        using var reader = new StreamReader(source);
        return """
            Host evidence from the packaged search_web tool. DDGS.text returns internal rows.
            The Python child emits an object with hits OR error. The agent receives an object
            with BOTH hits and error. Never show a bare array or string as the tool response.
            HTTP 200 with valid parsed hits is a positive fixture. HTTP 202 is a failure:
            a challenge marker means blocked, otherwise unexpected status. Never retry either.
            Under ## Example show the three synthetic values below in order (request, success,
            challenge), each in its own fenced json block. Preserve their JSON values exactly,
            omit the outer labels from the blocks. Explain them in your own words. Never cite
            the fixture as a real result. In ## Tests classify HTTP 200 and HTTP 202 explicitly.
            """ + "\n" + reader.ReadToEnd();
    }

    internal static AgentRegistry Bind(string root, string creatorRoot, IChatClient model,
        Func<ToolContext, ToolCallBlock, bool>? gate = null)
    {
        if (Directory.EnumerateFileSystemEntries(root).Any()) throw new InvalidDataException();
        var workspace = new AgentWorkspace(root);
        var write = FileSystemTools.Create(workspace, [new("draft", root, true)])
            .Single(t => t.Name == "write_file");
        var author = new AgentDefinition("author", Instructions, model, [write],
            new(maxModelCalls: 2, maxToolCalls: 1, timeout: TimeSpan.FromMinutes(5)),
            (context, call) => call.CallId == context.CallId && call.Name == "write_file" &&
                Permitted(call.Arguments) && (gate == null || gate(context, call)));
        return new AgentRegistry([
            new(author, allowedSkills: ["skill-creator"], skillRoot: creatorRoot, workspace: workspace),
            new(new AgentDefinition("guest", "Guest", model), skillRoot: creatorRoot)
        ]);
    }

    internal static bool Permitted(JsonElement fields) =>
        fields.ValueKind == JsonValueKind.Object && fields.EnumerateObject().Count() == 4 &&
        fields.TryGetProperty("root", out var root) && root.ValueEquals("draft") &&
        fields.TryGetProperty("path", out var path) && path.ValueEquals("SKILL.md") &&
        fields.TryGetProperty("mode", out var mode) && mode.ValueEquals("create") &&
        fields.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String;
}
