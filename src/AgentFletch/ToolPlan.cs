using System.Text.Json;

namespace AgentFletch;

// Resolve a complete batch before its assistant checkpoint. Dispatch and
// settle each plan in order after the checkpoint, including rejected calls.
internal sealed class ToolPlan(ToolCallBlock original, ToolContext context, CancellationToken stop)
{
    public ToolContext Context => context;
    public ToolCallBlock Call { get; private set; } = original;
    public MiddlewareScope Scope { get; } = new(stop);
    private bool _approved;

    public async ValueTask PrepareAsync(AgentDefinition agent)
    {
        try
        {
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
                    Validate(agent, rewritten);
                    Call = rewritten;
                }
            }
            _approved = true;
        }
        catch (Exception)
        {
            // Invalid or unauthorized input never reaches dispatch.
        }
    }

    public ToolDescriptor.PreparedCall? BindForDispatch(AgentDefinition agent)
    {
        try
        {
            if (!agent.Middleware.Tool.IsEmpty && !_approved)
                return null;
            return Validate(agent, Call);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private ToolDescriptor.PreparedCall Validate(AgentDefinition agent, ToolCallBlock call)
    {
        stop.ThrowIfCancellationRequested();
        if (agent.Discovery is { } skills &&
            ((!SkillDiscovery.Direct(call.Name) && !SkillDiscovery.IsDiscovery(call.Name)) || !skills.Permits(context, call)))
            throw new UnauthorizedAccessException();
        var descriptor = agent.ToolRegistry[call.Name];
        var prepared = descriptor.Prepare(call.Arguments.GetRawText());
        if (agent.AllowTool?.Invoke(context, call) == false)
            throw new InvalidOperationException();
        return prepared;
    }
}
