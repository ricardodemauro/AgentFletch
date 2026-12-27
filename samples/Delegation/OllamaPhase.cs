using System.Text.Json;
using static PhaseA;

// Published context informs the estimate. Only the provider can determine billed input.
internal sealed record OllamaApproval(string ContextReference, int ContextEstimate, decimal? PriorReservedUsd,
    decimal InputPerMillion, decimal CachedPerMillion, decimal OutputPerMillion);

internal sealed class OllamaPhase
{
    internal const int MaxBytes = 4096;
    internal const int MaxInput = 30000; // Stop on unexpectedly large reported input for this tiny scenario.
    internal const decimal Reservation = 0.025m;
    internal const decimal Prior = 2 * Reservation;
    internal const int Samples = 6;
    private const int ContextTokens = 131072;
    private const decimal InputRate = 0.15m, CachedRate = 0.014m, OutputRate = 0.60m;
    internal static readonly Uri Completion = new("https://ollama.com/v1/chat/completions");
    private static readonly Uri Usage = new("https://ollama.com/api/usage?range=24h&scope=self&group_by=model");
    private static readonly Uri Balance = new("https://ollama.com/api/balance");
    private Snapshot? previous;

    internal static bool Approved(PhaseApproval route) =>
        route is { Model: OllamaModel, Slug: "ollama.com", Provider: "Ollama", ManagedHostPlaceholder: false } &&
        route.Evidence is
        {
            ContextEstimate: ContextTokens,
            InputPerMillion: InputRate, CachedPerMillion: CachedRate, OutputPerMillion: OutputRate
        } evidence &&
        evidence.PriorReservedUsd == route.Prior && !string.IsNullOrWhiteSpace(evidence.ContextReference) &&
        (ContextTokens * InputRate + route.MaxCompletion * OutputRate) / 1000000m <= route.Reserve;

    internal static bool Allowed(Uri url) => url.OriginalString == Completion.OriginalString ||
        url.OriginalString == Usage.OriginalString || url.OriginalString == Balance.OriginalString ||
        url.OriginalString == "https://ollama.com/api/tags";

    // Only the terminal, non-fixture transport gets the actual key. The SDK gets a dummy.
    internal static void Authenticate(HttpRequestMessage request)
    {
        var url = request.RequestUri!;
        Check(Allowed(url) && request.Method == (url == Completion ? HttpMethod.Post : HttpMethod.Get));
        var key = Environment.GetEnvironmentVariable("OLLAMA_API_KEY");
        Check(!string.IsNullOrWhiteSpace(key) && key.All(c => c is >= '!' and <= '~'));
        request.Headers.Authorization = new("Bearer", key);
    }

    private readonly record struct Counts(long Requests, long Input, long Cached, long Output, decimal Usd)
    {
        internal static Counts Read(JsonElement row)
        {
            var counts = new Counts(row.GetProperty("request_count").GetInt64(), row.GetProperty("input_tokens").GetInt64(),
                row.GetProperty("cached_input_tokens").GetInt64(), row.GetProperty("output_tokens").GetInt64(),
                PhaseStream.Amount(row.GetProperty("usage_usd")));
            Check(counts is { Requests: >= 0, Cached: >= 0, Output: >= 0 } && counts.Cached <= counts.Input);
            return counts;
        }

        internal Counts Difference(Counts before) => new(Requests - before.Requests, Input - before.Input,
            Cached - before.Cached, Output - before.Output, Usd - before.Usd);
    }

    private sealed record Snapshot(DateTimeOffset From, Counts Total, Counts ModelUsage, Dictionary<string, Counts> Others, decimal Purchased);

