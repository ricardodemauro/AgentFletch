using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentFletch.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentFletch.WebSockets;

/// <summary>One trusted local principal with access to exactly one existing session.</summary>
public sealed class LoopbackHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Guid _thread;

    private LoopbackHost(WebApplication app, Guid thread) => (_app, _thread) = (app, thread);

    public Uri Endpoint => new UriBuilder(_app.Urls.Single()) { Scheme = "ws", Path = $"/sessions/{_thread:D}" }.Uri;

    /// <param name="secret">32 cryptographically random bytes from the trusted host.</param>
    public static async Task<LoopbackHost> StartAsync(PiDispatcher dispatcher, Guid authorizedThread,
        ReadOnlyMemory<byte> secret, CancellationToken token, int maxCommandBytes = PiConnection.MaxCommandBytes,
        IReadOnlyCollection<string>? allowedOrigins = null)
    {
        if (secret.Length != 32 || authorizedThread == Guid.Empty ||
            maxCommandBytes is < 1 or > PiConnection.MaxCommandBytes)
            throw new ArgumentException("Invalid local session settings.");
        var expected = Encoding.ASCII.GetBytes("Bearer " + Convert.ToBase64String(secret.Span));
        var origins = new HashSet<string>(allowedOrigins ?? [], StringComparer.Ordinal);
        foreach (var origin in origins)
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
                uri.GetLeftPart(UriPartial.Authority) != origin || uri.UserInfo.Length != 0)
                throw new ArgumentException("Expected exact HTTP origins.");

        // No ambient endpoint configuration, forwarded headers or request logging.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxConcurrentConnections = 32;
            options.Limits.MaxConcurrentUpgradedConnections = 16;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxRequestBodySize = 0;
        });
        var app = builder.Build();
        var host = new LoopbackHost(app, authorizedThread);
        app.UseWebSockets();
        app.Run(async context =>
        {
            var request = context.Request;
            var auth = request.Headers.Authorization;
            var origin = request.Headers.Origin;
            if (!context.WebSockets.IsWebSocketRequest || request.QueryString.HasValue ||
                request.Path.Value != $"/sessions/{authorizedThread:D}" ||
                auth.Count != 1 || !CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(auth.ToString())) ||
                (request.Headers.ContainsKey("Origin") && (origin.Count != 1 || !origins.Contains(origin.ToString()))))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);
            try
            {
                await using var client = await dispatcher.AttachAsync(authorizedThread, allowNewSession: false, stop.Token);
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await SocketTransport.RunAsync(socket, client, maxCommandBytes, stop.Token);
            }
            catch (Exception)
            {
                if (context.Response.HasStarted)
                    context.Abort();
                else
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
            }
        });
        try
        {
            await app.StartAsync(token);
            return host;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(TimeSpan.FromSeconds(5)); }
        finally { await _app.DisposeAsync(); }
    }
}
