using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgentFletch.ChatFixture;

public enum Reply { Text, Tool, RateLimit, Error, Delay, Malformed, Truncated, Disconnect }

public sealed record Step(Reply Reply, ResponseGate? Gate = null, ResponseGate? AfterFirstDelta = null,
    string Tool = "lookup", string FirstText = "Hello", string LastText = " world", int PauseMs = 0,
    string CallId = "call_fixture", string FirstArgument = "{\"city\":", string LastArgument = "\"Lima\"}");

public sealed class ResponseGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Entered => _entered.Task;
    public Task Canceled => _canceled.Task;
    public void Release() => _release.TrySetResult();

    internal async Task PauseAsync(CancellationToken token)
    {
        _entered.TrySetResult();
        try
        {
            await _release.Task.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            _canceled.TrySetResult();
            throw;
        }
    }
}

public sealed class ChatServer : IAsyncDisposable
{
    public const string Model = "fixture-model";
    public const int MaxBytes = 65536;
    private readonly WebApplication _app;
    private Func<JsonElement, Step>? _route;
    private readonly Queue<Step> _steps;
    private readonly List<JsonElement> _requests = [];
    private readonly Lock _sync = new();

    private ChatServer(WebApplication app, IEnumerable<Step> steps)
    {
        _app = app;
        _steps = new(steps);
    }

    public Uri Endpoint => new(new Uri(_app.Urls.Single()), "/v1");

    public JsonElement[] Requests
    {
        get { lock (_sync) return [.. _requests]; }
    }

    public static async Task<ChatServer> StartAsync(IEnumerable<Step> steps, CancellationToken token = default,
        Func<JsonElement, Step>? route = null)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.Host.UseConsoleLifetime();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Limits.MaxRequestBodySize = MaxBytes;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Limits.MaxConcurrentConnections = 32;
        });
        var app = builder.Build();
        var server = new ChatServer(app, steps) { _route = route };
        app.MapPost("/v1/chat/completions", server.HandleAsync);
        try
        {
            await app.StartAsync(token);
            return server;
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
        try
        {
            await _app.StopAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await _app.DisposeAsync();
        }
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, _app.Lifetime.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body, cancellationToken: token);
            if (body.ValueKind != JsonValueKind.Object ||
                !body.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String || !model.ValueEquals(Model) ||
                !body.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array ||
                (body.TryGetProperty("stream", out var stream) && stream.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                context.Response.StatusCode = 400;
                return;
            }

            Step step;
            lock (_sync)
            {
                if (_route == null && _steps.Count == 0)
                {
                    context.Response.StatusCode = 409;
                    return;
                }
                step = _route?.Invoke(messages) ?? _steps.Dequeue();
                _requests.Add(body);
            }

            if (step.Gate is { } gate)
                await gate.PauseAsync(token);

            await Completion.WriteAsync(context, step, stream.ValueKind == JsonValueKind.True, token);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = 400;
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException error)
        {
            context.Response.StatusCode = error.StatusCode;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            context.Abort();
        }
    }
}
