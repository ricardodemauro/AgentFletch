using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentFletch;

// A private, single-use operator approval outside the checkout. Never contains credentials.
internal sealed record RetrievalApproval(string Build, Uri Proxy, DateTimeOffset Until, string Query, bool BillingReviewed);

internal static class OllamaRetrieval
{
    internal const string Query = ".NET 10 Microsoft official documentation";
    internal static readonly string Build = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(OllamaRetrieval).Assembly.Location)));

    internal static RetrievalApproval Consume(string path, DateTimeOffset now)
    {
        if (!OperatingSystem.IsLinux() || !Path.IsPathFullyQualified(path) || new FileInfo(path).LinkTarget != null)
            throw new InvalidDataException();
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (file.Length is <= 0 or > 4096 ||
            File.GetUnixFileMode(file.SafeFileHandle) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new InvalidDataException();
        var data = new byte[file.Length];
        file.ReadExactly(data);
        var approval = JsonElement.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false }).Deserialize<RetrievalApproval>();
        if (approval is not { Query: Query, BillingReviewed: true } || approval.Build != Build ||
            approval.Until <= now || approval.Until > now.AddMinutes(20))
            throw new InvalidDataException();
        file.Write("\nconsumed"u8);
        file.Flush(true);
        return approval;
    }

    internal static async Task<int> Run()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var approval = Consume(Path.Join(home, ".agentfletch-search"), DateTimeOffset.UtcNow);
            var endpoint = new Uri(OllamaSearchTool.Endpoint);
            if (HttpClient.DefaultProxy.IsBypassed(endpoint) || HttpClient.DefaultProxy.GetProxy(endpoint) != approval.Proxy)
                throw new InvalidDataException();
            using var handler = OllamaSearchTool.ManagedHandler(approval.Proxy);
            int dials = 0;
            handler.ConnectCallback = async (context, token) =>
            {
                if (Interlocked.Increment(ref dials) != 1 || context.DnsEndPoint.Host != approval.Proxy.Host ||
                    context.DnsEndPoint.Port != approval.Proxy.Port)
                    throw new HttpRequestException();
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            };
            using var tool = new OllamaSearchTool(Query, new Binding(handler, () => Environment.GetEnvironmentVariable("OLLAMA_API_KEY")),
                media => Console.WriteLine($"Search media={media}"));
            var result = await tool.ExecuteAsync(new(Query, 3), new ToolContext(Guid.NewGuid(), Guid.NewGuid(), "public-docs"), default);
            if (result.Error != null)
            {
                // Only fixed adapter error categories can reach this branch.
                Console.Error.WriteLine(result.Error);
                return 1;
            }
            int relevant = 0;
            Console.WriteLine($"Mapped hits={result.Hits.Length}");
            foreach (var hit in result.Hits)
            {
                if (!Documentation(hit.Url)) continue;
                Console.WriteLine(hit.Url);
                relevant++;
            }
            Console.WriteLine($"Documentation candidates={relevant}");
            return relevant > 0 ? 0 : 1;
        }
        catch
        {
            Console.Error.WriteLine("Search stopped. Check approval, proxy and authentication. Do not retry.");
            return 1;
        }
    }

    // Only display public Microsoft documentation paths. Never print arbitrary result text.
    internal static bool Documentation(string url) =>
        Regex.IsMatch(url, @"\Ahttps://(?:learn\.microsoft\.com/(?:[a-zA-Z-]+/)?dotnet/|dotnet\.microsoft\.com/(?:[a-zA-Z-]+/)?(?:download|platform|learn)/|devblogs\.microsoft\.com/dotnet/)[a-zA-Z0-9_./-]*\z") &&
        !url.Split('/').Any(segment => segment is "." or "..");

    internal sealed class Binding(HttpMessageHandler terminal, Func<string?> credential) : DelegatingHandler(terminal)
    {
        private int calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) != 1 || request.Method != HttpMethod.Post ||
                request.RequestUri?.OriginalString != OllamaSearchTool.Endpoint || request.Headers.Authorization != null ||
                request.Content?.Headers.ContentType?.MediaType != "application/json")
                throw new InvalidDataException();
            var body = JsonElement.Parse(await request.Content.ReadAsByteArrayAsync(token),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (body.EnumerateObject().Count() != 2 || !body.GetProperty("query").ValueEquals(Query) ||
                body.GetProperty("max_results").GetInt32() != 3)
                throw new InvalidDataException();
            var key = credential();
            if (string.IsNullOrWhiteSpace(key) || !key.All(c => c is >= '!' and <= '~'))
                throw new InvalidDataException();
            request.Version = HttpVersion.Version11;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            request.Headers.ConnectionClose = true;
            request.Headers.Authorization = new("Bearer", key);
            try { return await base.SendAsync(request, token); }
            finally { request.Headers.Authorization = null; }
        }
    }
}