    private static async Task<Snapshot> Read(Func<Uri?, CancellationToken, Task<JsonElement>> get, CancellationToken token)
    {
        var usage = await get(Usage, token);
        Check(usage.GetProperty("scope").ValueEquals("self") && usage.GetProperty("range").ValueEquals("24h") &&
            usage.GetProperty("group_by").ValueEquals("model"));
        var totals = usage.GetProperty("totals");
        Check(!totals.TryGetProperty("remainder", out _));
        var groups = new Dictionary<string, Counts>(StringComparer.Ordinal);
        foreach (var row in totals.GetProperty("groups").EnumerateArray())
        {
            var name = row.GetProperty("model").GetString();
            Check(!string.IsNullOrWhiteSpace(name) && groups.TryAdd(name, Counts.Read(row)));
        }
        var total = Counts.Read(totals);
        Check(total == new Counts(groups.Values.Sum(c => c.Requests), groups.Values.Sum(c => c.Input),
            groups.Values.Sum(c => c.Cached), groups.Values.Sum(c => c.Output), groups.Values.Sum(c => c.Usd)));
        groups.Remove(OllamaModel, out var modelUsage);
        var balance = await get(Balance, token);
        var included = balance.GetProperty("included");
        Check(PhaseStream.Amount(included.GetProperty("balance_usd")) == 0 &&
            PhaseStream.Amount(included.GetProperty("allowance_usd")) == 0);
        return new(usage.GetProperty("from").GetDateTimeOffset(), total, modelUsage, groups,
            PhaseStream.Amount(balance.GetProperty("purchased").GetProperty("balance_usd")));
    }

    internal async Task Baseline(Func<Uri?, CancellationToken, Task<JsonElement>> get, int posts, CancellationToken token)
    {
        previous = await Read(get, token);
        Check(previous.Purchased >= posts * Reservation);
    }

    // Empirical allowance for a difference of two displayed USD snapshots.
    // No documented rounding mode. Require both positive observations to agree.
    internal static bool Matches(decimal estimate, decimal usage, decimal debit) =>
        usage > 0 && usage <= Reservation && usage == debit && Math.Abs(usage - estimate) <= 0.00001m;

    internal async Task<decimal> Correlate(Func<Uri?, CancellationToken, Task<JsonElement>> get,
        int input, int output, int? cached, Func<CancellationToken, Task> pause, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var before = previous!;
        Counts observed = default;
        decimal observedDebit = 0;
        for (int sample = 1; sample <= Samples; sample++)
        {
            if (sample > 1) await pause(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var after = await Read(get, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var delta = after.Total.Difference(before.Total);
            decimal debit = before.Purchased - after.Purchased;
            Check(before.Others.Count == after.Others.Count &&
                before.Others.All(p => after.Others.TryGetValue(p.Key, out var value) && p.Value == value));
            Check(before.From == after.From && delta == after.ModelUsage.Difference(before.ModelUsage) &&
                (observed == default || observed == delta) && (observedDebit == 0 || observedDebit == debit));
            // Only an unchanged meter can lag. Never rebase on a partial observation.
            Check(debit >= 0 && debit <= (input * InputRate + output * OutputRate) / 1000000m + 0.00001m);
            if (delta != default)
            {
                Check(delta.Requests == 1 && delta.Input == input && delta.Output == output &&
                    delta.Cached >= 0 && delta.Cached <= input && (cached == null || cached == delta.Cached));
                decimal expected = ((input - delta.Cached) * InputRate + delta.Cached * CachedRate + output * OutputRate) / 1000000m;
                Check(Matches(expected, delta.Usd, delta.Usd));
                if (debit != 0)
                {
                    Console.WriteLine(FormattableString.Invariant($"sample={sample} cached={delta.Cached} estimate_usd={expected} usage_delta_usd={delta.Usd} debit_usd={debit}"));
                    Check(Matches(expected, delta.Usd, debit));
                    previous = after;
                    return delta.Usd;
                }
            }
            observed = delta;
            observedDebit = debit;
            Console.WriteLine($"Accounting pending sample={sample}");
        }
        throw new InvalidDataException();
    }
}
