using AgentFletch.UnitTests.TestSupport;
using Microsoft.Extensions.AI;

namespace AgentFletch.IntegrationTests;

internal static class ScheduleProbes
{
    // Advance monotonic time independently of wall time and callback delivery.
    internal sealed class ManualClock(DateTimeOffset instant) : TimeProvider
    {
        private long _elapsed;
        private Alarm? _alarm;
        public override DateTimeOffset GetUtcNow() => instant;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _elapsed);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) throw new NotSupportedException();
            return _alarm = new Alarm(callback, state, GetTimestamp() + dueTime.Ticks);
        }

        public void Advance(TimeSpan elapsed, bool deliver = true)
        {
            if (Interlocked.Add(ref _elapsed, elapsed.Ticks) >= _alarm!.Due && deliver)
                _alarm.Fire();
        }

        private sealed class Alarm(TimerCallback callback, object? state, long due) : ITimer
        {
            private int _done;
            public long Due => due;
            public void Fire() { if (Interlocked.Exchange(ref _done, 1) == 0) callback(state); }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _done, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    internal sealed class Probe(Func<CancellationToken, Task> action) : ITool<string, string>
    {
        public string Name => "probe";
        public string Description => "Synthetic only";
        public int Calls { get; private set; }
        public async ValueTask<string> ExecuteAsync(string input, ToolContext context, CancellationToken cancellationToken)
        {
            Calls++;
            await action(cancellationToken);
            return input;
        }
    }

    internal static AgentRegistry WithProbe(ScriptedChatClient model, Probe probe, Func<bool>? permit = null, RunTelemetryMiddleware? telemetry = null) =>
        new([new AgentRegistration(new AgentDefinition("News", "Synthetic only", model, tools: [probe],
            limits: new RunLimits(maxModelCalls: 2, maxToolCalls: 1), allowTool: (_, call) => call.Name == probe.Name && permit?.Invoke() != false,
            middleware: new() { Telemetry = telemetry }))]);

    internal static ChatScript RequestProbe(ChatBarrier? barrier = null) =>
        new([new ChatResponseUpdate(ChatRole.Assistant,
    [new FunctionCallContent("a", "probe", new Dictionary<string, object?> { ["input"] = "sample" })])
        { FinishReason = ChatFinishReason.ToolCalls }], barrier);
}
