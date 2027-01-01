# V2 local handoff

**Recommendation — accept the local, single-owner workflows with the limits below.** Keep full live multi-agent delivery and external retrieval open. This is a development handoff. It makes no release or remote-hosting claim.

## Run one private conversation

Follow [Run the published app](../web/README.md#run-the-published-app) and [Check your first conversation](../web/README.md#check-your-first-conversation) for a clean Linux launch, Echo, reload and re-pairing after restart. The published app needs the ASP.NET Core 10 runtime. The optional Skill Author validator also requires /usr/bin/python3.

Keep the app on loopback. Localhost cookies span ports. Avoid untrusted local HTTPS services, shared storage, sync clients and concurrent external writers. Stop the host before copying **the entire private directory** for backup. A database-only restore loses authorization and effect records. See [operator recovery](../web/README.md#operator-guide-for-unresolved-effects) before touching an interrupted operation.

### First session without provider keys

After pairing, try these [#89](https://github.com/ricardodemauro/AgentFletch/issues/89) workflows on the local host.

| Try | Check |
| --- | --- |
| Send several lines to Outline, add a follow-up and press Stop while streaming. | Check the saved outcome and any paused input separately before choosing **Resume queue** ([#238](https://github.com/ricardodemauro/AgentFletch/pull/238)). |
| Start [Task review](../web/README.md#same-thread-task-review) with one task per line and an @name on each. | Read the current owner above the timeline and follow Lead → Reviewer → Lead in the same chat ([#240](https://github.com/ricardodemauro/AgentFletch/pull/240)). |
| Open two [Workshop planner](../web/README.md#linked-workshop-plan) chats. Change the unsent settings in one and switch back. | Each chat keeps its own draft settings during the switch ([#242](https://github.com/ricardodemauro/AgentFletch/pull/242)). Submit once and check the linked Supplies result. |

These are scripted local agents. For optional [schedule drafts](../web/README.md#manage-drafts-in-local-chat), restart with the documented planner option and keep execution disabled.

## Which agent can do what?

| Choice | Authority and first useful action |
| --- | --- |
| Echo, Outline, Checklist and local workshop agents | Offline practice for chat, lists and the three task modes. Assistant and Editor are separate, tool-free cloud text profiles. |
| [Personal and named agents](../web/README.md#give-named-agents-different-skills) | Personal can maintain a thread checklist. File inspection needs its own read-only export. Ask a granted agent to inspect requirements with glob, grep and read_file. Skill text confers no permissions. Named delegation needs an explicit edge. A reviewer cannot edit the parent's checklist. |
| [Workspace Editor](../web/README.md#workspace-editor-opt-in-local-linux) | Separate Linux grant for named public notes, up to 2 KiB printable ASCII with LF. Start with **List**. Inspect both versions and approve only the intended digest. The model has no write tool. The owner can authorize one native create or revision-checked edit. |
| [Skill Author](../web/README.md#skill-author-local-linux-only) | Reserve a dedicated DDGS draft folder. Offline proposals are dry runs. Only the exact first command `Draft ddgs-docs` in a fresh offline chat requests creation. Cloud proposals require separate owner approval of the digest. Both modes share one create attempt. The draft never runs or activates itself. |
| [Researcher](../web/README.md#offline-documentation-lookup) | Enable the offline profile and ask what limits results. A search hit is a lead. A typed refusal remains **Not retrieved** even when the tool invocation succeeded. The approved citation uses synthetic metadata. |

Keep provider keys server-side. Send only public material to cloud profiles, including workspace content and prior context. A profile change can make old conversations read-only. Sign-out blocks further admission. It does not undo accepted work. Use Stop for the parent and explicitly cancel detached work by task ID.

## Evidence and limits

The original handoff baseline was [2382774a](https://github.com/ricardodemauro/AgentFletch/commit/2382774a69ff399e3960a20c873483e4ce799993). [#151](https://github.com/ricardodemauro/AgentFletch/pull/151) rechecks the owner session after binding a new conversation request. [PR CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/52904582047) and [main CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/52905696908) passed on identical trees. The published-host regression holds the body until sign-out and requires HTTP 401 with no additional SQLite thread or catalog marker.

The earlier audit baseline [71aa9689](https://github.com/ricardodemauro/AgentFletch/commit/71aa9689c7d61976c40190e28edeb4cb04061564) passed [CI](https://github.com/ricardodemauro/AgentFletch/actions/runs/52902959763). The audit used an isolated Release publish. Chromium showed all three newer profile guides and the composer at 1280×820 and 390×844 without page-width overflow. This was viewport evidence only.

| Path | Verified | Limit |
| --- | --- | --- |
| Library and packages | Isolated consumers, durable SQLite recovery, ordered Pi parity across stdio and WebSocket. [#56](https://github.com/ricardodemauro/AgentFletch/issues/56) records live CLI C1–C3 and compound filesystem work. | CLI success cannot certify Angular delivery or other database providers. |
| Local chat and tools | Scripted browser sessions cover queues, cancellation, restart, consent and denied grants. Live Directory recall, checklist completion and a disposable Workspace Editor edit passed bounded checks. | Historical estimate discrepancies remain open. Revised Skill Author passed separate live proposal flows for owner rejection and digest-approved local creation. Neither activated a skill. |
| Named agents | Live Analyst read-only brief with citation typography and restart wording caveats. DeepSeek same-thread transfer and return passed four settled exchanges, three runs and reopen. | Metered responses were buffered. Interactive streaming latency remains unmeasured by those runs. |
| Linked and detached | Scripted panels cover complete delivery and reopen. An early live linked run stopped before child tool dispatch. A later [#211](https://github.com/ricardodemauro/AgentFletch/issues/211) run reached parent answer and child read, then exceeded an unstated fixture length limit. Detached live reached clarification, wake and read. | Neither full live path passed. The discarded array shape and later report facts remain unknown. A synthetic report refusal alone establishes no runtime defect. |
| Retrieval | Offline package and web provenance, destination checks and refusal handling. | [#84](https://github.com/ricardodemauro/AgentFletch/issues/84) requires independently verified egress. The DDGS challenge and unexpected search HTML remain separate blockers. |

Use the [delivery gate and historical stops](../web/README.md#v2-delivery-acceptance-record) for any stronger claim. Keep the linked gate open until the scripted budgets and a separately authorized complete live delivery satisfy it. Evaluate detached delivery separately. Do not repeat paid trials to optimize wording.

## Maintenance priorities

- Reuse the core runner and registry APIs. Keep archived inspection separate from live worker dispatch. The host binds the owner catalog, provider adapters and worker lifecycle. The protocol adapter owns Pi mapping. EF Core and SQLite-specific transactions stay in Storage.Sqlite. Keep the thread marker, durable task lineage and run plus call receipts distinct.
- Preserve the separate pre-effect decision record. Unknown writes stay held until reconciled. Process-restart tests provide no guarantee against disk loss or rollback of a stale backup.
- Keep crash, concurrency, scope-denial, transport parity and package tests. Regular CI exercises the published HTTP and upgrade boundary. Record [actual browser journeys](../web/README.md#automated-browser-check) separately when changing profiles. Reuse the existing scripted providers instead of copying entire conversations for each stream shape.
- Watch display labels shared by Angular and host selection logic. If another profile makes those drift, expose display metadata from the existing catalog. A parallel policy registry would add a second authority. Ordinary text chat checks grants before waiting for provider capacity. A stricter cancellation policy for already admitted text would need a queued-dispatch revocation test.


## Follow-up on the hybrid catalog

The [packed lookup comparison](catalog-comparison.md) records whole-task costs and the failed GPT-OSS final check. These checks used the runtime at 8ffea90.

* In the published local Chromium flow at a phone-sized viewport, one GPT-OSS 120B request selected the four expected fields for testers seeking public API examples. The owner reviewed the canonical draft and matching digest, then rejected it. Rejection persisted after reload and process replacement. One completed run, zero tools, no draft file. The 1,318-byte request used 270 input tokens (48 cached) and 222 output tokens, with $0.00017 reconciled. Limits were 1,536 completion tokens, 80 seconds for the exchange and a $0.025 local reservation.
* Current scripted linked and detached panels each delivered the staging dashboard finding. SQLite recorded two threads, five completed runs (4, 3, 3, 2 and 1 model requests), four correlated deliveries and one question/answer pair. Both reopened with 13 usage records and no new requests. The synthetic README and empty checklist stayed unchanged.
* The earlier six-request direct-tool controller cannot validate this hybrid sequence. In a fresh run with the current meter, four serial settlements require at least 16 account reads at 6.2-second spacing (99.2 seconds from the last baseline read). This conflicts with a 90-second first run dispatched immediately after baseline. Keep the deadline and settlement gates. A future live test needs a separately verified faster settlement path or a shorter authorized discovery sequence. Do not infer a production timeout from controller waits.

### Delivery preflight and owner-approved creation at d586f73

**Live linked and detached remain open.** No delegation inference was sent. In the published scripted journeys above, four request bodies per mode exceeded the [private pipe](../web/tests/ProviderFixture/PrivatePipe.cs) limit of 8,192 bytes. The recorded peaks were 10,829 bytes linked and 10,861 detached. The [fixture](../web/tests/ProviderFixture/Program.cs) also caps those modes at six exchanges. Providing its longer workspace timeout selects the legacy menu in [Models](../web/Host/Models.cs). Only handoff takes that override in [ReviewEdge](../web/Host/ReviewEdge.cs).

The [meter](../web/tests/functional_meter.py) compares streamed token totals with changes in hourly [usage](https://docs.ollama.com/api/cloud-usage) by model and purchased [balance](https://docs.ollama.com/api/balance). A completion's usage alone cannot confirm a debit. Two matching settled snapshots are a controller safeguard. Account-read pacing and lag add time even after the buffered completion arrives.

Before any linked trial, independently bind a hybrid-only fixture deadline without changing the menu, then prove a bounded request envelope against full current prompts. Preserve each run's fresh discovery, scoped receipt checks, durable pre-send reservations, per-call reconciliation and interruption holds. A longer fixture deadline would validate functional delivery only. Require a linked pass before detached.

**Skill Author passed a separate approval case.** A disposable owner asked for a comparison of upgrade guides for library maintainers. In Chromium at 390 × 844, the published app received the four expected choices from GPT-OSS 120B and composed an inactive draft. The test verified the full preview and displayed SHA-256 against the offline reference before clicking **Approve this digest and create**. The local scripted writer completed one native `write_file` receipt. The 1,471-byte file matched the preview. The validated snapshot survived reload and process replacement with unchanged bytes, inode, modification time and receipt count. No activation or second provider request occurred.

One 1,327-byte request used 271 input tokens (48 cached) and 164 output tokens. Estimated cost was $0.000132522 and the reconciled debit was $0.00014. Limits were one request, 1,536 completion tokens, 80 seconds per exchange and a $0.025 local reservation. Buffered HTTPS took 0.971 seconds and settlement took 34.956 seconds. These timings do not measure first-token latency or predict DeepSeek delegation speed.
