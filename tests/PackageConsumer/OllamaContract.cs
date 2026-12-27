using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using static PhaseA;

// Test only. This terminal handler has no network transport or configuration.
internal sealed class OllamaContract : HttpMessageHandler
{
    private const string CloudModel = "gemma4:31b";
    private const string Usage = "/api/usage?range=24h&scope=self&group_by=model";
    private const string Balance = "/api/balance";
    private int posts;

    internal static async Task Verify()
    {
        var mock = new OllamaContract();
        using var http = new HttpClient(mock) { BaseAddress = new("https://ollama.com") };
        using var client = new ChatClient(CloudModel, new ApiKeyCredential("fixture-only"), new OpenAIClientOptions
        {
            Endpoint = new(http.BaseAddress, "/v1"),
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        }).AsIChatClient();
        var before = await http.GetFromJsonAsync<JsonElement>(Usage);
        var funds = await http.GetFromJsonAsync<JsonElement>(Balance);
        var reply = await client.GetStreamingResponseAsync("Describe the shipment.", new ChatOptions { MaxOutputTokens = 512 })
            .ToChatResponseAsync();
        Check(mock.posts == 1 && reply.Text == "In transit." && reply.ModelId == CloudModel &&
            reply.Usage is { InputTokenCount: 20, OutputTokenCount: 4, TotalTokenCount: 24 });
        var after = await http.GetFromJsonAsync<JsonElement>(Usage);
        var remaining = await http.GetFromJsonAsync<JsonElement>(Balance);
        Check(Reconciled(before, after, funds, remaining));
        Check(!Reconciled(before, before, funds, remaining) && !Reconciled(before, after, funds, funds));
        Console.WriteLine("Offline Ollama SDK and synthetic usage/balance checks passed");
    }

    private static bool Reconciled(JsonElement before, JsonElement after, JsonElement funds, JsonElement remaining)
    {
        if (!before.GetProperty("scope").ValueEquals("self") || !after.GetProperty("scope").ValueEquals("self"))
            return false;
        decimal Delta(string name) => after.GetProperty("totals").GetProperty(name).GetDecimal() -
            before.GetProperty("totals").GetProperty(name).GetDecimal();
        decimal Debit(string name) => funds.GetProperty(name).GetProperty("balance_usd").GetDecimal() -
            remaining.GetProperty(name).GetProperty("balance_usd").GetDecimal();
        var group = after.GetProperty("totals").GetProperty("groups").EnumerateArray().Single();
        var cached = Delta("cached_input_tokens");
        var expected = ((20 - cached) * 0.14m + cached * 0.05m + 4 * 0.40m) / 1000000m;
        return group.GetProperty("model").ValueEquals(CloudModel) && Delta("request_count") == 1 &&
            Delta("input_tokens") == 20 && Delta("output_tokens") == 4 && cached is >= 0 and <= 20 &&
            Delta("usage_usd") == expected && Debit("included") == expected && Debit("purchased") == 0;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Check(request.RequestUri is { Scheme: "https", Host: "ollama.com", Port: 443 });
        if (request.Method == HttpMethod.Get)
        {
            var counters = new
            {
                request_count = posts,
                usage_usd = posts * 0.0000035m,
                input_tokens = 20 * posts,
                cached_input_tokens = 10 * posts,
                output_tokens = 4 * posts
            };
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.PathAndQuery switch
                {
                    Balance => JsonContent.Create(new
                    {
                        included = new { balance_usd = 1m - counters.usage_usd },
                        purchased = new { balance_usd = 0m }
                    }),
                    Usage => JsonContent.Create(new
                    {
                        scope = "self",
                        totals = new
                        {
                            counters.request_count,
                            counters.usage_usd,
                            counters.input_tokens,
                            counters.cached_input_tokens,
                            counters.output_tokens,
                            groups = new[] { new { model = CloudModel, counters.request_count, counters.usage_usd } }
                        }
                    }),
                    _ => throw new InvalidDataException()
                }
            };
        }
        Check(request.Method == HttpMethod.Post && request.RequestUri!.PathAndQuery == "/v1/chat/completions" && ++posts == 1);
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
        Check(body.GetProperty("model").ValueEquals(CloudModel) && body.GetProperty("stream").GetBoolean() &&
            body.GetProperty("max_completion_tokens").GetInt32() == 512 &&
            body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean() &&
            body.EnumerateObject().All(p => p.Name is "model" or "messages" or "stream" or "stream_options" or "max_completion_tokens"));
        string Frame(object? delta, string? finish = null)
        {
            object[] choices = delta == null ? [] : [new { index = 0, delta, finish_reason = finish }];
            var chunk = new
            {
                id = "chatcmpl-test",
                @object = "chat.completion.chunk",
                created = 1700000000,
                model = CloudModel,
                choices,
                usage = delta == null ? new { prompt_tokens = 20, completion_tokens = 4, total_tokens = 24 } : null
            };
            return $"data: {JsonSerializer.Serialize(chunk)}\n\n";
        }
        var sse = Frame(new { role = "assistant", content = "In " }) + Frame(new { content = "transit." }) +
            Frame(new { }, "stop") + Frame(null) + "data: [DONE]\n\n";
        return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
    }
}
