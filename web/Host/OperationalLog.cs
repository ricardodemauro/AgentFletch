using AgentFletch;
using AgentFletch.Scheduling.Sqlite;
using Microsoft.Extensions.Logging.Console;

// Only this sink has access to the console provider. Keep framework request,
// exception and ambient scope data out of the operational stream.
internal sealed class OperationalLog : IDisposable
{
    private readonly ILoggerFactory? factory;
    private readonly ILogger? log;
    private readonly bool diagnostics;
    internal bool Enabled => log != null;
    public OperationalLog(bool diagnostics = false)
    {
        this.diagnostics = diagnostics;
        var level = Environment.GetEnvironmentVariable("AGENTFLETCH_LOG") switch
        {
            "json" => LogLevel.Information,
            "warnings" => LogLevel.Warning,
            _ => LogLevel.None
        };
        if (level == LogLevel.None) return;
        factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(level)
            .AddConsole(options =>
            {
                options.LogToStandardErrorThreshold = LogLevel.Trace;
                options.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite;
                options.MaxQueueLength = 256;
            })
            .AddJsonConsole(options =>
            {
                options.IncludeScopes = false;
                options.UseUtcTimestamp = true;
                options.TimestampFormat = "O";
            }));
        log = factory.CreateLogger("AgentFletch.Operations");
    }

    public RunTelemetryMiddleware? Local => Observe("local", "scripted");

    public RunTelemetryMiddleware? Observe(string provider, string model) =>
        log == null && !diagnostics ? null : new(run =>
        {
            if (log == null) return;
            var level = run.Status switch
            {
                RunStatus.Interrupted => LogLevel.Error,
                RunStatus.Failed => LogLevel.Warning,
                _ => LogLevel.Information
            };
            log.Log(level, new EventId(1001, "run.settled"),
                "run.settled {ThreadId} {RunId} {AgentHash} {TaskId} {DeliveryId} {Provider} {Model} {Status} {Failure} {ElapsedMs} {ModelCalls} {ToolCalls}",
                run.ThreadId, run.RunId, run.AgentHash, run.TaskId, run.DeliveryId, provider, model,
                run.Status.ToString(), run.Failure?.ToString(), (long)run.Elapsed.TotalMilliseconds, run.ModelCalls, run.ToolCalls);
            foreach (var attempt in run.Attempts)
                log.Log(attempt.Outcome is MiddlewareOutcome.Succeeded or MiddlewareOutcome.Cancelled ? LogLevel.Information : LogLevel.Warning,
                    new EventId(1002, "model.attempt"),
                    "model.attempt {RunId} {Number} {Outcome} {ElapsedMs} {EstimatedInputTokens} {InputTokens} {OutputTokens} {TotalTokens}",
                    run.RunId, attempt.Number, attempt.Outcome.ToString(), (long)attempt.Elapsed.TotalMilliseconds,
                    attempt.EstimatedInputTokens, attempt.ReportedUsage?.InputTokens,
                    attempt.ReportedUsage?.OutputTokens, attempt.ReportedUsage?.TotalTokens);
            foreach (var receipt in run.Receipts)
                log.Log(receipt.Status switch
                {
                    InvocationStatus.Uncertain => LogLevel.Error,
                    InvocationStatus.Rejected => LogLevel.Warning,
                    _ => LogLevel.Information
                }, new EventId(1003, "tool.receipt"),
                    "tool.receipt {RunId} {CallHash} {ToolHash} {Dispatched} {Status} {Reason}",
                    run.RunId, receipt.CallHash, receipt.ToolHash, receipt.Dispatched, receipt.Status.ToString(), receipt.Reason);
        })
        { EnableDiagnostics = diagnostics };

    public void Wake(Wake wake, Guid? run, string outcome)
    {
        try
        {
            log?.Log(run.HasValue ? LogLevel.Information : LogLevel.Warning, new EventId(1004, "schedule.wake"),
                "schedule.wake {ScheduleId} {OccurrenceId} {ThreadId} {RunId} {Outcome}",
                wake.Address.Schedule, wake.Occurrence, wake.Root.ThreadId, run, outcome);
        }
        catch (Exception) { /* Observation must never affect admission or cleanup. */ }
    }

    public void Dispose() => factory?.Dispose();
}
