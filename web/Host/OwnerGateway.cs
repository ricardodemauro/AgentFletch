using System.Security.Cryptography;
using System.Text;

// Gateway admission is additional to browser pairing, session and XSRF checks.
internal sealed class OwnerGateway
{
    public string Host { get; }
    private readonly byte[] _proof;

    private OwnerGateway(string host, string proof)
    {
        Host = host;
        _proof = Encoding.ASCII.GetBytes(proof);
    }

    public static OwnerGateway? Configure(bool hosted)
    {
        var origin = Environment.GetEnvironmentVariable("AGENTFLETCH_HOST_ORIGIN");
        var proof = Environment.GetEnvironmentVariable("AGENTFLETCH_HOST_PROOF");
        if (!hosted && origin == null && proof == null) return null;
        if (!hosted || !OperatingSystem.IsLinux() ||
            !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            origin != $"https://{uri.IdnHost}" || uri.HostNameType != UriHostNameType.Dns ||
            uri.Host.Length > 253 || !uri.Host.Contains('.') || uri.Host.EndsWith('.') || uri.IsLoopback ||
            proof is not { Length: 64 } || !proof.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Invalid owner gateway configuration.");

        // Offline admission slice. Never inherit provider access from the local profile.
        foreach (var name in new[] { "OLLAMA_API_KEY", "OPENROUTER_API_KEY",
                                     "AGENTFLETCH_SKILL_AUTHOR", "AGENTFLETCH_DIRECTORY", "AGENTFLETCH_CHECKLIST", "AGENTFLETCH_PERSONAL" })
            if (Environment.GetEnvironmentVariable(name) != null)
                throw new InvalidOperationException("Hosted provider configuration is disabled.");
        return new OwnerGateway(uri.IdnHost, proof);
    }

    public static void CheckDirectory(string directory, bool hosted, bool initialize)
    {
        var marker = new FileInfo(Path.Combine(directory, ".host-origin"));
        if (marker.LinkTarget != null || new FileInfo(Path.Combine(directory, "owner.lock")).LinkTarget != null ||
            new FileInfo(Path.Combine(directory, "agentfletch.db")).LinkTarget != null)
            throw new InvalidDataException("Invalid storage link.");
        if (!hosted && !marker.Exists) return;
        if (!hosted || OperatingSystem.IsWindows() || File.GetUnixFileMode(directory) !=
                (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute) ||
            (initialize ? Directory.EnumerateFileSystemEntries(directory).Any() :
                !marker.Exists || marker.Length > 256 || !File.Exists(Path.Combine(directory, "agentfletch.db"))))
            throw new InvalidDataException("Invalid hosted storage.");
    }

    public void Bind(string directory, FileStream exclusive, bool initialize)
    {
        var marker = Path.Combine(directory, ".host-origin");
        if (initialize)
        {
            exclusive.WriteByte(1);
            exclusive.Flush(true);
            File.WriteAllText(marker, Host);
        }
        else if (exclusive.Length != 1 || exclusive.ReadByte() != 1 || File.ReadAllText(marker) != Host)
            throw new InvalidDataException("Hosted storage binding mismatch.");
    }

    public bool Admits(HttpRequest request)
    {
        var headers = request.Headers;
        var proof = headers["X-AgentFletch-Admission"];
        headers.Remove("X-AgentFletch-Admission");
        return proof.Count == 1 && proof[0] is { Length: 64 } value &&
            CryptographicOperations.FixedTimeEquals(_proof, Encoding.ASCII.GetBytes(value)) &&
            !headers.Keys.Any(k => k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)) &&
            (!headers.ContainsKey("Origin") || headers.Origin.ToString() == $"https://{Host}");
    }
}
