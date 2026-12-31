using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Optional standalone Linux consumer only. Never a fallback from Managed.
internal sealed partial class FetchPage
{
    internal static FetchPage Direct(Func<bool> directAuthorized, Func<string, string, bool> approvedPin,
        int redirects, params string[] documents) => new(directAuthorized, approvedPin, redirects, documents);

    private FetchPage(Func<bool> directAuthorized, Func<string, string, bool> approvedPin, int redirects,
        string[] documents) : this(() => Permitted(directAuthorized), redirects, documents)
    {
        transport = (url, deadline) =>
        {
            var proxy = HttpClient.DefaultProxy;
            bool Allowed() => ReferenceEquals(proxy, HttpClient.DefaultProxy) && verifyRoute();
            if (!Allowed()) throw new RouteDeniedException();
            var connection = new PinnedConnection(url, Allowed, approvedPin, Dns.GetHostAddressesAsync, Dial);
            return new SocketsHttpHandler
            {
                UseProxy = true,
                Proxy = proxy,
                UseCookies = false,
                ActivityHeadersPropagator = null,
                AllowAutoRedirect = false,
                MaxResponseDrainSize = 0,
                MaxResponseHeadersLength = 16 / (1 + redirects),
                SslOptions = new()
                {
                    // Do not let a certificate introduce arbitrary AIA or CRL requests.
                    CertificateChainPolicy = new()
                    {
                        DisableCertificateDownloads = true,
                        RevocationMode = X509RevocationMode.Offline,
                        ApplicationPolicy = { new Oid("1.3.6.1.5.5.7.3.1") }
                    }
                },
                ConnectCallback = (context, token) =>
                    connection.Open(context.InitialRequestMessage, context.DnsEndPoint, deadline, token)
            };
        };
    }

    private static bool Permitted(Func<bool> authorized)
    {
        try
        {
            // IsBypassed alone would also accept a configured proxy's exceptions.
            // Deliberately fail closed on other platforms or an unknown runtime.
            return authorized() && OperatingSystem.IsLinux() &&
                NoProxy(Environment.GetEnvironmentVariables().Keys.Cast<string>(), HttpClient.DefaultProxy);
        }
        catch (Exception) { return false; }
    }

    internal static bool NoProxy(IEnumerable<string> names, IWebProxy proxy) =>
        !names.Any(k => k.Contains("proxy", StringComparison.OrdinalIgnoreCase)) &&
        proxy.GetType() == typeof(HttpClient).Assembly.GetType("System.Net.Http.HttpNoProxy");

    private static async ValueTask<Stream> Dial(IPEndPoint endpoint, CancellationToken token)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, token);
            return new NetworkStream(socket, true);
        }
        catch { socket.Dispose(); throw; }
    }

    internal sealed class PinnedConnection(Uri document, Func<bool> allowed, Func<string, string, bool> approvedPin,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> dial)
    {
        private int attempts;

        internal async ValueTask<Stream> Open(HttpRequestMessage request, DnsEndPoint peer,
            CancellationToken deadline, CancellationToken cancellation)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline, cancellation);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref attempts) != 1 || !allowed() ||
                document.OriginalString is not (Metadata or Readme) || request.RequestUri?.OriginalString != document.OriginalString ||
                request.Headers.Host != null || peer.Host != document.Host || peer.Port != 443)
                throw new RouteDeniedException();

            var answers = await resolve(peer.Host + ".", token);
            token.ThrowIfCancellationRequested();
            if (answers is not { Length: > 0 and <= 16 } || !allowed()) throw new RouteDeniedException();
            IPAddress? first = null;
            foreach (var answer in answers)
            {
                if (answer == null || answer.AddressFamily == AddressFamily.InterNetworkV6 && answer.ScopeId != 0)
                    throw new RouteDeniedException();
                var address = new IPAddress(answer.GetAddressBytes());
                if (!Public(address) || !Pinned(address)) throw new RouteDeniedException();
                first ??= address;
            }
            if (!allowed()) throw new RouteDeniedException();
            token.ThrowIfCancellationRequested();
            return await dial(new IPEndPoint(first!, 443), token);

            bool Pinned(IPAddress address)
            {
                try { return approvedPin(peer.Host, address.ToString()); }
                catch (Exception) { return false; }
            }
        }

        // Negative screen only. Positive, independently attested exact pins are mandatory too.
        private static readonly IPNetwork[] Excluded = new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "168.63.129.16/32",
            "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.31.196.0/24", "192.52.193.0/24",
            "192.88.99.0/24", "192.168.0.0/16", "192.175.48.0/24", "198.18.0.0/15", "198.51.100.0/24",
            "203.0.113.0/24", "224.0.0.0/3", "2620:4f:8000::/48"
        }.Select(IPNetwork.Parse).ToArray();
        // Deliberately support only two RIR allocation blocks, even with a positive pin.
        private static readonly IPNetwork Arin = IPNetwork.Parse("2600::/12");
        private static readonly IPNetwork Ripe = IPNetwork.Parse("2a00::/12");

        private static bool Public(IPAddress address)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var bytes = address.GetAddressBytes();
                if ((!Arin.Contains(address) && !Ripe.Contains(address)) || (bytes[8] is 0 or 2 && bytes[9] == 0 && bytes[10] == 94 && bytes[11] == 254))
                    return false;
            }
            return !Excluded.Any(range => range.Contains(address));
        }
    }
}
