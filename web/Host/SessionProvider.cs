using System.Text.Json;

// One paired owner's in-memory credential. Never put a key into a catalog entry,
// persistent binding, settings response, exception or long-lived dispatcher.
internal sealed class SessionProvider(bool loopback, bool google = false, string? preference = null, bool container = false)
{
    internal bool Unified => preference != null;
    internal bool SupportsLocal => loopback || Unified && !container;
    internal bool SupportsGoogle => google || Unified;
    internal bool SupportsCloud => Unified || (!google && !loopback);
    private string? preferred = Restore(preference, container);
    internal bool Google => SavedRoute is Gemini.LiteRoute or Gemini.FastRoute;
    internal bool Loopback => SavedRoute == LoopbackOllama.Route;
    private static string? Restore(string? path, bool container)
    {
        if (path == null || !File.Exists(path)) return null;
        if (new FileInfo(path) is { LinkTarget: not null } or { Length: > 80 }) return null;
        return File.ReadAllText(path) switch
        {
            Gemini.LiteRoute => Gemini.LiteRoute,
            Gemini.FastRoute => Gemini.FastRoute,
            Route => Route,
            LoopbackOllama.Route when !container => LoopbackOllama.Route,
            LoopbackOllama.LargerRoute when !container => LoopbackOllama.LargerRoute,
            _ => null
        };
    }

