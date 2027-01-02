// The policy selects a limit for an already bound route. It cannot register a model.
// Non-default identities are part of the durable review owner, including in Workers.
internal sealed class CompletionBudget
{
    private const string Revision = "deepseek-v4.1-flash:1214";
    private const string Extended = "deepseek-1214-3072-v1";
    public static readonly CompletionBudget Standard = new("", 1536);
    internal static readonly CompletionBudget ReviewedFile = new("reviewed-file-v1:", ReviewedReader.MaxTokens);
    private static readonly CompletionBudget Flash = new("deepseek-1214-1536-v1:", Standard.Tokens);
    private static readonly CompletionBudget FlashExtended = new(Extended + ":", 3072);

    private CompletionBudget(string prefix, int tokens) => (Prefix, Tokens) = (prefix, tokens);
    public string Prefix { get; }
    public int Tokens { get; }

    public static CompletionBudget ForReviews(string? policy, ModelOption target)
    {
        if (target is { Provider: "Ollama", Model: Revision, Id: "v1/ollama/" + Revision })
        {
            if (policy == Extended) return FlashExtended;
            if (policy == null) return Flash;
        }
        if (policy == null && target is { Provider: "Ollama", Model: "gpt-oss:120b", Id: "v1/ollama/gpt-oss:120b" })
            return Standard;
        throw new InvalidOperationException("Unsupported review model or completion budget.");
    }
}
