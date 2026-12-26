using System.Collections.Immutable;
using System.Text.Json;

namespace AgentFletch;

// Reconstruct frame identity from committed transitions, never from agent ID alone.
// The stores validate durable facts here without executing application policy.
internal sealed class HandoffHistory
{
    internal sealed class Frame(string agent, HandoffChange? entry)
    {
        public string Agent { get; } = agent;
        public HandoffChange? Entry { get; } = entry;
        public bool IncludeShared { get; set; } = true;
        public HashSet<Guid> Runs { get; } = [];
        public List<long> Exchanges { get; } = [];
        public ImmutableArray<long> Latest(int count) => [.. Exchanges.TakeLast(count)];
    }

    public List<Frame> Path { get; } = [];
    public Frame Active => Path[^1];
    public HandoffInput? PendingInput { get; private set; }
    public Dictionary<Guid, HandoffInput> Inputs { get; } = [];

    public HandoffHistory(ThreadSnapshot snapshot)
    {
        var state = snapshot.Handoffs ?? throw new InvalidOperationException("Expected a handoff thread.");
        Path.Add(new(state.RootId, null));
        int ordinal = 0;
        var calls = snapshot.Invocations.ToLookup(c => c.RunId);
        int index = 0;
        HandoffChange? pending = null;
        foreach (var run in snapshot.Runs)
        {
            if (run.ContinuationOf != pending?.RunId || pending != null && run.Input != PendingInput!.Text)
                throw new InvalidDataException("Missing or inconsistent continuation.");
            if (pending is { IsReturn: false } && run.ModelCalls == 0 && run.Status != RunStatus.Running)
                Active.IncludeShared = false;
            var predecessor = pending;
            pending = null;
            PendingInput = null;
            Active.Runs.Add(run.Id);
            int start = ordinal;
            while (ordinal < snapshot.Messages.Length && snapshot.Messages[ordinal].RunId == run.Id)
            {
                var message = snapshot.Messages[ordinal];
                if (message.Ordinal != ordinal || message.ThreadId != snapshot.Thread.Id)
                    throw new InvalidDataException("Invalid transcript position.");
                ordinal++;
            }
            var batch = snapshot.Messages.AsSpan(start, ordinal - start);
            if (index == state.Changes.Length || state.Changes[index].RunId != run.Id)
            {
                if (run.Status == RunStatus.Completed && run.ContinuationOf == null && run.ToolCalls == 0)
                    Collect(batch);
                continue;
            }

            var change = state.Changes[index++];
            if (predecessor != null && (change.RemainingSwitches >= predecessor.RemainingSwitches ||
                change.RemainingQueuedRuns > predecessor.RemainingQueuedRuns))
                throw new InvalidDataException("Continuation replenished the episode budget.");
            var invocation = calls[run.Id].LastOrDefault();
            if (run.Status != RunStatus.Completed || run.Failure != null || run.ModelCalls == 0 ||
                change.FromId != Active.Agent || change.RemainingSwitches < 0 || change.RemainingQueuedRuns < 0 ||
                change.SharedUserOrdinals.IsDefault || invocation?.Status != InvocationStatus.Succeeded ||
                invocation.Call.CallId != change.CallId || invocation.Result?.Text != "{\"requested\":true}" ||
                calls[run.Id].Any(c => c.Status is InvocationStatus.Uncertain or InvocationStatus.Pending or InvocationStatus.Executing) ||
                batch.Length < 2 || batch[^1].Content is not [ToolResultBlock result] || result.IsError ||
                result.CallId != change.CallId || result.Text != invocation.Result.Text ||
                batch[^2].Content.OfType<ToolCallBlock>().ToArray() is not [var call] ||
                call.CallId != change.CallId || call.Name != invocation.Call.Name || result.Name != call.Name ||
                !JsonElement.DeepEquals(call.Arguments, invocation.Call.Arguments))
                throw new InvalidDataException("Invalid handoff checkpoint.");

            HandoffInput input;
            try { input = HandoffInput.Read(call); }
            catch (Exception error) when (error is ArgumentException or JsonException)
            {
                throw new InvalidDataException("Invalid persisted brief.", error);
            }
            if (change.IsReturn)
            {
                if (input.Target != null || Path.Count < 2 || Path[^2].Agent != change.ToId ||
                    !change.SharedUserOrdinals.IsEmpty)
                    throw new InvalidDataException("Invalid return.");
                Path.RemoveAt(Path.Count - 1);
            }
            else
            {
                var ordinals = change.SharedUserOrdinals;
                if (input.Target != change.ToId || Path.Any(f => f.Agent == change.ToId) ||
                    ordinals.Length > input.Count || !Active.Latest(ordinals.Length).SequenceEqual(ordinals))
                    throw new InvalidDataException("Invalid transfer.");
                Path.Add(new(change.ToId, change));
            }
            Inputs.Add(run.Id, input);
            PendingInput = input;
            pending = change;
        }
        if (ordinal != snapshot.Messages.Length || index != state.Changes.Length ||
            !SameReservation(pending, state.Pending) || Active.Agent != snapshot.Thread.AgentId ||
            pending != null && (snapshot.Thread.ActiveRunId != null || !snapshot.PendingInputs.IsEmpty))
            throw new InvalidDataException("Inconsistent handoff state.");
    }

    // Custom stores may materialize the pending record separately from the change list.
    private static bool SameReservation(HandoffChange? expected, HandoffChange? actual) =>
        expected == actual || expected != null && actual != null && !actual.SharedUserOrdinals.IsDefault &&
        expected.SharedUserOrdinals.SequenceEqual(actual.SharedUserOrdinals) &&
        expected == actual with { SharedUserOrdinals = expected.SharedUserOrdinals };

    private void Collect(ReadOnlySpan<AgentMessage> messages)
    {
        for (int i = 0; i + 1 < messages.Length; i++)
        {
            var user = messages[i];
            var reply = messages[i + 1];
            if (user.Role == MessageRole.User && (i == 0 || messages[i - 1].Role != MessageRole.User) &&
                reply.Role == MessageRole.Assistant && reply.Content.All(b => b is TextBlock))
                Active.Exchanges.Add(user.Ordinal);
        }
    }

    public static ThreadSnapshot Publish(ThreadSnapshot completed, HandoffChange change)
    {
        var state = completed.Handoffs ?? throw new InvalidOperationException("Expected a handoff thread.");
        ArgumentNullException.ThrowIfNull(change);
        if (change.FromId != completed.Thread.AgentId || change.RunId != completed.Runs[^1].Id)
            throw new ArgumentException("Change must match the leased source.", nameof(change));
        var next = completed with
        {
            Thread = completed.Thread with { AgentId = change.ToId },
            Handoffs = state with { Changes = state.Changes.Add(change), Pending = change }
        };
        try { _ = new HandoffHistory(next); }
        catch (Exception e) when (e is InvalidDataException or JsonException)
        {
            throw new ArgumentException("Invalid handoff change.", nameof(change), e);
        }
        return next;
    }

    public static Run? Start(ThreadSnapshot snapshot, Guid source)
    {
        if (snapshot.Runs.Any(r => r.ContinuationOf == source))
            return null;
        if (snapshot.Handoffs?.Pending?.RunId != source)
            throw new InvalidOperationException("No matching reservation.");
        var input = new HandoffHistory(snapshot).PendingInput!;
        return new Run(Guid.NewGuid(), snapshot.Thread.Id, input.Text, RunStatus.Running) { ContinuationOf = source };
    }
}
