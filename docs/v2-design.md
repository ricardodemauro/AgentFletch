# AgentFletch v2 design and milestones

T01 implementation for #42 and #43 on accepted v1 main `f4fb879cf6e0c902fdc277871d458cc9c53e4641`.
T01 and [T02](t02-handoff.md) are merged. [T03](t03-linked-delegation.md) is merged. [T04](t04-detached-workers.md) is merged. [T05](t05-durable-tasks.md) and [T06](t06-package-cli.md) are implemented. See the [local handoff](v2-handoff.md) for current evidence.
[V1 architecture](architecture.md) remains the contract for existing callers.

## Product roadmap

V2 prioritizes the reusable agent library and practical local chat workflows. A temporary private preview is optional for testing. Scheduling and voice remain deferred. Permanent hosting moves to **milestone 5**, with no deployment implied by the existing opt-in host code. This product sequence is separate from the historical v1 engineering milestones.

## T01 · Predefined agents (#43)

Keep the existing seven-parameter AgentDefinition constructor, AgentRunner entry points
and ToolContext intact. Add a sealed immutable AgentRegistration alongside the
definition so plain v1 runs need no registry. Reuse Id, Instructions, Model,
Tools, AllowTool, Middleware and Limits. A local registry holds configuration only.
Threads own conversation state. The application owns concurrent-safe clients and tools.

C# usage with application-supplied clients, native tools and paths

```csharp
var lead = new AgentDefinition("lead", "Coordinate reviews.", leadClient);
var reviewer = new AgentDefinition("reviewer", "Review changes.", reviewClient, [readDiff]);
var registry = new AgentRegistry([
    new AgentRegistration(lead, allowedTargets: ["reviewer"]),
    new AgentRegistration(reviewer, allowedSkills: ["review", "style"],
        skillRoot: reviewSkills, workspace: new AgentWorkspace(reviewDir, [sharedDocs]))
], globalSkillRoot: commonSkills);

var active = registry.Get("lead"); // trusted application entry
if (registry.TryResolveTarget(active.Definition.Id, "reviewer", out var target))
{
    var thread = await runner.CreateThreadAsync(target.Definition.Id);
    await runner.RunAsync(target.Definition, thread.Id, "Review the sample diff.");
}
```

This demonstrates a standalone app-created thread. T01 provides no transfer or spawn.
Public signatures (members only)

```csharp
// AgentWorkspace
public AgentWorkspace(string? root = null, IEnumerable<string>? sharedRoots = null);
public string? Root { get; }
public ImmutableArray<string> SharedRoots { get; }

// AgentRegistration
public AgentRegistration(AgentDefinition definition,
    IEnumerable<string>? allowedTargets = null, IEnumerable<string>? allowedSkills = null,
    string? skillRoot = null, AgentWorkspace? workspace = null);
public AgentDefinition Definition { get; }
public ImmutableArray<string> AllowedTargets { get; }
public ImmutableArray<string> AllowedSkills { get; }
public string? SkillRoot { get; }
public AgentWorkspace? Workspace { get; }

// AgentRegistry
public AgentRegistry(IEnumerable<AgentRegistration> agents, string? globalSkillRoot = null);
public AgentRegistration Get(string id);
public bool TryResolveTarget(string sourceId, string targetId,
    [NotNullWhen(true)] out AgentRegistration? target);
```

- Snapshot inputs at construction. Use ordinal IDs matching AgentRunner.EpisodeAsync.
  Registered agent IDs and target grants must be well-formed UTF-16. Registration
  rejects unpaired surrogates before UTF-8 persistence can turn them into another
  agent's ID. Supplementary characters and literal U+FFFD remain distinct.
  Reject blank, duplicate and unknown configured IDs, including dangling grants.
  Get throws KeyNotFoundException on unknown ID. Failed resolution returns false
  and null for unknown or denied IDs. No implicit self, reverse or transitive grant.
  Explicit self-grants permit separate instances. A grant permits targeting only.
  Later operations also require their explicit native tool, policy and capacity.
  Derive the source from trusted ownership, never from model arguments.
- Return the registered target's own effective definition. Never union grants or
  transfer caller middleware, tools, workspace or skill text. A specialist may have
  different app-granted tools. ToolRegistry controls declared capabilities.
  AllowTool can further deny individual calls, including after middleware rewrites
  and at dispatch (ToolPlan). Skill text cannot register tools or authorize actions.
- Optional trusted global and per-registration roots each use
  `<root>/<skill-id>/SKILL.md`. All registrations can opt into the global catalog.
  A registration's own catalog is visible only to that registration unless the
  app explicitly supplies the same path elsewhere. Use an ASCII letter or digit
  first, then ASCII letters, digits, hyphens or underscores. Matching is ordinal
  and case-sensitive. No recursive search or automatic repository scan. Enumerate immediate
  names and match exactly before reading allowlisted files only. Empty list selects
  none. Restricted wins over global for the same ID, then compose by ordinal ID.
  Reject duplicate grants, missing selections, ambiguous matches, unreadable or
  malformed selected files and linked entries. Never silently fall back on errors.
  Treat existing UTF-8 Markdown including front matter as instruction text only.
  Reject blank text, NULs and malformed UTF-8. Strip an optional UTF-8 BOM.
  No YAML dependency, script execution or referenced file loading. Skill text is
  supplied to the model as system instructions. Only select trusted sources.
  Supply stable directories and regular files. A selected link or reparse point
  is rejected but ancestor links, concurrent changes and resource isolation
  remain the application's responsibility. Configuration and I/O errors surface
  during registry creation before any model call.
