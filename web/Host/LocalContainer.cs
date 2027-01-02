#if LOCAL_CONTAINER
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Only the private Docker build accepts a bridge connection. The browser
// still uses the exact localhost authority checked by WebEntry.
internal static class LocalContainer
{
    private static string Mount(string name) => Path.GetFullPath("../" + name, AppContext.BaseDirectory);
    private static readonly string Identity = Mount("identity/localhost.pfx");
    private static readonly string Public = Mount("identity/localhost.crt");
    private static readonly string Data = Mount("state/data");
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static async Task<int> Run(string[] args)
    {
        if (!OperatingSystem.IsLinux() || Environment.UserName == "root" ||
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") != "true")
            return 1;
        if (args is ["--health"]) return await Health();
        if (args is not ([] or ["--ollama"] or ["--gemini"]) || Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Any(k => k.StartsWith("AGENTFLETCH_", StringComparison.Ordinal) || k is "OLLAMA_API_KEY" or "OPENROUTER_API_KEY"))
            throw new InvalidOperationException("Use the no-key container or the explicit session option.");
        using var certificate = Load();
        await WebEntry.Run(args.Length == 0 ? ["--workspace", Data] : [.. args, Data], ProviderClient.Transport, containerCertificate: certificate);
        return 0;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static X509Certificate2 Load()
    {
        if (!File.Exists(Identity))
        {
            if (File.Exists(Public)) throw new InvalidOperationException("Missing private TLS identity.");
            using var key = RSA.Create(3072);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            var now = DateTimeOffset.UtcNow;
            using var issued = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(90));
            using var file = new FileStream(Identity, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Private
            });
            file.Write(issued.Export(X509ContentType.Pfx));
        }
        if (File.GetUnixFileMode(Identity) != Private || new FileInfo(Identity).LinkTarget != null)
            throw new InvalidOperationException("Invalid TLS key permissions.");
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(Identity, null, X509KeyStorageFlags.EphemeralKeySet);
        if (!certificate.HasPrivateKey || DateTime.Now < certificate.NotBefore || DateTime.Now >= certificate.NotAfter)
            throw new InvalidOperationException("Check the clock or rotate the localhost certificate.");
        if (new FileInfo(Public).LinkTarget != null) throw new InvalidOperationException("Invalid public certificate link.");
        File.WriteAllText(Public, certificate.ExportCertificatePem() + "\n");
        return certificate;
    }

    private static async Task<int> Health()
    {
        try
        {
            using var expected = X509Certificate2.CreateFromPem(File.ReadAllText(Public));
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false, AllowAutoRedirect = false, ActivityHeadersPropagator = null,
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                        (errors is SslPolicyErrors.RemoteCertificateChainErrors or SslPolicyErrors.None) &&
                        peer is X509Certificate2 actual && expected.RawDataMemory.Span.SequenceEqual(actual.RawDataMemory.Span) &&
                        DateTime.Now >= expected.NotBefore && DateTime.Now < expected.NotAfter
                }
            }) { Timeout = TimeSpan.FromSeconds(4) };
            using var response = await client.GetAsync("https://localhost:7246/", HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }
        catch (Exception e) when (e is IOException or CryptographicException or HttpRequestException or OperationCanceledException)
        {
            return 1;
        }
    }
}
#endif
