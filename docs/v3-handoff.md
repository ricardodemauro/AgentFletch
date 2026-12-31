# V3 local scheduling handoff

**Use the ordinary app for planning and the separate Linux fixture for synthetic execution.** The [local web host](../web/README.md) can save a draft, preview five times and inspect history. It has no active timer or Run now path. Cloud chat credentials never enable unattended runs.

## Try one synthetic schedule

On a private Linux machine with .NET SDK 10.0.405, Node 24.22.3 and npm, start at the repository root. Use a clean shell without `AGENTFLETCH_*` settings, `OLLAMA_API_KEY` or `OPENROUTER_API_KEY`. Use only disposable data, a trusted local disk and a trusted browser profile without other untrusted localhost services. Keep both directories outside the checkout. Run each command separately and stop on error.

```sh
umask 077
(cd web/Client && npm ci --ignore-scripts && npm run build)
fixture=$(mktemp -d)
state=$(mktemp -d)
dotnet publish web/tests/ProviderFixture -c Release -o "$fixture" -warnaserror
dotnet dev-certs https --trust
dotnet "$fixture/ProviderFixture.dll" "$state" 7246 --script-init
```

1. Open https://localhost:7246 and enter the one-use code from `pairing.txt` in the state directory. Keep it private. Follow the [certificate and pairing guidance](../web/README.md) if browser trust needs a separate step.
2. Choose **Schedules → ＋ New schedule**. Set a title, select **Echo** and enter “Library opens at nine.” Choose **Fixed interval**, a UTC start in the past and **1** minute. **Preview times** shows the next five slots. **Save draft** leaves the schedule paused.
3. Enter **5** grant minutes, choose **Grant scripted access**, then **Enable schedule**. Try **Run now** once. Use **Refresh status → History → View run** to inspect the admission and outcome. Wait for a minute boundary and refresh again. Expect another run ID on the same thread.
4. **Pause schedule** stops new admissions. An active run has its own **Cancel this run**. **Revoke grant** stops further dispatch. Signing out only ends the browser session. Editing removes the grant.
5. Stop with Ctrl+C. In the same shell run `dotnet "$fixture/ProviderFixture.dll" "$state" 7246 --script-reopen`. Pair again, confirm the history and revoked grant, then stop. Keep the whole stopped state directory together if retaining evidence. Never reuse a personal database.

## What the integrated review established

| Boundary | Evidence and limits |
| --- | --- |
| Authority | The owner, schedule, revision, thread, registered agent and expiring grant are checked at admission and dispatch. Only the fixture supplies the scripted runtime. One local call per run, no tools, no external model. Stale tabs cannot revive a revoked grant. |
| Time | SQLite owns history and the cursor. Quartz 4.10.1 projects one-shot IDs into a separate SQLite file. A matching early callback repairs a consumed trigger without advancing. Stale generations cannot undo a pause. Busy scheduled work retains only the latest unclaimed slot. Offline catch-up defaults to the latest within 60 minutes, configurable from 0 (disabled) to 1440. Resume creates a new boundary. |
| Clock changes | Wall times use IANA zones. By default, gaps move to the first valid minute and repeated times fire once at the earlier instant. Owners can instead skip a gap or choose the second occurrence. The preview shows local resolution and UTC. Elapsed intervals use UTC. |
| Settlement | The configured default is 20 minutes. Scripted agents cap this at two. A timeout request does not settle work. A separate held-tool rehearsal shows the unresolved effect even after timeout. A process killed with a live script lease leaves the schedule blocked for review. Inspect history and revoke remaining access. There is no automatic replay or clearance button. |
| Maintenance | Keep recurrence independent of Quartz, transactional admission in the SQLite adapter and execution in AgentRunner. Preserve the owner and grant fences when adding hosts. Another database provider, distributed timers and live agent execution remain unverified. |

The [baseline](https://github.com/ricardodemauro/AgentFletch/actions/runs/53009125753) passed 493 local .NET tests and 22 offline controller tests. [Recovery review](https://github.com/ricardodemauro/AgentFletch/pull/171) added a consumed-trigger assertion and a process-kill scenario. All 25 focused ledger tests passed on the [corrected tree](https://github.com/ricardodemauro/AgentFletch/tree/09d04b0c8dd585a082012956dc0688de29f2b7df). The prior V2 browser regression covered pairing, queue controls, restart, reconnect, crash recovery and all three delegation modes on the baseline. The [published browser checks](../web/README.md#paired-schedule-simulation) used Chromium desktop and 390 × 844 emulation. The real Quartz case observed a completed scheduled run after sign-out, grant expiry, revocation across tabs and restart. Fixed-clock tests cover deadline and DST cases separately. Physical phones and real provider latency remain untested here.

## Next decision

Accept local planning and scripted execution independently of live activation. Before a live pilot, choose one exact model and account, allowed data, expiry, per-run and aggregate spend limits, and a fail-closed settlement procedure for unknown responses. Start with a single synthetic, tool-free assignment under a separate opt-in grant. Require durable usage reconciliation and crash review before authorizing another dispatch. A recurring publication pilot also needs a bounded source record to prevent duplicate reports. Thread identity alone cannot guarantee model recall.

See the [design and implementation record](v3-scheduling.md) and [V2 evidence limits](v2-handoff.md). Full live linked and detached browser delivery, revised Skill Author output and independently verified retrieval egress remain open.
