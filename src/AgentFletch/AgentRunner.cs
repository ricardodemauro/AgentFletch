using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace AgentFletch;

/// <summary>Runs one text response at a time per conversation.</summary>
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
        var deltas = Channel.CreateBounded<TextDelta>(1);
        Task<RunResult>? execution = null;
        bool drained = false;
        try
        {
            yield return new RunStarted(run);
            if (!stop.IsCancellationRequested)
                yield return new MessageStarted(run.Id, MessageRole.Assistant);

            execution = ExecuteAsync(agent, snapshot, lease, run, deltas.Writer, stop.Token, deadline.Token);
            // Keep draining after caller cancellation so the committed outcome is observable.
            await foreach (var delta in deltas.Reader.ReadAllAsync())
                yield return delta;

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
        foreach (var message in result.Messages)
            yield return new MessageEnded(message);
        if (result.Run.Failure is { } failure)
            yield return new RunError(run.Id, failure);
        yield return new RunEnded(result);
    }

    private async Task<RunResult> ExecuteAsync(AgentDefinition agent, ThreadSnapshot snapshot, AgentThread lease,
        Run run, ChannelWriter<TextDelta> deltas, CancellationToken stop, CancellationToken deadline)
    {
        var response = new TextResponse(agent.Limits.MaxResponseChars);
        try
        {
            var context = Context(agent, snapshot, run.Input);
            stop.ThrowIfCancellationRequested();
            if (run.ModelCalls >= agent.Limits.MaxModelCalls)
                run = run with { Status = RunStatus.Failed, Failure = RunFailure.Limit };
            else
            {
                run = run with { ModelCalls = run.ModelCalls + 1 };
                await foreach (var update in agent.Model.GetStreamingResponseAsync(context, cancellationToken: stop))
                {
                    stop.ThrowIfCancellationRequested();
                    await response.AppendAsync(update, run.Id, deltas, stop);
                }
                if (!response.Complete)
                    throw new InvalidDataException();

                run = run with { Status = RunStatus.Completed };
            }
        }
        catch (Exception)
        {
            // Never expose provider exception messages or raw content.
            run = run with
            {
                Status = RunStatus.Failed,
                Failure = response.LimitExceeded ? RunFailure.Limit : RunFailure.Model
            };
        }
        finally
        {
            deltas.Complete();
        }

        // Enumeration (including provider disposal) has settled. Commit even on cancellation.
        if (stop.IsCancellationRequested)
            run = deadline.IsCancellationRequested
                ? run with { Status = RunStatus.Failed, Failure = RunFailure.Timeout }
                : run with { Status = RunStatus.Cancelled, Failure = null };

        RunResult result = new(run, run.Status == RunStatus.Completed
            ? [new AgentMessage(run.ThreadId, run.Id, snapshot.Messages.Length + 1L, DateTimeOffset.UtcNow,
                MessageRole.Assistant, [new TextBlock(response.Text.ToString())])]
            : [])
        { Usage = response.Usage };
        await _store.CommitAsync(run, lease.Revision, result.Messages, CancellationToken.None);
        return result;
    }

    private sealed class TextResponse(int maxChars)
    {
        private bool _finished;
        public StringBuilder Text { get; } = new();
        public TokenUsage? Usage { get; private set; }
        public bool LimitExceeded { get; private set; }
        public bool Complete => _finished && Text.Length > 0;

        public async ValueTask AppendAsync(ChatResponseUpdate update, Guid runId,
            ChannelWriter<TextDelta> deltas, CancellationToken stop)
        {
            if (update.Role is { } role && role != ChatRole.Assistant)
                throw new InvalidDataException();

            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent part when part.Text.Length == 0:
                    case TextReasoningContent:
                        break;
                    case TextContent part when !_finished:
                        if (part.Text.Length > maxChars - Text.Length)
                        {
                            LimitExceeded = true;
                            throw new InvalidDataException();
                        }
                        Text.Append(part.Text);
                        await deltas.WriteAsync(new TextDelta(runId, part.Text), stop);
                        break;
                    case UsageContent counts:
                        var details = counts.Details;
                        Usage = new(details.InputTokenCount ?? Usage?.InputTokens,
                            details.OutputTokenCount ?? Usage?.OutputTokens,
                            details.TotalTokenCount ?? Usage?.TotalTokens);
                        break;
                    default:
                        throw new InvalidDataException();
                }
            }

            if (update.FinishReason is { } reason)
            {
                if (reason != ChatFinishReason.Stop)
                    throw new InvalidDataException();
                _finished = true;
            }
        }
    }

    private static List<ChatMessage> Context(AgentDefinition agent, ThreadSnapshot snapshot, string input)
    {
        List<ChatMessage> messages = [];
        if (agent.Instructions.Length != 0)
            messages.Add(new(ChatRole.System, agent.Instructions));
        foreach (var message in snapshot.Messages)
        {
            var role = message.Role == MessageRole.User ? ChatRole.User : ChatRole.Assistant;
            messages.Add(new(role, string.Concat(message.Content.Cast<TextBlock>().Select(block => block.Text))));
        }
        messages.Add(new(ChatRole.User, input));
        return messages;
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
