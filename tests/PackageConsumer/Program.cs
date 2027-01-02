using System.Diagnostics;
using AgentFletch;
using AgentFletch.ChatFixture;
using AgentFletch.ChatFixtureTests;
using AgentFletch.Protocol;
using AgentFletch.Stdio;
using AgentFletch.Storage.Sqlite;
using Microsoft.Extensions.AI;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token = deadline.Token;
if (args is ["stdio", var endpoint, var directory, var id])
{
    using var connection = Loopback.Connect(new Uri(endpoint));
    using var client = Loopback.Adapt(connection);
    var database = await SqliteAgentStore.OpenAsync(directory, token);
    var lookup = new Lookup();
    var exit = await StdioHost.RunAsync(Dispatcher(database, client, lookup), Guid.Parse(id));
    return lookup.Calls == 1 ? exit : 1;
}

if (args is ["reject-child", var sessionPath, var child])
{
    var database = await SqliteAgentStore.OpenAsync(sessionPath, token);
    var childId = Guid.Parse(child);
    var snapshot = await database.ReadAsync(childId, token);
    if (snapshot.LinkedRootId == null || snapshot.LinkedRootId == childId)
        throw new InvalidDataException("Expected child thread.");
    using var offline = new HandoffClient();
    var dispatcher = new PiDispatcher(database, new(snapshot.Thread.AgentId, "", offline),
        new("openai-completions", "fixture", ChatServer.Model));
    try { await using var connection = await dispatcher.AttachAsync(childId, token); }
    catch (InvalidOperationException error) when (error.Message == "Incompatible session.")
    {
        Console.WriteLine($"Pi rejected {childId}");
        return 0;
    }
    throw new InvalidOperationException("Pi attached to child.");
}

CheckApi(typeof(AgentRunner), ["Microsoft.Extensions.AI.Abstractions"]);
CheckApi(typeof(AgentFletch.Workers.DelegationWorker), ["AgentFletch"]);
CheckApi(typeof(PiDispatcher), ["AgentFletch"]);
CheckApi(typeof(SqliteAgentStore), ["AgentFletch", "Microsoft.Data.Sqlite", "Microsoft.EntityFrameworkCore",
    "Microsoft.EntityFrameworkCore.Abstractions", "Microsoft.EntityFrameworkCore.Relational",
    "Microsoft.EntityFrameworkCore.Sqlite"]);

await CatalogComparison.VerifyAsync(token);
await MiddlewareMatrix.VerifyAsync(token);

const int repetitions = 10;
// One warm-up, ten timed, one denial, then one per transport.
var replies = Enumerable.Range(0, repetitions + 4)
    .SelectMany(_ => new Step[] { new(Reply.Tool), new(Reply.Text) });
await using var server = await ChatServer.StartAsync(replies, token);
using var http = Loopback.Connect(server.Endpoint);
using var model = Loopback.Adapt(http);

var registered = CreateAgent(model, new Lookup(), true);
var registry = new AgentRegistry([
    new(new("lead", "", model), allowedTargets: [registered.Id]),
    new(registered, workspace: new AgentWorkspace())
]);
if (!registry.TryResolveTarget("lead", registered.Id, out var resolved) ||
    resolved.Definition != registered || registry.TryResolveTarget(registered.Id, "lead", out _))
    throw new InvalidOperationException("Unexpected agent grant.");

var delegating = AgentRunner.CreateDelegating(new InMemoryAgentStore(), registry, [], [new("lead", registered.Id)]);
await using (var worker = new AgentFletch.Workers.DelegationWorker(delegating, 1))
{
    await worker.StartAsync(token);
    if (!(await worker.StopAsync(token)).UnresolvedRunIds.IsEmpty)
        throw new InvalidOperationException("Unexpected worker state.");
}

for (int i = 0; i <= repetitions + 1; i++)
{
    var allowed = i <= repetitions;
    var tool = new Lookup();
    var runner = new AgentRunner(new InMemoryAgentStore());
    var agent = CreateAgent(model, tool, allowed);
    var thread = await runner.CreateThreadAsync(agent.Id, token);
    var clockStart = Stopwatch.GetTimestamp();
    TimeSpan? first = null;
    string text = "";
    Run? run = null;
    TimeSpan elapsed = default;
    await foreach (var item in runner.StreamAsync(agent, thread.Id, "city", token))
    {
        if (item is TextDelta { Text.Length: > 0 } delta)
        {
            first ??= Stopwatch.GetElapsedTime(clockStart);
            text += delta.Text;
        }
        if (item is RunEnded end)
        {
            elapsed = Stopwatch.GetElapsedTime(clockStart);
            run = end.Result.Run;
        }
    }
    if (run is not { Status: RunStatus.Completed, ModelCalls: 2 } || text != "Hello world" ||
        first == null || tool.Calls != (allowed ? 1 : 0) || server.Requests.Length != 2 * (i + 1))
        throw new InvalidOperationException("Unexpected streaming run.");
    CheckReply(server, allowed);
    if (allowed && i > 0)
        Console.WriteLine(FormattableString.Invariant(
            $"run={i} tool_ms={Stopwatch.GetElapsedTime(clockStart, tool.Start).TotalMilliseconds:F3} text_ms={first.Value.TotalMilliseconds:F3} end_ms={elapsed.TotalMilliseconds:F3} model={run.ModelCalls} invoked={tool.Calls}"));
}
Console.WriteLine("Middleware denial paired with zero invocations.");

