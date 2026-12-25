using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Runs one bounded turn at a time per conversation.</summary>
public sealed class AgentRunner(IAgentStore store)
{
    private readonly IAgentStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public ValueTask<AgentThread> CreateThreadAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        cancellationToken.ThrowIfCancellationRequested();
        return _store.CreateThreadAsync(agentId, cancellationToken);
    }

    /// <summary>Cancellation before acceptance throws. After acceptance, cancellation
    /// or early disposal requests cooperative shutdown of the owned run. A consumer
    /// that keeps reading receives a single RunEnded with the committed outcome.</summary>
    public IAsyncEnumerable<AgentEvent> StreamAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length > agent.Limits.MaxInputChars)
            throw new ArgumentOutOfRangeException(nameof(input), "Input exceeds the configured character limit.");
        ArgumentException.ThrowIfNullOrWhiteSpace(input);
        cancellationToken.ThrowIfCancellationRequested();
        return StreamCoreAsync(agent, threadId, input, cancellationToken);
    }

    private async IAsyncEnumerable<AgentEvent> StreamCoreAsync(AgentDefinition agent, Guid threadId,
        string input, [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var snapshot = await _store.ReadAsync(threadId, token);
        if (snapshot.Thread.AgentId != agent.Id)
            throw new InvalidOperationException("Thread belongs to a different agent.");

        var created = new Run(Guid.NewGuid(), threadId, input, RunStatus.Created);
        var lease = await _store.StartRunAsync(created, snapshot.Thread.Revision, token);
        var run = created with { Status = RunStatus.Running };
        using var deadline = new CancellationTokenSource(agent.Limits.Timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        var events = Channel.CreateBounded<AgentEvent>(1);
        List<AgentEvent> settlement = [];
        Task<RunResult>? execution = null;
        bool drained = false;
        try
        {
            yield return new RunStarted(run);
            if (!stop.IsCancellationRequested)
                yield return new MessageStarted(run.Id, MessageRole.Assistant);

            execution = ExecuteAsync(agent, snapshot, lease, run, events.Writer, settlement, stop.Token, deadline.Token);
            // Keep draining after caller cancellation so the committed outcome is observable.
            await foreach (var item in events.Reader.ReadAllAsync())
                yield return item;

            drained = true;
        }
        finally
        {
            if (execution is null)
            {
                // Disposed at a lifecycle event, before dispatch.
                await _store.CommitAsync(run with { Status = RunStatus.Cancelled }, lease.Revision, [], CancellationToken.None);
            }
            else if (!drained)
            {
                try
                {
                    await stop.CancelAsync();
                }
                finally
                {
                    await execution;
                }
            }
        }

        var result = await execution;
        foreach (var item in settlement)
            yield return item;
        foreach (var rejection in result.Rejections)
            yield return rejection;
        if (result.Run.Status == RunStatus.Completed)
            yield return new MessageEnded(result.Messages[^1]);
        if (result.Run.Failure is { } failure)
            yield return new RunError(run.Id, failure);
        yield return new RunEnded(result);
    }

    private async Task<RunResult> ExecuteAsync(AgentDefinition agent, ThreadSnapshot snapshot, AgentThread lease,
        Run run, ChannelWriter<AgentEvent> events, List<AgentEvent> settlement,
        CancellationToken stop, CancellationToken deadline)
    {
        List<AgentMessage> output = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        var remaining = agent.Limits.MaxResponseChars;
        AssistantResponse? response = null;
        List<ToolRejected> rejected = [];
        AgentMessage? final = null;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (run.ModelCalls == agent.Limits.MaxModelCalls)
                {
                    run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
                    break;
                }
                if (run.ModelCalls > 0)
                    await EmitAsync(new MessageStarted(run.Id, MessageRole.Assistant));
                if (stop.IsCancellationRequested)
                    break;

                response = new(remaining, agent.Limits.MaxToolCalls - run.ToolCalls, seen);
                IReadOnlyList<MessageBlock> blocks;
                try
                {
                    var context = Context(agent, snapshot, run.Input, output);
                    ChatOptions? options = agent.ToolRegistry.Count == 0 ? null : new()
                    {
                        Tools = [.. agent.ToolRegistry.Values.Select(tool => tool.Declaration)]
                    };
                    stop.ThrowIfCancellationRequested();
                    run = run with { ModelCalls = run.ModelCalls + 1 };
                    await foreach (var update in agent.Model.GetStreamingResponseAsync(context, options, stop))
                    {
                        stop.ThrowIfCancellationRequested();
                        await response.AppendAsync(update, run.Id, events, stop);
                    }
                    stop.ThrowIfCancellationRequested();
                    blocks = response.Finish();
                }
                catch (Exception)
                {
                    // No raw provider errors, invented arguments or partial batches.
                    foreach (var id in response.ProposedIds)
                        rejected.Add(new(run.Id, id, "Tool request rejected."));
                    run = run with { Status = RunStatus.Failed, Failure = response.Failure };
                    break;
                }

                remaining -= response.Characters;
                var assistant = Message(MessageRole.Assistant, blocks);
                if (response.ProposedIds.Count == 0)
                {
                    final = assistant;
                    run = run with { Status = RunStatus.Completed };
                    break;
                }

                run = run with { ToolCalls = run.ToolCalls + response.ProposedIds.Count };
                await CheckpointAsync(assistant);
                bool uncertain = false;
                foreach (var call in blocks.OfType<ToolCallBlock>())
                {
                    var context = new ToolContext(run.ThreadId, run.Id, call.CallId);
                    var prepared = uncertain ? null : Prepare(agent, call, context, stop);
                    if (prepared is null || stop.IsCancellationRequested)
                    {
                        var rejection = new ToolResultBlock(call.CallId, call.Name, "Tool request rejected.", true);
                        await CheckpointAsync(Message(MessageRole.Tool, [rejection]));
                        continue;
                    }

                    var result = await InvokeAsync(call, context, prepared);
                    uncertain = result.IsError;
                    var ended = new ToolEnded(run.Id, call.CallId, result.Text, result.IsError);
                    await CheckpointAsync(Message(MessageRole.Tool, [result]), ended);
                }

                if (uncertain)
                {
                    run = run with { Status = RunStatus.Interrupted };
                    break;
                }
            }
        }
        finally
        {
            events.Complete();
        }

        if (stop.IsCancellationRequested)
            run = deadline.IsCancellationRequested
                ? run with { Status = RunStatus.Failed, Failure = RunFailure.Timeout }
                : run with { Status = RunStatus.Cancelled, Failure = null };

        if (run.Status != RunStatus.Completed)
            final = null;
        await _store.CommitAsync(run, lease.Revision, final is null ? [] : [final], CancellationToken.None);
        if (final != null)
            output.Add(final);
        return new(run, [.. output]) { Usage = response?.Usage, Rejections = [.. rejected] };

        async ValueTask<ToolResultBlock> InvokeAsync(ToolCallBlock call, ToolContext context,
            ToolDescriptor.PreparedCall prepared)
        {
            lease = await _store.BeginToolAsync(run.ThreadId, run.Id, lease.Revision,
                call.CallId, CancellationToken.None);
            await EmitAsync(new ToolStarted(run.Id, call.CallId, call.Name));
            // Let the stream reader drain the start event even if native code
            // blocks synchronously before returning its ValueTask.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                stop.ThrowIfCancellationRequested();
                var value = await prepared(context, stop);
                stop.ThrowIfCancellationRequested();
                return new(call.CallId, call.Name, value.GetRawText(), false, value);
            }
            catch (Exception)
            {
                // A fault in the tool or its output serializer can follow a side effect.
                return new(call.CallId, call.Name, "Tool outcome uncertain. Do not retry.", true);
            }
        }

        AgentMessage Message(MessageRole role, IEnumerable<MessageBlock> content) =>
            new(run.ThreadId, run.Id, snapshot.Messages.Length + 1L + output.Count, DateTimeOffset.UtcNow, role, content);

        async ValueTask CheckpointAsync(AgentMessage message, ToolEnded? ended = null)
        {
            lease = await _store.CommitAsync(run, lease.Revision, [message], CancellationToken.None);
            output.Add(message);
            if (ended != null)
                await EmitAsync(ended);
            await EmitAsync(new MessageEnded(message));
        }

        async ValueTask EmitAsync(AgentEvent item)
        {
            try { await events.WriteAsync(item, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The reader may have gone away. Finish committing without blocking
                // and retain only the current bounded batch's lifecycle events.
                settlement.Add(item);
            }
        }
    }

    private static ToolDescriptor.PreparedCall? Prepare(AgentDefinition agent, ToolCallBlock call,
        ToolContext context, CancellationToken stop)
    {
        try
        {
            if (stop.IsCancellationRequested || !agent.ToolRegistry.TryGetValue(call.Name, out var descriptor))
                return null;
            var prepared = descriptor.Prepare(call.Arguments.GetRawText());
            return agent.AllowTool?.Invoke(context, call) == false ? null : prepared;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static List<ChatMessage> Context(AgentDefinition agent, ThreadSnapshot snapshot, string input,
        List<AgentMessage> output)
    {
        List<ChatMessage> messages = [];
        if (agent.Instructions.Length != 0)
            messages.Add(new(ChatRole.System, agent.Instructions));
        messages.AddRange(snapshot.Messages.Select(Project));
        messages.Add(new(ChatRole.User, input));
        messages.AddRange(output.Select(Project));
        return messages;

        static ChatMessage Project(AgentMessage message)
        {
            var role = message.Role switch
            {
                MessageRole.User => ChatRole.User,
                MessageRole.Tool => ChatRole.Tool,
                _ => ChatRole.Assistant
            };
            List<AIContent> contents = [];
            foreach (var block in message.Content)
                contents.Add(block switch
                {
                    TextBlock text => new TextContent(text.Text),
                    ToolCallBlock call => new FunctionCallContent(call.CallId, call.Name,
                        call.Arguments.Deserialize<Dictionary<string, object?>>()),
                    ToolResultBlock result => new FunctionResultContent(result.CallId, result.Text),
                    _ => throw new InvalidDataException()
                });
            return new(role, contents);
        }
    }

    public async Task<RunResult> RunAsync(AgentDefinition agent, Guid threadId,
        string input, CancellationToken cancellationToken = default)
    {
        await foreach (var item in StreamAsync(agent, threadId, input, cancellationToken))
        {
            if (item is RunEnded ended)
                return ended.Result;
        }

        throw new InvalidOperationException("The stream ended without a run result.");
    }
}
