# Troubleshoot a local run

The [published web app](../web/README.md#run-the-published-app) defaults to no operational log. In the local launch subshell, **after** clearing optional environment settings, replace the launch command with the following. Use a new private directory outside the web root. Stop the process normally to flush the console queue.

```bash
umask 077
logs="$(mktemp -d)" || exit 1
printf 'Private log directory %s\n' "$logs"
AGENTFLETCH_LOG=json dotnet AgentFletch.Web.dll "$data" 2>"$logs/operations.log"
```

Use `warnings` instead of `json` for warnings and errors only. Unset or unrecognized values disable this sink. Keep stderr private and delete it when troubleshooting ends. Other process diagnostics, including startup failures, can also use stderr and are outside the structured stream. Never publish a raw capture. No changes to pairing, credentials, grants, application verbosity or schedule activation are required.

## Reading the events

Each JSON line in category `AgentFletch.Operations` has UTC `Timestamp`, `LogLevel`, numeric `EventId` and fields under `State`. Time is the observation time. Elapsed values use monotonic whole milliseconds. For example, find a known run or task with these commands, substituting its actual ID locally.

```bash
grep -F '"TaskId":"00000000-0000-0000-0000-000000000001"' "$logs/operations.log"
grep -F '"RunId":"00000000-0000-0000-0000-000000000002"' "$logs/operations.log"
```

| ID and event | Fields and interpretation |
| --- | --- |
| 1001 run.settled | ThreadId and RunId identify one confirmed terminal run. AgentHash identifies the effective agent. TaskId and DeliveryId join a claimed question, answer or result to its task. A detached assignment may also have a task ID. Provider and Model label the configured route, including local/scripted. Status, Failure, ElapsedMs, ModelCalls and ToolCalls summarize the turn. Failed is warning, Interrupted is error, cancellation and completion are informational. |
| 1002 model.attempt | RunId, Number, Outcome and ElapsedMs per attempted dispatch including middleware exit. EstimatedInputTokens comes from a configured context budget. InputTokens, OutputTokens and TotalTokens are reported usage only. Null means unavailable. Failed or rejected attempts are warnings. No inferred billing or retryability. |
| 1003 tool.receipt | Join RunId and CallHash to the stored invocation. ToolHash identifies the checkpointed name. Dispatched records whether invocation reached native code. Rejected is a warning with a safe Reason such as invalid_arguments, skill_not_loaded, permission_denied, skipped for a blocked batch member or a generic rejected. Uncertain is an error. Succeeded means the tool returned, including a typed refusal such as a denied fetch. Inspect the typed outcome before claiming a result. |
| 1004 schedule.wake | ScheduleId, OccurrenceId, ThreadId and RunId join a local script wake to History. settled means execution returned. observed means a prior admission receipt was found. stop_unconfirmed or unconfirmed are warnings with unknown run ID. Inspect History and durable ownership before acting. |

AgentHash, CallHash and ToolHash are uppercase SHA-256 over UTF-8 identity ID, provider call ID and tool name respectively. They allow local receipt lookup without embedding untrusted strings. They remain linkable and guessable. Treat them and all IDs as private metadata.

## Recovery and coverage

* Follow TaskId to each RunId, then inspect model attempts and tool receipts for that run. Correlate by ID even when worker events interleave. Check the task panel or schedule History for authoritative state.
* ToolCalls counts proposals, including rejected proposals. A corrected call has its own receipt. A guard can stop a run before the first model dispatch. A failed attempt and a rejected run can coexist when sensitive output is blocked.
* Failure Timeout and Status Cancelled are distinct. Neither proves rollback. Even Dispatched false can have an Uncertain receipt when authorization changes after the executing checkpoint. Keep the hold, verify the destination and reconcile with the owner. Never replay based on a missing log, cancellation or elapsed time.
* M9 emits after settlement. The dedicated console provider drops on saturation (256 entries). Process loss, early disposal, a failed commit, sink failure or filtering can leave gaps. A waiting tool will not yield a terminal event until it stops. Keep the database as the authority.
* This covers Echo, Outline, local checklist and research, standard configured model chat, named reviews, local workshop and review agents, and opt-in local script execution. The Pi transport and CLI keep their existing wire and output behavior. No raw HTTP, Pi payload, Quartz internals, scheduler scans, owner review endpoints or dedicated authoring, editing and planner workflows are instrumented here. Startup guidance and the existing worker shutdown warning remain separate.
