# V3 local scheduling handoff

**The local app defaults to planning. On Linux the operator can opt into scripted runs.** The [local web host](../web/README.md) can save a draft, preview five times and inspect history. See [local script permissions](../web/README.md#opt-in-to-local-scripts-on-linux) for the finite grant and restart rules. Cloud chat credentials never enable unattended runs.

## Try one synthetic schedule

On a private Linux machine with .NET SDK 10.0.405, Node 24.22.3 and npm, start at the repository root. Use a clean shell without `AGENTFLETCH_*` settings, `OLLAMA_API_KEY` or `OPENROUTER_API_KEY`. Use only disposable data, a trusted local disk and a trusted browser profile without other untrusted localhost services. Keep both directories outside the checkout. Run each command separately and stop on error.

```sh
umask 077
(cd web/Client && npm ci --ignore-scripts && npm run build)
output=$(mktemp -d)
state=$(mktemp -d)
dotnet publish web/Host -c Release -o "$output" -warnaserror
dotnet dev-certs https --trust
AGENTFLETCH_LOCAL_SCHEDULES=Echo dotnet "$output/AgentFletch.Web.dll" "$state" 7246
```

1. Open https://localhost:7246 and enter the one-use code from `pairing.txt` in the state directory. Keep it private. Follow the [certificate and pairing guidance](../web/README.md) if browser trust needs a separate step.
2. Choose **Schedules → ＋ New schedule**. Set a title, select **Echo** and enter “Library opens at nine.” Choose **Fixed interval**, a UTC start in the past and **1** minute. **Preview times** shows the next five slots. **Save draft** leaves the schedule paused.
3. Enter **5** grant minutes, choose **Grant scripted access**, then **Enable schedule**. Try **Run now** once. Use **Refresh status → History → View run** to inspect the admission and outcome. Wait for a minute boundary and refresh again. Expect another run ID on the same thread.
4. **Pause schedule** stops new admissions. An active run has its own **Cancel this run**. **Revoke grant** stops further dispatch. Signing out only ends the browser session. Editing removes the grant.
5. Stop with Ctrl+C. In the same shell run `AGENTFLETCH_LOCAL_SCHEDULES=Echo dotnet "$output/AgentFletch.Web.dll" "$state" 7246`. Pair again, confirm the history and revoked grant, then stop. Keep the whole stopped state directory together if retaining evidence. Never reuse a personal database.

## What the integrated review established

| Boundary | Evidence and limits |
| --- | --- |
| Authority | The owner, schedule, revision, thread, registered agent and expiring grant are checked at admission and dispatch. The operator selects local scripts. Each grant covers three runs. One local call per run, no tools, no external model. Stale tabs cannot revive a revoked grant. |
| Time | SQLite owns history and the cursor. Quartz 4.10.1 projects one-shot IDs into a separate SQLite file. A matching early callback repairs a consumed trigger without advancing. Stale generations cannot undo a pause. Busy scheduled work retains only the latest unclaimed slot. Offline catch-up defaults to the latest within 60 minutes, configurable from 0 (disabled) to 1440. Resume creates a new boundary. |
| Clock changes | Wall times use IANA zones. By default, gaps move to the first valid minute and repeated times fire once at the earlier instant. Owners can instead skip a gap or choose the second occurrence. The preview shows local resolution and UTC. Elapsed intervals use UTC. |
| Settlement | The configured default is 20 minutes. Scripted agents cap this at two. A timeout request does not settle work. A separate held-tool rehearsal shows the unresolved effect even after timeout. A process killed with a live script lease leaves the schedule blocked for review. Inspect history and revoke remaining access. There is no automatic replay or clearance button. |
| Maintenance | Keep recurrence independent of Quartz, transactional admission in the SQLite adapter and execution in AgentRunner. Preserve the owner and grant fences when adding hosts. Another database provider, distributed timers and ordinary-host live scheduling remain unverified. |

The [baseline](https://github.com/ricardodemauro/AgentFletch/actions/runs/53009125753) passed 493 local .NET tests and 22 offline controller tests. [Recovery review](https://github.com/ricardodemauro/AgentFletch/pull/171) added a consumed-trigger assertion and a process-kill scenario. All 25 focused ledger tests passed on the [corrected tree](https://github.com/ricardodemauro/AgentFletch/tree/09d04b0c8dd585a082012956dc0688de29f2b7df). The prior V2 browser regression covered pairing, queue controls, restart, reconnect, crash recovery and all three delegation modes on the baseline. The [published browser checks](../web/README.md#opt-in-to-local-scripts-on-linux) used Chromium desktop and 390 × 844 emulation. The real Quartz case observed a completed scheduled run after sign-out, grant expiry, revocation across tabs and restart. Fixed-clock tests cover deadline and DST cases separately. These browser checks used emulation for phones and did not measure provider latency.

## One-shot pilot result

On 31 December 2026, a real Quartz callback awakened one synthetic assignment on [the reviewed build](https://github.com/ricardodemauro/AgentFletch/commit/d1a5873c1456d8f8941e76d83a6086c4f16f366e). SQLite recorded one admission receipt and one completed AgentRunner run on the schedule’s own thread. The model answered the opening-hour question correctly. The [test-only IChatClient](../tests/AgentFletch.IntegrationTests/SchedulePilotTests.cs) used an [isolated controller](../web/tests/schedule_pilot.py) with a single-use reservation and a ten-minute grant.

| Measurement | Observed |
| --- | --- |
| Ollama `gpt-oss:120b` | One request, 255 bytes, zero tools, no retry or fallback |
| Tokens | 89 input including 48 cached, 67 output with a 256-token limit including reasoning |
| Cost | **$0.00005** in both reported usage and balance debit. The conservative preflight estimate of $0.0198144 used 131,072 uncached input tokens and the full output limit. The approved $0.02 budget was an estimate without a provider-enforced ceiling. |
| Elapsed | 33.95 seconds from run start to end, including buffered response verification and account reconciliation |
| Closure | Grant revoked before expiry, schedule paused, zero active runs and zero remaining triggers. Reopening the stores returned the same receipt without another dispatch. |

The [acceptance record](v3-scheduling.md#isolated-live-acceptance) separates this operator-run pilot from CI and the browser walkthrough. The ordinary host has no live model scheduling. No recurring live execution was authorized.

## Next decision

Close local scheduling and the one-shot pilot. Decide separately whether ordinary-host live schedules are needed before voice design. Enabling them would require owner-approved model and data scope, expiring permissions, aggregate spend controls and recovery for uncertain billing. A publication workflow would also need bounded source records to prevent duplicates across runs.

See the [design and implementation record](v3-scheduling.md) and [V2 evidence limits](v2-handoff.md). Full live linked and detached browser delivery, revised Skill Author output and independently verified retrieval egress remain open.

## Native draft tools for consuming applications

The host may explicitly give an ordinary planner the deferred operations in [DraftTools.Tools](../src/AgentFletch.Scheduling.Sqlite/DraftTools.cs) in its AgentDefinition. See the [scripted consumer](../web/tests/ProviderFixture/DraftFixture.cs). No web conversation receives them automatically. Bind a fresh instance to the authenticated schedule owner, ordinary thread, caller ID, expiry, registry and a small allowlist of public target labels and descriptions. Supply live, synchronous, nonblocking checks for caller authority and the current target registration. Invalidate them on revocation or registration replacement. Do not derive these values from the model. Access covers this owner's drafts by this caller ID across its authorized conversations, including owner revisions. Use separate caller IDs for separate scopes.

- `list_agents {}` returns only permitted tool-free planning candidates in ID order. No execution or delegation permission follows from discovery. Use `list_schedules` with offset zero and follow each non-null next offset, including on empty filtered pages. Use `get_schedule` with an ID to see the current plan, state, version and revision.
- `create_schedule` takes a fresh operation UUID, agent ID and plan. Supply title, instruction, IANA zone, HH:mm time and unique days (Sunday 0 through Saturday 6). Timeout defaults to 20 minutes, catchUp to 60. Gaps move to the first valid minute and repeats use the earlier instant. `update_schedule` requires ID, current version, fresh operation and complete replacement plan. `archive_schedule` requires ID, version and fresh operation and retains history. Only paused drafts without a planning or run history can change. Archived drafts are read-only.
- Keep an operation UUID and payload stable for the same intent. Successful repeats return current state. For `invalid_check_plan` correct the inputs. For `unavailable_check_access` ask the owner. For `conflict_refresh_before_acting` inspect the latest draft before deciding. If interrupted, inspect the ledger and reconcile pending provisioning with the owner before any further action. Never retry uncertain effects blindly.

These drafts use the planning-only binding. Open Schedules in the ordinary planning app to inspect them. They cannot become executable by switching on local scripts. The owner must separately create and authorize any executable plan.

### Enable the scheduling recipe

The web build includes [scheduling-v1](../web/Host/Skills/scheduling-v1/SKILL.md) outside the browser assets. A consuming application can copy the directory under a trusted skill root or use the published directory directly. Register it for just the planner, then run the resolved definition.

```csharp
var root = Path.Combine(AppContext.BaseDirectory, "Skills");
var planner = new AgentDefinition("Planner", "Plan only", model, drafts.Tools);
var registry = new AgentRegistry([
    new AgentRegistration(planner, allowedSkills: ["scheduling-v1"], skillRoot: root)
        { OnDemand = drafts.Menu }
]);
var effective = registry.Get(planner.Id).Definition;
```

A shared root may instead be supplied as globalSkillRoot. Each registration still needs the explicit skill name. Here drafts is the caller-bound DraftTools instance. Give the planner a fresh binding and conversation. The model lists skills, loads scheduling-v1 and invokes the disclosed operations through call_tool. A new run needs a new load. Draft operations reject direct model calls even if installed without a menu. Recipe text alone cannot authorize an operation.

Revocation stops new access. It does not erase successful results from the transcript. Never reassign a previous conversation to a different owner or a narrower visibility scope. Start a new thread and use a distinct caller ID for the new scope.
