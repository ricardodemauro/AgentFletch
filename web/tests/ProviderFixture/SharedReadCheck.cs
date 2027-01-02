using System.Net;
using System.Text;
using System.Text.Json;
using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using Microsoft.Extensions.AI;

// No sockets or real account. A fresh read grant and a separate explicit disclosure
// for the same saved revision, never a conversion of the loopback approval.
internal static class SharedReadCheck
{
    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"Shared reader assertion failed at line {line}.");
    }

    private sealed class Receiver(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }

    internal static async Task Verify(string home, string root, AgentRevision row, JsonElement declaration)
    {
        foreach (var scenario in new[] { "ok", "no-read", "rotated", "export", "revoke", "late", "signature", "receipt", "history" })
        {
            Console.WriteLine("Synthetic second adapter: " + scenario);
            await Run(home, root, row, declaration, scenario);
        }
    }

    private static async Task Run(string home, string root, AgentRevision row, JsonElement declaration, string scenario)
    {
        using var owner = new CancellationTokenSource();
        using var slots = new SemaphoreSlim(1);
        var store = await SqliteAgentStore.OpenExistingAsync(home, default);
        var target = ReviewedReader.Destination.For(Gemini.FastRoute);
        var credential = Guid.NewGuid();
        var model = new SingleRead.Model(target.Model, null, credential) { HostedRoute = target.Route };
        var digest = Document.Hash(Encoding.UTF8.GetBytes(SingleReadCheck.FileText));
        var system = new AgentIdentity(row.Id.ToString("N"), row.Name).Compose(row.Instructions);
        var receipt = ReadTicket.Receipt(SingleReadCheck.FileText, digest);
        var approved = new ReviewedReader.Scope(owner.Token, row.Binding, Guid.NewGuid(), target, credential,
            system, SingleReadCheck.Question, receipt);
        if (scenario == "receipt") approved = approved with { Receipt = "other" };
        if (scenario == "history") approved = approved with { Question = "other" };
        var current = approved;
        using var pin = new SingleRead(root, new(row, model, SingleReadCheck.Question, digest), owner.Token, TimeProvider.System);
        int headers = 0, bodies = 0;
        bool read = scenario != "no-read", share = true;
        async ValueTask<ReviewedReader.Scope?> Check(CancellationToken ct) =>
            read && share && await pin.CurrentAsync(store, ct) ? current : null;

        const string answer = "Tuesday (README.md, line 1).";
        async Task<HttpResponseMessage> Receive(HttpRequestMessage request, CancellationToken token)
        {
            ++headers;
            Require(request.RequestUri!.OriginalString == target.Endpoint &&
                request.Headers.GetValues("x-goog-api-key").Single() == "synthetic-only");
            if (headers == 2 && scenario == "revoke") share = false;
            var body = await request.Content!.ReadAsByteArrayAsync(token);
            ++bodies;
            using var doc = JsonDocument.Parse(body);
            var payload = doc.RootElement;
            var turns = payload.GetProperty("contents");
            Require(body.Length <= 16384 && payload.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32() == 512 &&
                payload.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").ValueEquals(system) &&
                turns[0].GetProperty("parts")[0].GetProperty("text").ValueEquals(SingleReadCheck.Question));
            if (headers == 1)
            {
                var tools = payload.GetProperty("tools")[0].GetProperty("functionDeclarations");
                Require(turns.GetArrayLength() == 1 && tools.GetArrayLength() == 1 &&
                    tools[0].GetProperty("name").ValueEquals("read_file") &&
                    tools[0].GetProperty("description").ValueEquals(declaration.GetProperty("description").GetString()) &&
                    JsonElement.DeepEquals(tools[0].GetProperty("parametersJsonSchema"), declaration.GetProperty("parameters")));
            }
            else
            {
                var result = turns[2].GetProperty("parts")[0].GetProperty("functionResponse");
                Require(headers == 2 && turns.GetArrayLength() == 3 && result.GetProperty("id").ValueEquals("r1") &&
                    result.GetProperty("response").GetProperty("output").ValueEquals(receipt));
                if (scenario == "late") read = false;
            }
            object part = headers == 1
                ? new
                {
                    functionCall = new { name = "read_file", id = "r1", args = new { path = "README.md" } },
                    thoughtSignature = scenario == "signature" ? new string('a', 18000) : "YWJj"
                }
                : new { text = answer };
            var response = new
            {
                modelVersion = target.Model,
                candidates = new[] { new { content = new { role = "model", parts = new[] { part } }, finishReason = "STOP" } }
            };
            return new(HttpStatusCode.OK) { Content = new StringContent("data: " + JsonSerializer.Serialize(response) + "\n\n", Encoding.UTF8, "text/event-stream") };
        }

        ReviewedReader Client(ReviewedReader.Scope selection, ReviewedReader.Consent? consent) => new(selection,
            consent, Check, _ => new(true), () => new Receiver(Receive),
            transport => new Gemini(new(target.Route, "Google", target.Model, "Fast", true), "synthetic-only",
                slots, transport, owner.Token, allowFunction: true, reviewedRead: true));

        var permission = new ReviewedReader.Consent(approved);
        if (scenario == "ok")
        {
            using var stranger = new CancellationTokenSource();
            foreach (var changed in new[] { approved with { Owner = stranger.Token }, approved with { Binding = "other" },
                approved with { Export = Guid.NewGuid() }, approved with { Credential = Guid.NewGuid() },
                approved with { Target = ReviewedReader.Destination.For(LoopbackOllama.Route) } })
            {
                try { using var wrong = Client(changed, permission); throw new InvalidOperationException(); }
                catch (UnauthorizedAccessException) { }
            }
            var altered = approved with { Target = target with { Endpoint = "https://invalid.invalid" } };
            try { using var wrong = Client(altered, new(altered)); throw new InvalidOperationException(); }
            catch (UnauthorizedAccessException) { }
            try { using var missing = Client(approved, null); throw new InvalidOperationException(); }
            catch (UnauthorizedAccessException) { }
            var textOnly = approved with { Target = ReviewedReader.Destination.For(SessionProvider.Route) };
            try { using var wrong = Client(textOnly, new(textOnly)); throw new InvalidOperationException(); }
            catch (NotSupportedException) { }
        }
        using var client = Client(approved, permission);
        try { using var replay = Client(approved, permission); throw new InvalidOperationException(); }
        catch (UnauthorizedAccessException) { }
        ValueTask<SingleRead.Model?> Resolve(ModelContext context, CancellationToken token)
        {
            if (context.CallNumber == 2)
            {
                if (scenario == "rotated") current = approved with { Credential = Guid.NewGuid() };
                if (scenario == "export") current = approved with { Export = Guid.NewGuid() };
            }
            return new(model);
        }
        var run = await pin.RunAsync(store, owner.Token, pin.Pending, () => (model, client), default, Resolve, client.Bind);
        var reopened = await SqliteAgentStore.OpenExistingAsync(home, default);
        var state = await reopened.ReadAsync(run.Run.ThreadId, default);
        Require(state.Runs is [var durable] && durable.Id == run.Run.Id && state.Thread.ActiveRunId == null &&
            state.PendingInputs.IsEmpty && (durable.Status == RunStatus.Completed) == (scenario == "ok"));
        Require(state.Messages.SelectMany(m => m.Content).OfType<TextBlock>().Any(b => b.Text == answer) == (scenario == "ok"));
        var expected = scenario switch { "ok" or "late" => 2, "history" or "no-read" => 0, _ => 1 };
        Require(bodies == expected && headers == (scenario == "revoke" ? 2 : expected));
        Require(expected == 0 ? state.Invocations.IsEmpty : state.Invocations is
            [{ Status: InvocationStatus.Succeeded, Call.CallId: "r1", Result: { CallId: "r1", IsError: false } result }]
            && result.Text == receipt);
    }
}