- Resolve once at registry creation. For selected skills return a new immutable
  registration with a definition containing base instructions plus delimited skill
  text once. Preserve original tool descriptors and policies via an internal copy.
  Each entry adds `\n\n## Skill: <id>\n` followed by the file body.
  Bound each file read by the remaining MaxContextBytes including the header.
  ModelHistory.Select
  still accounts for tools, current input and recent complete history. No synthetic
  transcript messages. Re-registering an effective definition starts from the
  original base instructions and reloads only the new registration's selections.
  Existing snapshots never reload automatically.
- Workspace paths are optional host metadata. Require fully qualified paths,
  normalize with Path.GetFullPath, reject blank, traversal and duplicate entries.
  Compare normalized workspace paths ordinally, ignoring case on Windows.
  No existence requirement, directory creation, working-directory change, model
  disclosure or file grant. Shared roots are explicit per recipient. The app binds
  native tools to those paths and enforces authorization, sandboxing, symlink
  safety and coordination of files, tabs and other resources. No framework leases
  on resources. No filesystem I/O without configured skill discovery.

## T01 acceptance matrix

| Fixture | Required evidence |
|---|---|
| Two registrations and mutated source lists | Stable snapshots, exact ID matching, invalid and dangling grants rejected, unknown/denied/reverse paths yield no target. |
| Two concurrent threads of one target | Scripted IChatClient sees distinct histories, separate run IDs and no cross-thread writes. Wrong owner rejected without mutation. |
| Global and restricted temporary skills | Verify actual system text, precedence and stable order across creation orders. Unlisted and other-agent content absent. Reuse without duplication. Original v1 instructions unchanged. |
| Malicious skill requests a caller-only tool and a policy-denied tool | Inspect declarations, correlated rejection, zero invocations even after rewrite, and one successful authorized control call. |
| Missing, malformed, linked, ambiguous or oversized skills and invalid paths | Deterministic configuration failure without partial scope or provider call. Verify context overflow with input and tool schemas. |
| Absent or nonexistent workspace and explicit shared paths | No implicit fallback, creation, host path in model requests or automatic tool. Separate grants survive normalization. |
| V1 consumers | Unchanged no-DI ConsumerTests, CoreDependencyTests, recovery, queue, abort, transport, package consumer and terminal regressions. |

## Ordered contracts after T01

One .NET 10 AgentRunner loop with IChatClient for model I/O. One active run per
thread. Enforce configurable depth and concurrent child limits atomically before
admission, including repeat IDs. Count ancestry across modes. Review limit scope,
values and saturation behavior before enabling execution. No scheduler in v2.

1. [**T02 #44**](t02-handoff.md) transfers one human-facing owner at a settled turn boundary on
   the same thread. Persist previous owner and return only to that owner.
   Both directions immediately admit a new run after durable source settlement.
   Pending input blocks the switch. Default to depth one without active cycles.
   Current v1 owner checks and history projection require explicit changes here.
   Carry objective, relevant context, prior decisions, constraints and expected
   result plus up to two complete text exchanges by default on transfer only. Never expose unrestricted history.
   Test competing prompts, return, abort and interrupted effects.
2. [**T03 #45**](t03-linked-delegation.md) starts a linked child with unique thread, runs and checkpoints.
   Require a task brief, optional scoped history and parent-only questions.
   With continue_parent enabled the parent proceeds. Otherwise release the run
   while waiting. A question or result can resume the parent. Correlate answers
   to the same task and child. Test both paths, duplicates, failure and cancellation.
   The default is to wait. Abort follows active links only.
3. [**T04 #46**](t04-detached-workers.md) adds optional AgentFletch.Workers referencing core, with app-owned
   start/stop, no mandatory hosting or DI. Detached submission immediately returns
   a stable task ID. Parent may finish. Configure completion and clarification wakes
   separately. Serialize busy-parent delivery, admit an idle parent once and respect
   aborted queue pause. Parent abort leaves workers alive. Cancel a task by ID.
   Test concurrent workers, disabled wakes, shutdown and claim races.
4. [**T05 #47**](t05-durable-tasks.md) adds EF Core SQLite in the storage adapter. Verify migration,
   reopen, competing processes, rollback and parity with the in-memory contract.
5. **T06 #48** exercises all modes in a package-only CLI with mock HTTP, harmless
   native tools and disposable SQLite. Independently review design and behavior.
   Child observation is opt-in and read-only. Preserve pinned Pi v1.11.0
   stdio/WebSocket subset throughout. No new wire types or direct child input.

### Shared task semantics for later review

Propose a Guid task ID distinct from thread/run IDs for linked and detached work.
Retain parent thread, originating run, child thread, target, brief, mode, lineage,
progress and terminal outcome. A question ID survives retries. Deduplicate answers
by task and question, and deliveries by task and stable notification ID at the
receiving thread. A run ID changes on resume. T03 establishes correlation.
T04 introduces the dedicated provider-neutral task store and in-memory implementation.
Keep a shared contract in core only where required by both modes. No T01 store API.

Store operations need atomic creation, exclusive claim, owner/version-checked
transition, correlated answer, cancellation, and outcome plus pending delivery in
one commit. Persist receipt with parent acceptance before acknowledging delivery.
On restart reconcile committed receipts and resume only proven safe work.
Never reclaim based on elapsed time alone or replay an uncertain external effect.
Quarantine interrupted effects pending reconciliation. Test a crash between
acceptance and acknowledgment. Idempotent delivery cannot guarantee exactly-once
external effects.

Each issue requires independent review of the exact head, corrected findings,
audited restore, build, full tests, format, migration and package checks, approved
merge and verified main CI before the next issue. No dependency or version change
without Ricardo's explicit approval, including tests. No release or deployment.
