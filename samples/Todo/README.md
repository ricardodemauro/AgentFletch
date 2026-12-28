# Thread checklists

The [web demo](../../web/README.md) and [packaged SQLite console](../Sqlite/Program.cs) share a local mock model and the same native tool. For another provider, include **TodoTool.cs** in the consuming app. It uses the AgentFletch package and BCL only. Supply the same store used by the runner and a trusted host authorization predicate.

```csharp
using AgentFletch.Tools.Todo;

var agent = new AgentDefinition("planner",
    "Use write_todo to maintain a working list. Keep item ids stable. " +
    "Read current on conflicts and ask before discarding newer work.",
    client, tools: [new TodoTool(store)],
    allowTool: (context, call) => call.Name == TodoTool.ToolName &&
        mayEditChecklist(context.ThreadId));
```

Only the host grants access. The model never supplies an owner, thread, run or task ID. Reserve the tool name for this contract throughout a thread. An authorized handoff writer shares the same checklist by thread ID. A writer also gets read access through the result. Agents that see shared history may see previous items even if denied writes, so grant history accordingly. Child threads and unrelated conversations have independent lists. The local Checklist never uses a provider. The web host also supports a separately granted Cloud checklist on Ollama. Neither profile delegates. No scheduled work is created.

## Contract

```json
{"expectedVersion":0,"items":[{"id":"slides","title":"Review slides","status":"in_progress"}]}
```

Send the whole desired list in order, including completed items to retain. An empty array clears it. Versions start at zero. Up to 20 unique case-sensitive IDs use 1–32 ASCII letters, digits, underscores or hyphens. Each trimmed single-line title has 1–120 UTF-16 code units. Status is pending, in_progress (at most one), or completed. Retain IDs when editing or reordering. The local mock starts a fresh set of IDs on an explicit new Plan. Its model middleware supplies the current list from the authorized thread for each call, even after older turns leave the context window. A provider host can use the same hook to supply the projection to a trusted adapter. Budget for the input, serialized arguments and result.

Valid native calls return `{schema:"todo.v1",outcome,current:{version,items}}`. Only **applied** advances the version. **unchanged**, **invalid** and **conflict** return current state without modifying it. Treat a conflict as a request to review current state, never retry blindly. Missing or extra fields, type and declared length violations, and denied grants follow the runner's normal tool rejection path before execution.

## Durability

The tool computes a proposed replacement under the active thread lease. Its only effect is the successful result checkpoint. The EF Core SQLite store already commits the invocation and transcript together. `TodoTool.Read(snapshot)` checks successful receipts in journal order against the inputs and preceding version. Pending, rejected and uncertain attempts do not advance state. A crash before the result leaves the previous list. After commit the new list survives a failed continuation or lost acknowledgement. Replaying the same version cannot apply a second change. Existing recovery policies still apply to interrupted runs. Preserve receipts when retaining a thread. This projection trades a linear read of the journal for avoiding another table and a second commit boundary.

Run `python3 scripts/verify-packages.py` for the isolated CLI consumer. It opens the SQLite store between turns, plans two items, starts and completes work, repeats a completion and checks stable IDs and versions. Run the published browser suite in the web README for desktop and mobile checks.
