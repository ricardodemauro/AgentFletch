using AgentFletch;
using AgentFletch.Storage.Sqlite;
using AgentFletch.Tools.FileSystem;
using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

internal static class LocalHistoryCheck
{
    private static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException($"Local history check failed at line {line}.");
    }

    // Drop the entire original tool turn by context budget. A later ordinary
    // reply and its extractive summary still carry information from that file.
    internal static async Task Verify(string home, string root)
    {
        const string paraphrase = "Opening is the day after Monday.";
        const string prompt = "Continue.";
        static ChatScript Reply(string text) => new([new ChatResponseUpdate(ChatRole.Assistant, text)
            { FinishReason = ChatFinishReason.Stop }]);
        using var local = new ScriptedChatClient(
            new([new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("local-read", "read_file",
                new Dictionary<string, object?> { ["root"] = "manual", ["path"] = "README.md" })])
                { FinishReason = ChatFinishReason.ToolCalls }]),
            Reply(paraphrase + "\n" + new string('x', 3100)),
            Reply(paraphrase + "\n" + new string('y', 200)), Reply("Done."), Reply("Done."));
        var reader = FileSystemTools.Create(new(root), [new("manual", root)]).Single(t => t.Name == "read_file");
        AgentDefinition Definition(IChatClient client, bool summarize, int context = 2400) => new("local-history", "Local", client, [reader],
            limits: new(maxContextBytes: context),
            middleware: new() { ConversationSummary = summarize ? new(1, 128, _ => [0]) : null });
        var agent = Definition(local, false, 16384);
        var runner = new AgentRunner(await SqliteAgentStore.OpenExistingAsync(home, default));
        var thread = await runner.CreateThreadAsync(agent.Id);
        foreach (var text in new[] { "Read.", "Restate the opening day." })
            Require((await runner.RunAsync(agent, thread.Id, text)).Run.Status == RunStatus.Completed);

        Require(local.Requests.Length == 3 && local.Requests[2].Messages.Any(m => m.Role == ChatRole.Tool));
        // Use a smaller working window on reopen, identical for both destinations.
        var reopened = await SqliteAgentStore.OpenExistingAsync(home, default);
        var resumed = new AgentRunner(reopened);
        using var session = new CancellationTokenSource();
        using var cloud = new ScriptedChatClient(Reply("Should never be called."));
        var scope = new ReviewedReader.Scope(session.Token, agent.Id, Guid.NewGuid(),
            ReviewedReader.Destination.For(Gemini.FastRoute), Guid.NewGuid(), agent.SystemInstructions, prompt, "unapproved");
        foreach (var summarize in new[] { false, true })
        {
            Require((await resumed.RunAsync(Definition(local, summarize), thread.Id, prompt)).Run.Status == RunStatus.Completed);
            var history = local.Requests[^1].Messages;
            Require(history.All(m => m.Role != ChatRole.Tool && !m.Text.Contains("Tuesday")));
            var derived = history.Single(m => m.Role == ChatRole.Assistant && m.Text.Contains(paraphrase));
            Require(derived.Text.Contains("Partial assistant history") == summarize);
            foreach (var mode in new[] { "missing", "stale", "revoked", "fresh-context-only" })
            {
                ReviewedReader.Consent? consent = mode switch
                {
                    "missing" => null,
                    "stale" => new(scope with { Credential = Guid.NewGuid() }),
                    _ => new(scope)
                };
                try
                {
                    using var guarded = new ReviewedReader(scope, consent, _ => new(mode == "revoked" ? null : scope),
                        _ => new(true), () => throw new InvalidOperationException(), _ => cloud);
                    Require(mode is "revoked" or "fresh-context-only");
                    var definition = Definition(guarded, summarize);
                    guarded.Bind(definition);
                    await foreach (var _ in guarded.GetStreamingResponseAsync(history,
                        new() { Tools = [definition.ToolRegistry["read_file"].Declaration] })) { }
                    throw new InvalidOperationException("History was released.");
                }
                catch (UnauthorizedAccessException) when (mode is "missing" or "stale") { }
                catch (InvalidDataException) when (mode is "revoked" or "fresh-context-only") { }
                Require(cloud.Requests.IsEmpty);
            }
        }
        var saved = await reopened.ReadAsync(thread.Id, default);
        Require(saved.Runs.Length == 4 && saved.Invocations is [{ Result: { IsError: false } result }] &&
            result.Text.Contains(SingleReadCheck.FileText.Trim()) && saved.Messages.SelectMany(m => m.Content)
                .OfType<TextBlock>().Any(t => t.Text.StartsWith(paraphrase, StringComparison.Ordinal) && t.Text.Length > 200));
    }
}
