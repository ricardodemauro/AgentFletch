using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

// Only a trusted host may construct the managed route. The dedicated live handler
// supplies Authorization. No key enters tool arguments or agent history.
internal sealed class OllamaSearchTool : SearchTool, IDisposable
{
    internal const string Endpoint = "https://ollama.com/api/web_search";
    private const int MaxBytes = 32 * 1024;
    private readonly HttpClient _client;

    public OllamaSearchTool(string approvedQuery, Uri approvedProxy) : base(approvedQuery) =>
        _client = new HttpClient(ManagedHandler(approvedProxy));

    internal enum Media { Missing, Json, PlusJson, PlainText, Html, Other }
    private readonly Action<Media>? observe;

    internal OllamaSearchTool(string approvedQuery, HttpMessageHandler handler, Action<Media>? observe = null) : base(approvedQuery)
    {
        _client = new HttpClient(handler);
        this.observe = observe;
    }

    private static Media Classify(HttpContent content)
    {
        var headers = content.Headers;
        if (!headers.NonValidated.TryGetValues("Content-Type", out var values)) return Media.Missing;
        if (values.Count != 1) return Media.Other;
        return headers.ContentType?.MediaType?.ToLowerInvariant() switch
        {
            "application/json" => Media.Json,
            "text/plain" => Media.PlainText,
            "text/html" or "application/xhtml+xml" => Media.Html,
            string type when type.EndsWith("+json", StringComparison.Ordinal) &&
                type.LastIndexOf('+') > type.IndexOf('/') + 1 => Media.PlusJson,
            _ => Media.Other
        };
    }

    internal static SocketsHttpHandler ManagedHandler(Uri proxy)
    {
        if (proxy is not
            {
                IsAbsoluteUri: true, Scheme: "http" or "https", UserInfo: "", AbsolutePath: "/",
                Query: "", Fragment: "", Port: > 0
            } || proxy.Host.Length == 0)
            throw new ArgumentException("A dedicated managed proxy is required.");
        return new()
        {
            Proxy = new WebProxy(proxy, BypassOnLocal: false),
            UseProxy = true,
            AllowAutoRedirect = false,
            UseCookies = false,
            MaxResponseHeadersLength = 16
        };
    }

    protected override async Task<SearchResult> SearchAsync(SearchInput input, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = JsonContent.Create(new { query = input.Query, max_results = input.Limit })
        };
        request.Headers.Accept.Add(new("application/json"));
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                return new([], response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Search authorization failed",
                    HttpStatusCode.TooManyRequests => "Search rate limited",
                    _ => "Unexpected search status"
                });

            var media = Classify(response.Content);
            observe?.Invoke(media);
            if (media != Media.Json)
                return new([], "Invalid search response");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[MaxBytes + 1];
            int length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
            if (length > MaxBytes)
                return new([], "Search output too large");
            return Parse(buffer.AsSpan(0, length), input.Limit);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new([], "Search timed out");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            return new([], "Search request or response failed");
        }
    }

    private sealed record Payload(Item[]? Results);
    private sealed record Item(string Title, string Url, string Content);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };

    private static SearchResult Parse(ReadOnlySpan<byte> body, int limit)
    {
        var payload = JsonSerializer.Deserialize<Payload>(body, Json);
        if (payload == null)
            return new([], "Invalid search results");
        var rows = payload.Results;
        if (rows is null or { Length: 0 })
            return new([], "No results");
        if (rows.Length > limit || rows.Any(row => row == null))
            return new([], "Invalid search results");

        var hits = new List<Hit>();
        foreach (var row in rows)
        {
            if (row.Url.Length > 1024 || row.Url.Any(char.IsControl) ||
                row.Url.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) == System.Globalization.UnicodeCategory.Format))
                return new([], "Invalid search results");
            var end = row.Url.AsSpan().IndexOfAny('?', '#');
            var hit = new Hit(Clean(row.Title, 160), end < 0 ? row.Url : row.Url[..end], Clean(row.Content, 320));
            if (!ValidHit(hit))
                return new([], "Invalid search results");
            hits.Add(hit);
        }
        return new([.. hits]);
    }

    private static string Clean(string text, int limit) =>
        string.Concat(text.EnumerateRunes().Take(limit).Select(rune =>
            Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) ||
            Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Format ? " " : rune.ToString())).Trim();

    public void Dispose() => _client.Dispose();
}
