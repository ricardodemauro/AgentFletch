using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentFletch.Storage.Sqlite;

// One dedicated local directory and one immutable thread. The owner lock stays
// open for the process lifetime. Its fixed-length tail records spent requests.
internal sealed class PrivatePreview
{
    private sealed record Lease(string Origin, Guid Root, DateTimeOffset Ends, int Limit);
    private readonly Lease _lease;
    private readonly FileStream _file;
    private readonly byte[] _proof;
    private readonly object _gate = new();
    private int _used;
    private readonly bool _offlineFixture;
    public static bool Requested => Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_ORIGIN") != null ||
        Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_PROOF") != null ||
        Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_LIMIT") != null;
    public string Origin => _lease.Origin;
    public Guid Root => _lease.Root;
    public TimeSpan Remaining => _lease.Ends - DateTimeOffset.UtcNow;
    public bool Active => Remaining > TimeSpan.Zero;

    private PrivatePreview(FileStream file, Lease lease, string proof, int used, bool offlineFixture)
    {
        _file = file;
        _lease = lease;
        _proof = Encoding.ASCII.GetBytes(proof);
        _used = used;
        _offlineFixture = offlineFixture;
    }

    public static async Task<PrivatePreview?> Open(string directory, FileStream file, bool initialize, bool offlineFixture)
    {
        var origin = Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_ORIGIN");
        var proof = Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_PROOF");
        var limit = Environment.GetEnvironmentVariable("AGENTFLETCH_PREVIEW_LIMIT");
        if (origin == null && proof == null && limit == null && file.Length == 0)
            return null;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            origin != $"https://{uri.IdnHost}" || uri.HostNameType != UriHostNameType.Dns ||
            !uri.Host.Contains('.') || uri.Host.EndsWith('.') || uri.IsLoopback ||
            proof is not { Length: 64 } || !proof.All(char.IsAsciiHexDigit) ||
            !int.TryParse(limit ?? "20", out var count) || count is < 2 or > 20 ||
            file.Length > 2048)
            throw new InvalidOperationException("Invalid private preview configuration or directory.");

        Lease lease;
        var slots = new byte[count];
        if (initialize)
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(p => Path.GetFileName(p) != "owner.lock"))
                throw new InvalidDataException("Preview requires a dedicated empty directory.");
            var store = await SqliteAgentStore.OpenAsync(directory);
            var thread = await store.CreateThreadAsync(Models.ListBinding, CancellationToken.None);
            lease = new(origin, thread.Id, DateTimeOffset.UtcNow.AddMinutes(30), count);
            File.WriteAllText(Path.Combine(directory, $"{thread.Id:D}.thread"), Models.ListBinding);
            file.Write(JsonSerializer.SerializeToUtf8Bytes(lease));
            file.Write(slots);
            file.Flush(true);
        }
        else
        {
            if (file.Length <= count || !File.Exists(Path.Combine(directory, "agentfletch.db"))) throw new InvalidDataException();
            var data = new byte[file.Length - count];
            file.ReadExactly(data);
            file.ReadExactly(slots);
            lease = JsonSerializer.Deserialize<Lease>(data) ?? throw new InvalidDataException();
            if (lease.Origin != origin || lease.Limit != count || lease.Ends <= DateTimeOffset.UtcNow ||
                lease.Ends > DateTimeOffset.UtcNow.AddMinutes(30) ||
                !data.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(lease)) ||
                slots.SkipWhile(s => s == 1).Any(s => s != 0) ||
                Directory.GetFiles(directory, "*.thread").Length != 1 ||
                Conversations.CatalogAgent(directory, lease.Root) != Models.ListBinding)
                throw new InvalidDataException("Invalid or expired preview.");
        }
        return new(file, lease, proof, slots.Count(s => s == 1), offlineFixture);
    }

    public bool Admits(HttpRequest request)
    {
        var headers = request.Headers;
        var proof = headers["X-AgentFletch-Admission"];
        headers.Remove("X-AgentFletch-Admission");
        return Active && proof.Count == 1 && proof[0] is { Length: 64 } value &&
            CryptographicOperations.FixedTimeEquals(_proof, Encoding.ASCII.GetBytes(value)) &&
            !headers.Keys.Any(k => k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) &&
            (!headers.ContainsKey("Origin") || headers.Origin.ToString() == Origin);
    }

    public object Status()
    {
        lock (_gate) return new { offline = _offlineFixture, _lease.Ends, _lease.Limit, remaining = _lease.Limit - _used };
    }

    public void Reserve(int call)
    {
        lock (_gate)
        {
            // Leave room for a tool continuation. Never refund uncertain sends.
            if (!Active || _lease.Limit - _used < (call == 1 ? 2 : 1))
                throw new InvalidOperationException();
            try
            {
                _file.Position = _file.Length - _lease.Limit + _used;
                _file.WriteByte(1);
                _file.Flush(true);
                _used++;
            }
            catch { _used = _lease.Limit; throw; }
            if (!Active) throw new InvalidOperationException();
        }
    }
}
