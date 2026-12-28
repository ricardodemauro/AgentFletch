using AgentFletch;
using AgentFletch.Protocol;
using AgentFletch.Storage.Sqlite;

// A route includes the upstream selection, not just the marketing model name.
// Bump the version instead of repurposing a saved route or instruction set.
internal record ModelOption(string Id, string Provider, string Model, string Label, bool Configured);
internal record Binding(string Id, string Agent, ModelOption? Model, PiDispatcher? Dispatcher);

internal sealed class Models
{
    public const string Assistant = "Assistant", Editor = "Editor";
    public static readonly string[] Agents = ["Outline", "Echo", Reviews.Label, Plans.Label, Plans.BackgroundLabel, Assistant, Editor];
    public List<ModelOption> Options { get; } = [];
    public Dictionary<string, Binding> Bindings { get; } = new();

    public Models(SqliteAgentStore store, Func<HttpMessageHandler> transport)
    {
        foreach (var id in new[] { "Outline", "Echo" })
            Bindings.Add(id, new(id, id, null, new PiDispatcher(store,
                new AgentDefinition(id, "", id == "Echo" ? new EchoClient() : new OutlineClient()),
                new PiModel("local", "mock", id))));

        var slots = new SemaphoreSlim(2);
        Add("Ollama", "kimi-k2.7-code", "Kimi K2.7 Code", "ollama", "OLLAMA_API_KEY");
        Add("Ollama", "gpt-oss:120b", "GPT-OSS 120B", "ollama", "OLLAMA_API_KEY");
        Add("OpenRouter", "openai/gpt-oss-120b", "GPT-OSS 120B", "openrouter/coreweave/fp4", "OPENROUTER_API_KEY");

        void Add(string provider, string model, string label, string route, string variable)
        {
            var key = Environment.GetEnvironmentVariable(variable);
            var configured = key is { Length: > 0 and <= 4096 } && key.All(c => c is >= '!' and <= '~');
            var option = new ModelOption($"v1/{route}/{model}", provider, model, label, configured);
            Options.Add(option);
            var client = configured ? new ProviderClient(option, key!, slots, transport) : null;
            Bind(Assistant, "Answer the user's questions clearly and accurately. State important uncertainties.");
            Bind(Editor, "Edit the user's writing for clarity. Preserve facts and voice. Return the revision first.");

            void Bind(string agent, string instructions)
            {
                var id = $"{agent}/{option.Id}";
                var limits = new RunLimits(maxModelCalls: 1, maxToolCalls: 0, timeout: TimeSpan.FromSeconds(90),
                    maxInputChars: 4000, maxContextBytes: 32768, maxResponseChars: 16384,
                    maxQueuedInputs: 4, maxQueuedRuns: 4);
                var dispatcher = client == null ? null : new PiDispatcher(store,
                    new AgentDefinition(id, instructions, client, limits: limits),
                    new PiModel("openai-completions", provider, model));
                Bindings.Add(id, new(id, agent, option, dispatcher));
            }
        }
    }
}
