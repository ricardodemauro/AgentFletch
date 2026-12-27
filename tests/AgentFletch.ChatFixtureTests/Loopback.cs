using System.ClientModel;
using System.ClientModel.Primitives;
using AgentFletch.ChatFixture;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace AgentFletch.ChatFixtureTests;

internal static class Loopback
{
    private static void Validate(Uri endpoint)
    {
        if (endpoint.Scheme != Uri.UriSchemeHttp || endpoint.Host != "127.0.0.1" ||
            endpoint.Port <= 0 || endpoint.UserInfo != "" || endpoint.PathAndQuery != "/v1" || endpoint.Fragment != "")
            throw new ArgumentException("Expected the fixture endpoint.", nameof(endpoint));
    }

    private sealed class LocalOnly(Uri endpoint) : DelegatingHandler(
        new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri != new Uri(endpoint, "/v1/chat/completions"))
                throw new InvalidOperationException("Unexpected destination.");
            return base.SendAsync(request, token);
        }
    }

    public static HttpClient Connect(Uri endpoint)
    {
        Validate(endpoint);
        return new HttpClient(new LocalOnly(endpoint))
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(20)
        };
    }

    public static IChatClient Adapt(HttpClient http, string model = ChatServer.Model)
    {
        Validate(http.BaseAddress!);
        var options = new OpenAIClientOptions
        {
            Endpoint = http.BaseAddress,
            Transport = new HttpClientPipelineTransport(http),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        return new ChatClient(model, new ApiKeyCredential("fixture-only"), options).AsIChatClient();
    }
}

// Exercise a .NET provider boundary that cannot be represented by individual UTF-8 SSE frames.
internal sealed class SplitClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new(ChatRole.Assistant, "a\ud83d");
        var tail = messages.Last().Text switch
        {
            "trailing" => "",
            "malformed" => "b",
            _ => "\ude00b"
        };
        yield return new(ChatRole.Assistant, tail) { FinishReason = Microsoft.Extensions.AI.ChatFinishReason.Stop };
    }
}
