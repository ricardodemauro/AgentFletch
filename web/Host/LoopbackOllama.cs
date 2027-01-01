using System.Text.Json;

// Inventory is a consistency check, never an attestation of daemon settings.
internal static class LoopbackOllama
{
    internal const string Model = "llama3.2:1b";
    internal const string Route = "v1/loopback-ollama/" + Model;
    private const string Endpoint = "http://127.0.0.1:11434";
    internal const string Chat = Endpoint + "/v1/chat/completions";

    internal static async Task<string?> Inventory(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var client = new HttpClient(ProviderClient.Transport(true)) { MaxResponseContentBufferSize = 262144 };
        try
        {
            using var response = await client.GetAsync(Endpoint + "/api/tags", timeout.Token);
            if (response.StatusCode != System.Net.HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "application/json") return null;
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            string? digest = null;
            foreach (var entry in body.RootElement.GetProperty("models").EnumerateArray())
            {
                var name = entry.GetProperty("name").GetString();
                var model = entry.GetProperty("model").GetString();
                if (!string.Equals(name, Model, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(model, Model, StringComparison.OrdinalIgnoreCase)) continue;
                if (digest != null || name != Model || model != Model ||
                    entry.EnumerateObject().Any(p => p.Name is not ("name" or "model" or "digest" or "size" or "modified_at" or "details" or "capabilities")) ||
                    entry.GetProperty("size").GetInt64() <= 0) return null;
                var details = entry.GetProperty("details");
                if (!details.GetProperty("format").ValueEquals("gguf") ||
                    !details.GetProperty("family").ValueEquals("llama") ||
                    details.EnumerateObject().Any(p => p.Name is not ("parent_model" or "format" or "family" or "families" or "parameter_size" or "quantization_level" or "context_length" or "embedding_length")))
                    return null;
                digest = entry.GetProperty("digest").GetString();
                if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower)) return null;
            }
            return digest;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or FormatException or OperationCanceledException or IOException)
        {
            return null;
        }
    }
}
