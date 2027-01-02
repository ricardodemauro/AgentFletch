# Local run metrics and traces · v1.0

[Run the web app](../web/README.md#run-the-published-app) with the following launch line after clearing optional settings.

```bash
AGENTFLETCH_OTEL=local dotnet AgentFletch.Web.dll "$data"
```

Only `local` opts in. The host builds one pair of [official SDK providers](../web/Host/LocalTelemetry.cs) for the explicit AgentFletch source and meter, with an empty resource and always-on trace sampling. There is no stock exporter, metric reader, trace storage, telemetry API or automatic HTTP instrumentation. **Expect no console output from this switch.** A trusted local listener must be attached during the run. Use [operational logs](operational-logs.md) independently for console troubleshooting. Keep diagnostics private. The production launch path supplies no custom processor or reader.

## Instrument dictionary

Source and meter are both `AgentFletch`, version `1.0`. All measurements are best effort after confirmed settlement. Counters are additive Int64 values. Histograms are doubles. The only metric dimensions are listed below.

| Instrument | Kind and unit | Meaning |
| --- | --- | --- |
| `agentfletch.runs` | counter {run} | outcome Completed, Failed, Interrupted, Cancelled or Timeout (run failure Timeout takes precedence) |
| `agentfletch.run.duration` | histogram s | Same outcome. Observed runner wall duration including awaits and settlement |
| `agentfletch.model.attempts`, `agentfletch.model.duration` | counter {attempt}, histogram s | M9 model attempt and elapsed time. Middleware outcome Succeeded, Failed, Rejected, Cancelled or Interrupted |
| `agentfletch.model.tokens` | counter {token} | Nonnegative reported counts by direction input or output. Missing is unknown and emits no sample |
| `agentfletch.model.estimated_input` | counter {token} | Separate context estimate when available. Neither token metric establishes billing |
| `agentfletch.tool.proposals` | counter {proposal} | Runner tool call count on the settled run |
| `agentfletch.tool.dispatches` | counter {dispatch} | Recorded dispatches among observed receipts |
| `agentfletch.tool.receipts` | counter {receipt} | Invocation outcome Succeeded, Rejected or Uncertain. Succeeded includes typed refusals. Check the actual result for evidence |
| `agentfletch.task.deliveries` | counter {delivery} | Settled runs with a delivery ID, by run outcome, including questions and answers |
| `agentfletch.schedule.occurrences` | counter {occurrence} | Settled schedule runs by run outcome. Excludes skipped slots and pre-admission refusals |

### Reading a trace

Each `agentfletch.run` starts a private root with `thread.id`, `run.id`, `agent.hash`, outcome and optional failure. Join same-thread handoffs on `continuation.id` (source run), linked and detached deliveries on `task.id` and `delivery.id`, and scheduled runs on `schedule.id` and `occurrence.id` where present. A delivery's task takes precedence over any newly detached task. These joins use existing records. There is no fabricated parent across durable boundaries.

* `agentfletch.model` records attempt number and outcome. Time includes client waits and any buffering.
* `agentfletch.tool` records `tool.hash`, `call.hash`, dispatched, outcome and an optional bounded runner reason. Time includes eligibility and checkpoint work. A rejected span can have no native invocation.
* Spans use a UTC anchor and monotonic offsets. They are created retrospectively with no ambient parent or baggage. The web host disables automatic trace and baggage propagation on its own provider HTTP handler for inference and loopback inventory, even with the SDK off. This leaves unrelated HTTP clients and global propagation settings alone. IDs and SHA-256 hashes match the [log conventions](operational-logs.md) and can be linked or guessed. Never treat them as anonymous. No prompt, exception detail, argument, result, model reasoning or provider credential is included.

Coverage follows M9-equipped agents, including the host's scripted task profiles and local schedule registrations. Pi transports, browser interaction, Quartz firing delay, worker queue latency, raw HTTP, direct clients outside the runner and uninstrumented agents have no separate spans. Recovery reads do not re-emit settlements. Crashes, lost acknowledgements, unavailable SDK providers or throwing listeners can leave gaps. Inspect durable receipts before acting. Never retry an uncertain effect based on a missing signal.

## Library consumer

Use the following in the consuming process before constructing the agent. Pass `policy` as its middleware. Keep listeners alive through settlement and callbacks fast, trusted and nonblocking. With no middleware the runner creates no M9 trace. The existing observer works independently with diagnostics off.

```csharp
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AgentFletch;

using var metrics = new MeterListener();
metrics.InstrumentPublished = (i, l) => {
    if (i.Meter.Name == "AgentFletch") l.EnableMeasurementEvents(i);
};
metrics.SetMeasurementEventCallback<long>((i, n, tags, _) => Console.WriteLine($"{i.Name} {n}"));
metrics.SetMeasurementEventCallback<double>((i, s, tags, _) => Console.WriteLine($"{i.Name} {s} s"));
metrics.Start();
using var traces = new ActivityListener {
    ShouldListenTo = s => s.Name == "AgentFletch",
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    ActivityStopped = a => Console.WriteLine(a.OperationName)
};
ActivitySource.AddActivityListener(traces);
var policy = new AgentMiddleware {
    Telemetry = new(_ => { }) { EnableDiagnostics = true }
};
```

For an SDK example see the [private in-memory test](../web/tests/ProviderFixture/TelemetryCheck.cs). Run it with `AGENTFLETCH_OTEL=local dotnet run --project web/tests/ProviderFixture -- --telemetry`. The check also sends synthetic provider requests to an ephemeral loopback receiver before and during SDK activation. It checks for W3C and legacy correlation headers under deliberately supplied ambient activities. This tests the .NET transport boundary. It does not establish that a particular browser session supplied trace data or that an external proxy will never add headers.

Review privacy, bounded queues, resource attributes, access, retention and destination approval separately before considering any consumer-owned export.

## Dependency review

The web host alone references [OpenTelemetry 1.22.0](https://www.nuget.org/packages/OpenTelemetry/1.22.0) from the official OpenTelemetry owner ([source](https://github.com/open-telemetry/opentelemetry-dotnet/tree/2563321301c8ddaed308a00add77ecfaaa341bf5), [instrumentation guide](https://opentelemetry.io/docs/languages/dotnet/instrumentation/)). The net10.0 [lock](../web/Host/packages.lock.json) adds OpenTelemetry.Api and OpenTelemetry.Api.ProviderBuilderExtensions 1.22.0 (all Apache-2.0) and Microsoft's System.Diagnostics.DiagnosticSource 11.0.0 (MIT). See the [distribution inventory](../web/Notices/README.txt) for license and notice mappings. Core uses only BCL instrumentation.

At selection, package signature verification passed and NuGet reported no known vulnerabilities for the host graph. Recheck on upgrades with `dotnet restore web/Host --locked-mode -warnaserror -p:NuGetAuditMode=all`, `dotnet package list --project web/Host --vulnerable --include-transitive --no-restore` and `dotnet nuget verify <archive> --all` for each new archive. Verify the published inventory and notices with `web/tests/published.py`.