    // Only a route constant, never credentials, grants, digests or model responses.
    private void Remember(string? route)
    {
        if (preference == null) return;
        var temporary = preference + "." + Guid.NewGuid().ToString("N");
        using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes(route ?? ""));
            writer.Flush(true);
        }
        File.Move(temporary, preference, true);
    }
    private LoopbackOllama.Installed? local;
    internal string SavedRoute
    {
        get
        {
            lock (gate) return preferred switch
            {
                LoopbackOllama.LargerRoute => LoopbackOllama.Route,
                null => google ? Gemini.LiteRoute : loopback ? LoopbackOllama.Route : Route,
                _ => preferred
            };
        }
    }
    private string SelectedRoute => local?.Route ?? preferred ?? SavedRoute;
    internal const string Route = "v1/session-ollama/gpt-oss:120b";
    internal const string Model = "gpt-oss:120b";
    private readonly object gate = new();
    private readonly HashSet<Guid> threads = [];
    private Guid revision = Guid.NewGuid();
    private string? key;
    private CancellationToken session;
    private CancellationTokenSource? lease;

    internal static bool Managed(string binding) =>
        binding is Models.Assistant + "/" + Gemini.LiteRoute or Models.Editor + "/" + Gemini.LiteRoute or
            Models.Assistant + "/" + Gemini.FastRoute or Models.Editor + "/" + Gemini.FastRoute or
            Models.Assistant + "/" + Route or Models.Editor + "/" + Route or
            Models.Assistant + "/" + LoopbackOllama.Route or Models.Editor + "/" + LoopbackOllama.Route or
            Models.Assistant + "/" + LoopbackOllama.LargerRoute or Models.Editor + "/" + LoopbackOllama.LargerRoute;

    internal object Catalog(List<ModelOption> options, bool sample = false)
    {
        lock (gate)
        {
            var option = options.Single(m => m.Id == SelectedRoute);
            if (Unified) return new
            {
                option.Id,
                option.Provider,
                option.Model,
                option.Label,
                configured = Active,
                revision,
                workspace = new { allowLocal = SupportsLocal, preferred, google = options.Where(o => o.Provider == "Google").Select(o => new { o.Id, o.Label, o.Model }) }
            };
            if (Google) return new
            {
                option.Id,
                option.Provider,
                option.Model,
                option.Label,
                configured = Active,
                revision,
                choices = options.Select(o => new { o.Id, o.Label, o.Model })
            };
            if (sample && local?.Route == LoopbackOllama.Route) return new { option.Id, option.Provider, option.Model, option.Label, configured = Active, revision, readSample = true };
            return new { option.Id, option.Provider, option.Model, option.Label, configured = Active, revision };
        }
    }

    private bool Active => (Loopback ? local != null : key != null) && !session.IsCancellationRequested;

    internal bool Allows(Guid thread)
    {
        lock (gate) return Active && threads.Contains(thread);
    }

    internal bool CanBind(Guid? expected, CancellationToken owner, string? route = null)
    {
        lock (gate) return expected == revision && owner == session && Active &&
            SelectedRoute == (route ?? SavedRoute);
    }

    internal Guid? Eligible(CancellationToken owner, out string route)
    {
        lock (gate) { route = SavedRoute; return CanBind(revision, owner) ? revision : null; }
    }

    internal LoopbackOllama.Installed? LocalSelection(Guid expected, CancellationToken owner)
    {
        lock (gate) return Loopback && CanBind(expected, owner) ? local : null;
    }

    internal CancellationToken Grant(Guid expected, CancellationToken owner)
    {
        lock (gate) return CanBind(expected, owner) ? lease!.Token : new CancellationToken(true);
    }

    internal bool Bind(Guid thread, Guid? expected, CancellationToken owner, string? route = null)
    {
        lock (gate)
            return CanBind(expected, owner, route) && threads.Add(thread);
    }

    internal CancellationToken Lifetime(Guid thread)
    {
        lock (gate) return Allows(thread) ? lease!.Token : new CancellationToken(true);
    }

    internal void Clear()
    {
        lock (gate)
        {
            var previous = lease;
            key = null;
            local = null;
            if (!Unified) preferred = null;
            lease = null;
            threads.Clear();
            revision = Guid.NewGuid();
            if (previous != null) _ = previous.CancelAsync();
        }
    }

    private bool checking;
    private async Task<IResult> CheckModel(HttpContext context, Owner owner, Guid expected, string model,
        string secret, Func<HttpMessageHandler> transport)
    {
        if (!owner.Authorized(context, out var lifetime)) return Results.Unauthorized();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, context.RequestAborted);
        stop.CancelAfter(TimeSpan.FromSeconds(6));
        Task<bool> pending;
        lock (gate)
        {
            if (stop.IsCancellationRequested) return Results.Unauthorized();
            if (revision != expected || checking) return Results.Conflict();
            checking = true;
            pending = Gemini.Visible(model, secret, transport, stop.Token);
        }
        try
        {
            var visible = await pending;
            lock (gate)
            {
                if (lifetime.IsCancellationRequested) return Results.Unauthorized();
                if (revision != expected) return Results.Conflict();
                return visible && !stop.IsCancellationRequested ? Results.Ok(new { visible = true }) : Results.UnprocessableEntity();
            }
        }
        finally { lock (gate) checking = false; }
    }

    internal async Task<IResult> Change(HttpContext context, Owner owner, Func<HttpMessageHandler> transport)
    {
        if (!context.Request.HasJsonContentType()) return Results.BadRequest();
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body,
                new() { AllowDuplicateProperties = false, MaxDepth = 1 }, context.RequestAborted);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("revision", out var version) || version.ValueKind != JsonValueKind.String ||
                !version.TryGetGuid(out var expected) || !root.TryGetProperty("action", out var action))
                return Results.BadRequest();

            string? replacement = null;
            LoopbackOllama.Installed? selection = null;
            var inspect = action.ValueEquals("inspect");
            var enable = action.ValueEquals("enable");
            var probe = action.ValueEquals("inspectGoogle");
            var requested = enable || probe ? root.GetProperty("route").GetString() : null;
            if (!probe && SupportsLocal && (inspect || requested is LoopbackOllama.Route or LoopbackOllama.LargerRoute))
            {
                if (root.EnumerateObject().Count() != (inspect ? 2 : 5)) return Results.BadRequest();
                if (!inspect)
                {
                    var routeId = root.GetProperty("route").GetString();
                    var digest = root.GetProperty("digest").GetString();
                    if (routeId is not (LoopbackOllama.Route or LoopbackOllama.LargerRoute) ||
                        digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigitLower) ||
                        root.GetProperty("consent").ValueKind != JsonValueKind.True) return Results.BadRequest();
                    selection = new(routeId, routeId == LoopbackOllama.Route ? LoopbackOllama.Model : LoopbackOllama.Larger, digest);
                }
                if (!owner.Authorized(context, out var current)) return Results.Unauthorized();
                lock (gate) if (expected != revision) return Results.Conflict();
                using var check = CancellationTokenSource.CreateLinkedTokenSource(current, context.RequestAborted);
                var installed = await LoopbackOllama.Inventory(check.Token);
                if (installed == null) return Results.UnprocessableEntity();
                lock (gate)
                {
                    if (check.IsCancellationRequested) return Results.Unauthorized();
                    if (expected != revision) return Results.Conflict();
                    if (inspect) return Results.Ok(installed);
                    if (!installed.Contains(selection!)) return Results.UnprocessableEntity();
                }
            }
            else if (enable || probe)
            {
                var allowed = requested switch
                {
                    Gemini.LiteRoute or Gemini.FastRoute => SupportsGoogle,
                    Route => !probe && SupportsCloud,
                    _ => false
                };
                if (!allowed || root.EnumerateObject().Count() != 5 || !root.TryGetProperty("consent", out var consent) ||
                    consent.ValueKind != JsonValueKind.True || !root.TryGetProperty("key", out var value) ||
                    value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 16 and <= 512 } secret ||
                    !secret.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c)))
                    return Results.BadRequest();
                if (probe)
                    return await CheckModel(context, owner, expected,
                        requested == Gemini.LiteRoute ? Gemini.Lite : Gemini.Fast, secret, transport);
                replacement = secret;
            }
            else if (!action.ValueEquals("remove") || root.EnumerateObject().Count() != 2)
                return Results.BadRequest();

            // Body upload can race logout. Reset rotates revision even when no key was set.
            if (!owner.Authorized(context, out var lifetime)) return Results.Unauthorized();
            lock (gate)
            {
                if (lifetime.IsCancellationRequested || context.RequestAborted.IsCancellationRequested)
                    return Results.Unauthorized();
                if (expected != revision) return Results.Conflict();
                if (Unified)
                {
                    try { Remember(requested); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        // A failure to clear the preference must never leave the old key active on removal.
                        if (!enable) Clear();
                        return Results.Problem(statusCode: 503);
                    }
                }
                Clear();
                preferred = requested;
                if (replacement != null || selection != null)
                {
                    lease = new();
                    session = lifetime;
                    key = replacement;

                    local = selection;
                }
                return Results.NoContent();
            }
        }
        catch (KeyNotFoundException) { return Results.BadRequest(); }
        catch (JsonException) { return Results.BadRequest(); }
        catch (InvalidOperationException) { return Results.BadRequest(); }
    }

    internal ReadTransport ReviewedOllama(ReviewedReader.Scope scope, ReadTicket.Review review,
        Func<HttpMessageHandler> guarded, SemaphoreSlim slots)
    {
        lock (gate)
        {
            if (!Unified || key == null || scope.Target != ReviewedReader.Destination.For(ReviewedReader.CloudAdapter) ||
                !CanBind(scope.Credential, scope.Owner, Route) || review.Model.Generation != scope.Credential ||
                review.Model.HostedRoute != scope.Target.Route || review.Model.Tag != Model ||
                review.Endpoint != scope.Target.Endpoint || review.Workspace == null ||
                review.SystemText.Contains(key, StringComparison.Ordinal) || review.Prompt.Contains(key, StringComparison.Ordinal) ||
                review.Text.Contains(key, StringComparison.Ordinal)) throw new UnauthorizedAccessException();
            return new(review, guarded, key, slots);
        }
    }

    internal Gemini ReviewedGemini(ReviewedReader.Scope scope, ModelOption option,
        SemaphoreSlim slots, Func<HttpMessageHandler> guarded)
    {
        lock (gate)
        {
            if (!Google || key == null || !CanBind(scope.Credential, scope.Owner, scope.Target.Route) ||
                option.Id != SelectedRoute || option.Model != scope.Target.Model) throw new UnauthorizedAccessException();
            return new(option, key, slots, guarded, lease!.Token, allowFunction: true, reviewedRead: true);
        }
    }

    internal Microsoft.Extensions.AI.IChatClient? Client(Guid thread, ModelOption option, SemaphoreSlim slots,
        Func<HttpMessageHandler> transport, Action<CompletionStop> stopped, CancellationToken definition = default)
    {
        lock (gate)
        {
            if (!Allows(thread) || option.Id != SelectedRoute) return null;
            var token = lease!.Token;
            if (Google) return new Gemini(option, key!, slots, () => new Fence(this, thread, token, definition, transport()),
                definition.CanBeCanceled ? definition : token);
            var localOnly = Loopback;
            return new ProviderClient(option, key, slots, () => new Fence(this, thread, token, definition, localOnly ? ProviderClient.Transport(true) : transport()),
                onStop: stopped, revocation: definition.CanBeCanceled ? definition : token, loopbackDigest: local?.Digest);
        }
    }

    // Revalidate at the actual transport handoff, including after waiting for a slot.
    private sealed class Fence(SessionProvider settings, Guid thread, CancellationToken lease, CancellationToken definition,
        HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            lock (settings.gate)
            {
                definition.ThrowIfCancellationRequested();
                token.ThrowIfCancellationRequested();
                if (settings.Lifetime(thread) != lease) throw new OperationCanceledException();
                return base.SendAsync(request, token);
            }
        }
    }
}