var path = args.Single();
var store = await SqliteAgentStore.OpenAsync(path, token);
using (var offline = new HandoffClient())
{
    var lead = new AgentDefinition("lead", "", offline);
    var specialist = new AgentDefinition("reviewer", "", offline);
    var agents = new AgentRegistry([new(lead, ["reviewer"]), new(specialist)]);
    var runner = new AgentRunner(store, agents, [new("lead", "reviewer")]);
    var thread = await runner.CreateThreadAsync("lead", token);
    var last = await runner.RunAsync(lead, thread.Id, "request review", token);
    var state = await (await SqliteAgentStore.OpenAsync(path, token)).ReadAsync(thread.Id, token);
    if (last.Run.Status != RunStatus.Completed || last.Run.ContinuationOf != state.Runs[1].Id ||
        state.Runs.Length != 3 || state.Thread.AgentId != "lead" || state.Thread.ActiveRunId != null ||
        state.Handoffs is not { Pending: null, Changes.Length: 2 } ||
        state.Messages.Count(m => m.Role == MessageRole.User) != 1)
        throw new InvalidOperationException("Unexpected same-thread handoff result.");
    Console.WriteLine("Transfer → immediate review → return via installed packages passed.");
}

var session = await new AgentRunner(store).CreateThreadAsync("fixture", token);
await Transport.Pipe(server.Endpoint, path, session.Id, token);

var reopened = await SqliteAgentStore.OpenAsync(path, token);
await CheckHistory(reopened, session.Id, 1, token);
CheckReply(server, true);
var socketTool = new Lookup();
await Transport.Socket(Dispatcher(reopened, model, socketTool), session.Id, token);
await CheckHistory(await SqliteAgentStore.OpenAsync(path, token), session.Id, 2, token);
CheckReply(server, true);
if (socketTool.Calls != 1 || server.Requests.Length != 2 * (repetitions + 4))
    throw new InvalidOperationException("Unexpected transport calls.");
Console.WriteLine("stdio → SQLite restart → WebSocket → reopen passed.");
return 0;

static void CheckApi(Type entryPoint, string[] allowed)
{
    var assembly = entryPoint.Assembly;
    var dependencies = assembly.GetReferencedAssemblies().Select(a => a.Name!)
        .Where(name => !name.StartsWith("System.", StringComparison.Ordinal)).ToArray();
    if (dependencies.Except(allowed).Any())
        throw new InvalidOperationException($"Unexpected references from {entryPoint}: {string.Join(", ", dependencies)}");
    Console.WriteLine($"{assembly.GetName().Name} exports: {string.Join(", ", assembly.GetExportedTypes().Select(t => t.Name).Order())}");
}

static PiDispatcher Dispatcher(IQueuedAgentStore store, IChatClient model, Lookup tool) =>
    new(store, CreateAgent(model, tool, true), new("openai-completions", "fixture", ChatServer.Model));

static AgentDefinition CreateAgent(IChatClient model, Lookup tool, bool allowed) =>
    new("fixture", "", model, [tool], limits: new(2, 1, TimeSpan.FromSeconds(10)),
        middleware: new(tool: [(context, next, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (allowed && context.Call.Name == "lookup")
                next();
            return default;
        }]));

static void CheckReply(ChatServer server, bool allowed)
{
    var reply = server.Requests[^1].GetProperty("messages").EnumerateArray().Last();
    if (reply.GetProperty("tool_call_id").GetString() != "call_fixture" ||
        reply.GetProperty("content").GetString() != (allowed ? "\"Peru\"" : "Tool request rejected."))
        throw new InvalidOperationException("Unexpected tool result on HTTP.");
}

static async Task CheckHistory(SqliteAgentStore store, Guid id, int count, CancellationToken token)
{
    var snapshot = await store.ReadAsync(id, token);
    if (snapshot.Thread.ActiveRunId != null || snapshot.Runs.Length != count ||
        snapshot.Messages.Length != count * 4 || snapshot.Invocations.Length != count ||
        snapshot.Invocations.Any(i => i.Status != InvocationStatus.Succeeded) ||
        snapshot.Runs.Any(r => r is not { Status: RunStatus.Completed, ModelCalls: 2, ToolCalls: 1 }))
        throw new InvalidOperationException("Inconsistent SQLite history.");
}

file sealed record Query(string City);

file sealed class Lookup : ITool<Query, string>
{
    public string Name => "lookup";
    public string Description => "Look up a country.";
    public int Calls;
    public long Start;

    public ValueTask<string> ExecuteAsync(Query input, ToolContext context, CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref Start, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref Calls);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(input.City == "Lima" ? "Peru" : "unknown");
    }
}

file sealed class HandoffClient : IChatClient
{
    private int _calls;
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        if (++_calls == 3)
        {
            yield return new(ChatRole.Assistant, "done") { FinishReason = ChatFinishReason.Stop };
            yield break;
        }
        var action = _calls == 1 ? "transfer_to_agent" : "return_to_agent";
        if (options?.Tools?.Single().Name != action)
            throw new InvalidOperationException("Wrong control exposed.");
        Dictionary<string, object?> args = new()
        {
            ["brief"] = new
            {
                objective = "review",
                relevantContext = "local",
                priorDecisions = "none",
                constraints = "offline",
                expectedResult = "reply"
            }
        };
        if (_calls == 1)
            args["targetId"] = "reviewer";
        yield return new(ChatRole.Assistant, [new FunctionCallContent("call", action, args)])
        { FinishReason = ChatFinishReason.ToolCalls };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;
    public void Dispose() { }
}
