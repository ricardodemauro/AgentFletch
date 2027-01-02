using System.Text.Json;

namespace AgentFletch;

// Resolve a complete batch before its assistant checkpoint. Dispatch and
// settle each plan in order after the checkpoint, including rejected calls.
internal sealed class ToolPlan(ToolCallBlock original, ToolContext context, CancellationToken stop, DeferredCalls? session, bool structured)
{
    public ToolContext Context => context;
    private ToolCallBlock? _call;
    public ToolCallBlock Call { get => _call ?? original; private set => _call = value; }
    public MiddlewareScope Scope { get; } = new(stop);
    private bool _approved;
    private ToolApproval? _confirmation;
    private bool Proxy => session != null && original.Name == "call_tool";
    public string RequestedName => Proxy ? DeferredCalls.Target(original) ?? original.Name : original.Name;
    private string Rejection { get; set; } = !structured ? "Tool request rejected." : ToolErrorMiddleware.Reject("permission_denied");
    public string RejectionCode { get; private set; } = structured ? "permission_denied" : "rejected";

    private string Refuse(string code, JsonElement? schema = null)
    {
        RejectionCode = code;
        return ToolErrorMiddleware.Reject(code, schema);
    }

    public string RejectionText()
    {
        if (Proxy && RequestedName != "call_tool")
        {
            try
            {
                if (session!.Denial(context, RequestedName, true) is { } code)
                    return Refuse(code);
            }
            catch { return Refuse("permission_denied"); }
        }
        return Rejection;
    }

    public ToolCallBlock Projected => Proxy && Call.Name != original.Name ? DeferredCalls.Wrap(Call) : Call;

    private bool Confirmed(AgentDefinition agent) =>
        agent.Middleware.ToolPolicy?.Allows(agent.Id, context, Call, ref _confirmation) != false;

    public bool StillAllowed(AgentDefinition agent) =>
        (session == null || session.Denial(context, Call.Name, Proxy) == null && agent.Discovery!.Permits(context, Call)) &&
        (session == null && agent.Middleware.ToolPolicy == null || agent.AllowTool?.Invoke(context, Call) != false) &&
        Confirmed(agent);

    public async ValueTask PrepareAsync(AgentDefinition agent)
    {
        try
        {
            if (Proxy)
            {
                if (DeferredCalls.Target(original) is not { } name || string.IsNullOrWhiteSpace(name) ||
                    original.Arguments.EnumerateObject().Count() != 2 ||
                    !original.Arguments.TryGetProperty("arguments", out var args) || args.ValueKind != JsonValueKind.Object)
                {
                    Rejection = Refuse("invalid_arguments", SkillDiscovery.Proxy.JsonSchema);
                    return;
                }
                Call = new(original.CallId, name, args);
            }
            Call = Normalize(agent, Call);
            Validate(agent, Call);
            foreach (var layer in agent.Middleware.Tool)
            {
                JsonElement? replacement = null;
                if (!await Scope.EnterAsync(next => layer(new(context, Call),
                    (arguments, after) => next(after, () => replacement = arguments?.Clone()), stop)))
                    return;
                if (replacement is { } arguments)
                {
                    var rewritten = new ToolCallBlock(Call.CallId, Call.Name, arguments);
                    rewritten = Normalize(agent, rewritten);
                    Validate(agent, rewritten);
                    Call = rewritten;
                }
            }
            if (Proxy && System.Text.Encoding.UTF8.GetByteCount(Projected.Arguments.GetRawText()) > 65536)
                return;
            _approved = true;
        }
        catch (Exception)
        {
            // Invalid or unauthorized input never reaches dispatch.
        }
        finally
        {
            if (Proxy && !_approved)
                Call = original;
        }
    }

    private ToolCallBlock Normalize(AgentDefinition agent, ToolCallBlock call)
    {
        if (session == null)
            return call;
        if (session.Denial(context, call.Name, Proxy) is { } denial)
        {
            Rejection = Refuse(denial);
            throw new UnauthorizedAccessException();
        }
        if (!Proxy)
            return call;
        var schema = agent.ToolRegistry[call.Name].Declaration.JsonSchema;
        try
        {
            return new(call.CallId, call.Name, DeferredCalls.Normalize(call.Arguments, schema));
        }
        catch (JsonException)
        {
            Rejection = Refuse("invalid_arguments", schema);
            throw;
        }
    }

    public ToolDescriptor.PreparedCall? BindForDispatch(AgentDefinition agent)
    {
        try
        {
            if ((session != null || !agent.Middleware.Tool.IsEmpty) && !_approved)
                return null;
            var prepared = Validate(agent, Call);
            return Confirmed(agent) ? prepared : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private ToolDescriptor.PreparedCall Validate(AgentDefinition agent, ToolCallBlock call)
    {
        stop.ThrowIfCancellationRequested();
        if (session != null && (session.Denial(context, call.Name, Proxy) != null ||
            !agent.Discovery!.Permits(context, call)))
            throw new UnauthorizedAccessException();
        if (agent.Middleware.SensitiveData?.Allowed(call) == false)
            throw new UnauthorizedAccessException();
        var descriptor = agent.ToolRegistry[call.Name];
        if (!Proxy && descriptor.DeferredOnly)
            throw new UnauthorizedAccessException();
        ToolDescriptor.PreparedCall prepared;
        try { prepared = descriptor.Prepare(call.Arguments.GetRawText()); }
        catch (Exception) when (structured)
        {
            Rejection = Refuse("invalid_arguments", descriptor.Declaration.JsonSchema);
            throw;
        }
        if (agent.AllowTool?.Invoke(context, call) == false)
            throw new InvalidOperationException();
        return prepared;
    }
}
