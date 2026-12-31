using System.Text.Json;
using AgentFletch;
using Microsoft.Extensions.AI;

if (args is ["--ollama-retrieve"]) return await OllamaRetrieval.Run();

bool ollamaFixture = args is ["--ollama-fixture"];
if (!ollamaFixture && args.Length != 0 && (args is not ["--live", var path] || !Path.IsPathFullyQualified(path)))
{
    Console.Error.WriteLine("Usage: SearchWeb [--ollama-fixture | --ollama-retrieve | --live /absolute/path/to/venv/bin/python]");
    return 2;
}

var transport = args.Length == 2 ? SearchTransport.FromHost(args[1]) : null;
if (args.Length == 2 && transport == null)
{
    Console.Error.WriteLine("Required HTTPS_PROXY or SSL_CERT_FILE missing, conflicting or invalid.");
    return 2;
}

using var stop = new CancellationTokenSource();

const string query = OllamaRetrieval.Query;
var root = Path.Combine(AppContext.BaseDirectory, "skills");
var skill = File.ReadAllText(Path.Combine(root, "search-web", "SKILL.md"));
if (ollamaFixture)
    await OllamaFixture.VerifyAsync(query);
var fixture = ollamaFixture ? new OllamaFixture(query) : null;
using var ollama = fixture == null ? null : new OllamaSearchTool(query, fixture);
SearchTool tool = ollama is null ? new DdgsSearchTool(query, transport) : ollama;
using var researcher = new MockChat(skill, true);
using var guest = new MockChat(new AgentIdentity("guest", "guest").Compose("Research"), false);
var registry = new AgentRegistry([
    new(new("researcher", "Research", researcher, [tool], limits: new(maxToolCalls: 2)), allowedSkills: ["search-web"])
    {
        OnDemand = new([new("search-web", "Public documentation") { DeferredTools = ["search_web"] }])
        { MayDisclose = (_, _) => true }
    },
    new(new("guest", "Research", guest))
], root);
var runner = new AgentRunner(new InMemoryAgentStore());

var mode = ollamaFixture ? "offline Ollama HTTP fixture" : transport == null ? "offline fixture" : "live DDGS";
Console.WriteLine($"Mock model | {mode} | {query}");
await Run("guest", query, "Tool request rejected.");
await Run("researcher", new string('x', 161), "Tool request rejected.");
await Run("researcher", query, "Tool request rejected.", 4);
if (tool.Calls != 0)
    throw new InvalidOperationException("Rejected calls reached the tool.");

if (args.Length == 0)
{
    researcher.Limit = 3;
    researcher.Repeat = true;
    var thread = await runner.CreateThreadAsync("researcher");
    var repeat = await runner.RunAsync(registry.Get("researcher").Definition, thread.Id, query);
    if (repeat.Run.Failure != RunFailure.Limit || repeat.Run.ModelCalls != 3 || tool.Calls != 1)
        throw new InvalidOperationException("Repeated search was not stopped before dispatch.");
    researcher.Repeat = false;
    Console.WriteLine("Repeat blocked after one dispatch.");
}

var previousCalls = tool.Calls;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
string answer;
try
{
    answer = await Run("researcher", query, null);
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}
if (stop.IsCancellationRequested)
    return 130;
if (tool.Calls != previousCalls + 1 || (args.Length == 0 && answer != "Offline example https://example.org/docs"))
    throw new InvalidOperationException("Unexpected search result.");
if (fixture != null && (fixture.Calls != 1 || answer != "Synthetic guide https://example.org/guide"))
    throw new InvalidOperationException("Unexpected Ollama fixture result.");
return researcher.Failed ? 1 : 0;

async Task<string> Run(string id, string text, string? expected, int limit = 3)
{
    var agent = registry.Get(id).Definition;
    var model = (MockChat)agent.Model;
    model.Limit = limit;
    var thread = await runner.CreateThreadAsync(id);
    var result = await runner.RunAsync(agent, thread.Id, text, stop.Token);
    if (result.Run.Status == RunStatus.Cancelled && stop.IsCancellationRequested)
        return "";
    if (result.Run.Status != RunStatus.Completed || result.Run.ModelCalls != (id == "guest" ? 2 : 3) ||
        result.Messages[^1].Content.Single() is not TextBlock final ||
        (expected != null && final.Text != expected))
        throw new InvalidOperationException($"Unexpected {id} run: {result.Run.Status}");
    Console.WriteLine($"{id} | length={text.Length} limit={limit} | {final.Text}");
    return final.Text;
}

// Deliberately try even an undeclared tool. Only the runner may dispatch it.
internal sealed class MockChat(string expectedSystem, bool allowed) : IChatClient
{
    public bool Repeat { get; set; }
    public int Limit { get; set; }
    public bool Failed { get; private set; }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var history = messages.ToArray();
        var system = history.Single(m => m.Role == ChatRole.System).Text;
        if ((allowed ? system.Contains(expectedSystem, StringComparison.Ordinal) : system != expectedSystem) ||
            !(options?.Tools ?? []).Select(t => t.Name).SequenceEqual(allowed ? ["list_skills", "load_skill", "call_tool"] : Array.Empty<string>()))
            throw new InvalidOperationException("Unexpected skill or tool grant.");

        static Task<ChatResponse> Call(FunctionCallContent call) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [call]))
            { FinishReason = ChatFinishReason.ToolCalls });
        if (allowed && history[^1].Role == ChatRole.User)
            return Call(new("recipe", "load_skill", new Dictionary<string, object?> { ["skill_id"] = "search-web" }));

        var result = history[^1].Contents.Single() as FunctionResultContent;
        if (result?.CallId == "recipe")
        {
            var recipe = JsonElement.Parse((string)result.Result!);
            if (!recipe.GetProperty("instructions").ValueEquals(expectedSystem) ||
                !recipe.GetProperty("tools").EnumerateArray().Single().GetProperty("name").ValueEquals("search_web"))
                throw new InvalidOperationException("Unexpected disclosure.");
        }
        if (result == null || result.CallId == "recipe" || Repeat)
            return Call(new(result?.CallId == "lookup" ? "again" : "lookup", "call_tool",
                new Dictionary<string, object?>
                {
                    ["name"] = "search_web",
                    ["arguments"] = new { query = history.Single(m => m.Role == ChatRole.User).Text, limit = Limit }
                }));

        var text = (string)result.Result!;
        if (allowed && JsonElement.Parse(text).TryGetProperty("code", out var code))
        {
            if (!code.ValueEquals("invalid_arguments") || JsonElement.Parse(text).GetProperty("executed").GetBoolean())
                throw new InvalidOperationException("Incorrect refusal.");
            text = "Tool request rejected.";
        }
        if (text != "Tool request rejected.")
        {
            var reply = JsonSerializer.Deserialize<SearchResult>(text, JsonSerializerOptions.Web)!;
            Failed = reply.Error != null;
            Console.WriteLine($"search_web | {text}");
            text = reply.Error ?? string.Join("\n", reply.Hits.Select(hit => $"{hit.Title} {hit.Url}"));
        }
        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))
        { FinishReason = ChatFinishReason.Stop });
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        foreach (var update in response.ToChatResponseUpdates())
            yield return update;
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
