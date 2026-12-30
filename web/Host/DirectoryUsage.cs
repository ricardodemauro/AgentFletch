using System.Text.Json;
using AgentFletch;

// Private numeric observations, never a billing ledger. Derive membership from
// authorized journal runs, never a filename or ID supplied by the browser.
internal sealed record DirectoryUsage(int Input, int Output, int? Cached, int Bytes)
{
    private bool Valid(CompletionBudget budget) => Input is > 0 and <= 131072 && Output > 0 && Output <= budget.Tokens &&
        (Cached == null || Cached >= 0 && Cached <= Input) && Bytes is > 0 and <= 65536;

    public static DirectoryUsage Parse(JsonElement value, int bytes, CompletionBudget budget)
    {
        var usage = new DirectoryUsage(value.GetProperty("prompt_tokens").GetInt32(),
            value.GetProperty("completion_tokens").GetInt32(),
            value.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind != JsonValueKind.Null &&
                details.TryGetProperty("cached_tokens", out var cached) ? cached.GetInt32() : null, bytes);
        if (!usage.Valid(budget) || value.GetProperty("total_tokens").GetInt32() != usage.Input + usage.Output)
            throw new InvalidDataException();
        return usage;
    }

    private static string PathFor(string directory, Guid run, int number) =>
        Path.Combine(directory, $"{run:N}-{number}.usage");

    public void Save(string directory, Guid run, int number)
    {
        var path = PathFor(directory, run, number);
        using (var file = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(file, this);
        File.Move(path + ".tmp", path);
    }

    public static object Summary(string directory, ThreadSnapshot state)
    {
        long input = 0, output = 0, bytes = 0;
        long? cached = 0;
        int reported = 0;
        bool complete = true;
        foreach (var run in state.Runs)
        {
            complete &= run.Status == RunStatus.Completed;
            for (int number = 1; number <= run.ModelCalls; number++)
            {
                var path = PathFor(directory, run.Id, number);
                try
                {
                    if (new FileInfo(path) is { Exists: true, LinkTarget: null, Length: <= 256 } &&
                        JsonSerializer.Deserialize<DirectoryUsage>(File.ReadAllBytes(path)) is { } usage &&
                        usage.Valid(CompletionBudget.Standard))
                    {
                        input += usage.Input;
                        output += usage.Output;
                        cached += usage.Cached;
                        bytes += usage.Bytes;
                        reported++;
                        continue;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
                complete = false;
            }
        }
        return new
        {
            receipts = state.Invocations.Count(i => i.Status == InvocationStatus.Succeeded),
            reported,
            complete,
            input,
            output,
            bytes,
            cached
        };
    }
}
