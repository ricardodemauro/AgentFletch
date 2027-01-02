# Local chat

One ASP.NET Core 10 process serves the Angular browser build, a same-origin API and the existing Pi protocol over WSS. This is a private, single-owner desktop development host. Local demos work without credentials. Assistant and Editor support opt-in cloud text chat. Echo returns the input. Outline streams a numbered version of the nonempty lines.

For optional local troubleshooting, see [structured operational logs](../docs/operational-logs.md) and [local metrics and traces](../docs/telemetry.md).

For guided **Ollama Cloud** setup on Linux use [the opt-in session walkthrough](Demo/START-HERE.md#optional-ollama-cloud-session). This is a separate local owner session. It has no persistent key store or automatic connection test. Developer environment settings below remain separate.

## Run the published app

For a complete private Linux x86-64 publish folder, follow [START-HERE.md](Demo/START-HERE.md) and use `./start-demo`. This starts a separate demo under `~/.agentfletch-demo`. For the isolated single-file reader use [the optional local reader steps](Demo/START-HERE.md#optional-local-reader). Use the developer path below to build the folder or configure optional profiles.

Use SDK 10.0.405 and Node 24.22.3 for the build. The [Angular compatibility table](https://angular.dev/reference/versions) pairs Angular 22 with Node 24.15+ on the 24 line and TypeScript 6.0.x. The client locks its own dependency graph. For a first conversation on a trusted Linux workstation, use Bash from the repository root. Build and publish once. Stop if a command fails. Trust only your own local development certificate.

```bash
(cd web/Client && npm ci --ignore-scripts && npm run build)
output="$(mktemp -d)"
dotnet publish web/Host -c Release -p:RestoreLockedMode=true -o "$output" -warnaserror
dotnet dev-certs https --trust
```

Choose a **new** directory on a private local disk. If it already exists, choose another name. The launch function runs in a subshell so optional profiles, schedule execution settings and provider keys stay out of this first session without changing your shell settings.

```bash
data="$HOME/agentfletch-local"
start_local_chat() (
    unset "${!AGENTFLETCH_@}" OLLAMA_API_KEY OPENROUTER_API_KEY || exit 1
    cd "$output" || exit 1
    dotnet AgentFletch.Web.dll "$data"
)
mkdir -m 700 "$data" && start_local_chat
```

Open https://localhost:7246 on that machine. Trust the local development certificate in the browser if your platform requires a separate trust step. Use a dedicated owner-only local data directory outside the application. Native Windows remains unverified. See the [Windows and WSL evaluation](../docs/windows-evaluation.md) for the missing launch and ACL safeguards. Read the one-use code from pairing.txt in that directory and enter it in the app. Keep it private. No credentials go in URLs. An optional second argument sets the loopback port.

Use a trusted workstation and browser profile without untrusted local HTTPS services. Cookies are scoped to localhost, **not isolated by port**. Do not expose via a tunnel, reverse proxy, public binding or shared environment. The host checks the exact Host and mutation Origin, requires a secure strict XSRF cookie plus Angular header, and independently checks session and Origin on WebSocket upgrade. Sign out closes sockets and rotates the pairing code. Restart invalidates sessions. Eight hours after pairing the socket expires and the next session check generates a new code. If browser cookies are lost, restart the process.

### Check your first conversation

In **New chat**, select an agent and open **Agent access**. The heading shows model availability. A configured route does not confirm credit or provider access. Inspect the workspace alias, direct operations, skills, operations available after loading a skill and any approval rules before sending. A shared skill still requires a grant to that agent. Model selection and opening this panel send no inference request. Reload after configuration changes.

1. Select **Echo**, send a sentence and reload. Reopen the chat and check for one reply. Schedules are planning-only.
2. Stop the host with Ctrl+C. In the same shell run `start_local_chat` again, pair with the new code and reopen the saved chat. Check history and pending input before resending anything with a missing acknowledgement.
3. **Sign out** and check that pairing is required again. Stop the host before enabling optional profiles. For the commands below, use the published directory (`cd "$output"`) when running the DLL.

**Offline settings checks.** From the checkout, run `python3 web/tests/ollama_setup.py "$output"` for the real host admission checks. For the Chromium journey publish `web/tests/ProviderFixture` to a separate directory with `dotnet publish web/tests/ProviderFixture -c Release -o "$fixture"` and pass that folder as the second argument. It replaces the terminal HTTP handler with an offline script. Use only disposable fixture keys.

**Optional developer check.** From the checkout root run `python3 web/tests/published.py "$output"` to exercise isolated test hosts. This uses temporary data and filters profile settings. It does not check your personal configuration or need to run before each launch.

### Manage drafts in local chat

Start the published host from its output directory with
`AGENTFLETCH_PLANNER=weekly-v1 dotnet AgentFletch.Web.dll "$HOME/.agentfletch-chat"`.
Leave `AGENTFLETCH_LOCAL_SCHEDULES` unset. The planner requires the ordinary
local planning-only host. Pair, select **Schedule planner · local** in a new
chat and send one command at a time. The first send authorizes this chat for
the current owner session. The local client interprets explicit commands
without a cloud model. No provider key is needed.

```text
list
create | Monday review | Europe/Lisbon | 09:00 | 1 | Outline blockers from the supplied status notes
show | ID
edit | ID | 2 | Team review | Europe/Lisbon | 10:30 | 1,3 | Outline blockers for the team
archive | ID | 3
```

Replace ID with the returned UUID and use the latest **Version** from
`show`, which differs from the revision number. Check the list before
creating. Use the returned `list | offset` command for another page.
Times use a 24-hour clock and an IANA zone. Days run from Sunday (0) through
Saturday (6). Commands are lowercase, limited to 1,024 characters, and
fields cannot contain a pipe. New drafts use a 20-minute timeout and
60-minute catch-up. Edits preserve both. Repeating a create command after
trimming its fields returns the same draft, even after archival. Changing
the fields creates a separate draft. To change an existing draft use `edit`.

Each command runs alone. Review the saved result in **Schedules** after
an interruption or conflict. Only this owner's planner-created weekly
Outline drafts in the supported planning scope are visible to the agent.
Archiving keeps history. These commands cannot enable, execute, or issue
grants. Sign out to revoke access for all open planner chats. Session expiry
and restart also leave old chats read-only. A newly authorized planner chat
can manage the same eligible drafts. Unset the flag and restart to remove
the planner from new chats.

### Draft schedules with Ollama

For natural-language planning with public data, configure the server's existing
`OLLAMA_API_KEY` securely and start the local planning-only host with
`AGENTFLETCH_PLANNER=weekly-ollama-v1`. This also keeps the local commands available.
The two agents manage **separate sets of drafts**. Neither sees panel-created drafts.

Pair and choose **Schedule planner · Ollama GPT-OSS 120B**. Start a new chat
for each plan. For example, “Every Monday at 09:00 Europe/Lisbon, outline team
blockers from the supplied notes.” Check for duplicates in **Schedules** first.
Ollama receives the request, recipe, permitted target and potentially draft IDs.
Each send can make up to five billable calls (1,536 completion tokens each).
There is no fallback or guaranteed dollar cap. Each run has 90 seconds including
review. Waiting between messages does not consume the next run's time.

After a short answer you can clarify **once** in the same chat. For example,
send “Outline team blockers every Monday”, then answer “09:00 Europe/Lisbon,
please.” Sending again shares the first request and answer with Ollama again.
The second run must rediscover tools. It carries no approval or prior tool
results. Repeat the draft ID if relevant. Review and approve the proposal
separately. A chat can use at most ten billable calls across both sends.

Start a new chat after a draft lookup, change attempt, refusal, cancellation,
failure or answer over 1,024 characters. A text reply alone does not save
anything. Check the host receipt before making another request.

* Ask to list cloud drafts (first page only). For details, edits or archival,
  include the exact draft ID. **Share with Ollama** sends the displayed
  snapshot, including its instructions, for that request only. Reject to stop.
* Separately check the proposed title, instructions, local time, IANA zone,
  weekdays (0 Sunday), timeout and catch-up before approving a change.
  Creation requires the first list page to be complete. New drafts use 20
  and 60 minutes respectively. Edits must preserve those fields as saved.
  Reject an incorrect proposal, even if the assistant claims it is saved.
* The host checks the approval and observed version. Inspect the host receipt
  and **Schedules** history after any conflict or interruption. Sign-out,
  expiry and restart invalidate pending decisions and retire these chats.
  No tool can activate a schedule or grant execution.

### Interrupted planner chats

After a host crash, pair again and inspect **Schedules** and its history first.
The draft may be saved even when the last reply is missing. Use **Finish saving
draft** only if a pending assignment matches your intent. In the old read-only
chat, **Mark interrupted without retry** closes the abandoned run using its
startup snapshot and exclusive lease. An executing tool with a missing receipt
stays uncertain. Recovery neither reruns the operation nor restores permission
to chat. Reload if another tab already resolved the interruption.

### Offline distribution notices

Keep the entire published `notices/` folder beside the host. It includes the [package inventory](Notices/README.txt), the project license, the Angular build's exact `3rdpartylicenses.txt` and the .NET license and notice files. These files stay outside the HTTP asset routes. The package test compares the inventory to the framework-dependent host's published dependency manifest. Review the inventory, source pins and notice files when upgrading the SDK, dependencies or frontend build. Reassess native assets for the target platform before redistribution. Self-contained and custom runtime builds require their own review.

## Workspace Editor (opt-in local Linux)

Use this for short public notes on a trusted workstation. The existing **Editor**
agent still edits chat text only. Workspace Editor requires the operator's
server-side `OLLAMA_API_KEY` for GPT-OSS 120B. From the published directory,
with the host stopped, prepare a **new** dedicated tree.

```sh
umask 077
data="$HOME/agentfletch-editor"
mkdir -p "$data/edits/qa"
AGENTFLETCH_EDITOR=qa AGENTFLETCH_EDITOR_FILES=report.txt,release-notes.txt \
  dotnet AgentFletch.Web.dll "$data"
```

The data directory, `edits` and the chosen folder must be private (0700).
Use a visible absolute path. The native grant rejects hidden, linked,
reserved and sensitive components anywhere in the path, including the
hidden local-chat directory from the general startup example.
Use a stable alias (lowercase letter then up to 23 lowercase letters, digits
or hyphens). Never repurpose an alias or bind this folder into another
agent's workspace. Use only private local storage with Linux statx and renameat2.
Keep other writers, sync services, untrusted local users and mounts out of this
tree. Native revision checks and the single-host gate cannot protect a file
against an external writer racing the final rename.

With the editor enabled, `AGENTFLETCH_EDITOR_FILES` replaces the original
`notes.txt,report.txt` selection. Omitting it keeps those two names. Set
one to eight distinct filenames separated by commas without spaces. Use
a lowercase ASCII letter followed by up to 31 lowercase letters, digits
or hyphens and the literal suffix `.txt`. No path, case folding, glob, empty
entry or reserved or sensitive name is allowed. The authenticated app shows
the complete sorted selection, including names available for creation.

Pair as owner and choose **Workspace Editor · qa · v1**. Start a new chat for
each operation. These are literal, case-sensitive request forms.

- `List` lists visible approved names locally. `Read report.txt` shows a local snapshot.
- `Create report.txt Summarize this release for testers. Offline mode now works.`
  proposes a new file and will never overwrite one.
- `Edit report.txt Add a reminder to test on mobile.` proposes a complete revision
  based on a fresh read. This example also grants `release-notes.txt`.

Only use **public** content. Create and Edit send the brief and, for Edit,
the complete validated note to Ollama Cloud once. Charges may apply. The
request, accepted text and receipts remain in private local history. Use
nonblank printable ASCII with LF, at most 2,048 bytes and fewer than 200
line breaks. No BOM, links in the filesystem, binary files or secrets.
Common credential markers are rejected, but filtering cannot identify
every secret. Never put private material into the folder or chat.

Choose **Review change**. The comparison shows removed lines with their
original numbers and added lines with their proposed numbers, including
changes to a final newline. Review the full plain text and byte counts
below the comparison before approving. The decision covers the workspace, conversation,
run, command and exact bytes. Only owner approval grants a local one-shot
native create or revision-checked edit. The model gets no tools. Rejection,
chat instructions, follow-ups, reconnection and recovery cannot trigger a save.
A saved receipt describes that operation, not the current file. Use a fresh
Read to check later contents. Reconfigure only with the host stopped.
Keep the private `editor.revision`, per-thread `.editor` stamps, holds and
decisions with the database. A restart with the same alias and set preserves
pending approvals even when the order changes. Starting with another set
or alias invalidates all previous proposals, even if you later restore the
old selection. Older conversations with the same alias (including those
from before grant stamps) retain read-only history and historical receipts.
Restart without both editor variables to revoke access and hide the chats.
Re-enabling starts a new grant. Never repurpose the old directory.

### From a README check to a reviewed edit

Use two separate grants. For example, keep a public README in the read-only
`handbook` workspace and a short test note in the Editor folder with
`test.txt` explicitly allowed. Never point both grants at the same tree.

1. In a configured **QA Lead** chat with the Test plan recipe, send
   `[plan] Turn the README into acceptance checks.` Verify the cited requirement
   against the source. The checklist belongs to this conversation.
2. Carry only the public fact you verified into a new **Workspace Editor** chat.
   For example, send `Edit test.txt Change the expected result to Dashboard opens.`
   The Editor cannot read the QA chat or README. Both profiles can send data to
   the selected provider. Use only approved public material.
3. Open **Review change**. Check the removed and added lines, full text and
   approval digest. Reject unwanted edits and use a fresh chat for a new
   proposal. Approve once. Check the historical receipt for the save run
   and resulting file digest. Reopen the QA chat to review the checklist.
   A saved edit does not mean the test passed.
4. If the decision response is lost, choose **Check saved decision**.
   This reads the recorded outcome without resending your decision or calling
   a model. Do not repeat approval, even if another tab still shows it pending.

On an uncertain save stop the host, preserve a consistent backup of the whole
data directory and reconcile the file, invocation receipt and
`edit-<alias>-<name>.hold` (thread UUID bytes) before further changes.
Leave uncertain targets quarantined. Never replay the change or delete
decision records to retry. Prefer a fresh alias with independently verified
copies if the outcome cannot be established.

## Skill Author (local Linux only)

This optional local mock creates a real, reviewable file from the
[approved DDGS template](../samples/SkillCreator/example.md). It does not generate
free-form skills. It uses the existing `skill-creator` recipe and pinned examples,
including the synthetic success and challenge responses. No provider, retrieval
or installation is involved.

From the published folder on a trusted Linux workstation with `/usr/bin/python3`,
reserve a fresh directory outside the application and all active skill roots.
The native writer requires a local filesystem supporting statx and renameat2.
Use a private, stable tree with no links, mount aliases or concurrent external
writers. Use ordinary visible path components, including for the data directory.
The default hidden chat directory above is unsuitable for native tool grants.

```sh
data="$HOME/agentfletch-author"
mkdir -m 700 "$data" && mkdir -m 700 "$data/drafts" &&
  /usr/bin/python3 -ISB Creator/draft.py reserve "$data/drafts" ddgs-docs &&
  AGENTFLETCH_SKILL_AUTHOR=ddgs-docs dotnet AgentFletch.Web.dll "$data"
```

Pair normally. Select **Skill Author · ddgs-docs**. For a dry run, try
“Propose a skill to find public documentation” or “Propose a test plan for
search challenges”. The offline client uses keywords to suggest a focus,
name, description and body. Only an approved focus and the exact embedded
template pass. **Review draft** then shows a proposal, without reading a
file or consuming a grant. An incomplete or changed proposal is withheld.
This local mode does not call a provider.

To write the template, open a fresh Skill Author chat and send exactly
`Draft ddgs-docs` as the first message. The host allows one attempt across
all conversations in this data directory. It consumes `ddgs-docs-v1.claim`
before dispatch, even if later cancelled. The agent can only create
`drafts/ddgs-docs/SKILL.md` with the reviewed bytes. No overwrite, read,
shell, checklist or registration tools are granted.

The host checks the correlated native receipt and runs the fixed, isolated
standard-library validator against that draft. The saved status records validation
at creation time. **Review draft** in the creating conversation rechecks the
one-use reservation, receipt, file structure and SHA-256. Only a matching
snapshot is shown, as plain text from the embedded template. A changed,
missing or unsafe draft is withheld. Close or recheck the snapshot after any
changes. This is a point-in-time comparison, not a file monitor or proof
that identical bytes were never replaced. If interrupted or unconfirmed,
stop the app and reconcile the receipt, claim and file before any further work.
Never remove the claim to force another attempt. Recheck manually with
`/usr/bin/python3 -ISB Creator/draft.py validate "$data/drafts" ddgs-docs`.
Keep the [review and registration steps](../samples/SkillCreator/README.md)
separate. Never register the draft directory. Restart with the same setting to
view the conversation or omit it to revoke access. The artifact remains on disk.

### Optional Ollama proposal and owner decision

Use the same private Linux setup and empty reserved folder above. Start the
local app with the server secret `OLLAMA_API_KEY` already injected and
`AGENTFLETCH_SKILL_AUTHOR=ddgs-docs-ollama-v1` **instead of** `ddgs-docs`.
The grant is optional and requires the fixed Ollama GPT-OSS 120B route.
Do not use hosted mode. Both author modes share the same single-use write
reservation. Keep the private data directory, claim, decision records,
database and draft together.

1. Pair as owner and choose **Skill Author · Ollama GPT-OSS 120B**. For
   example, ask “Help testers find public API examples.” Send only public
   requests. Each fresh conversation can incur one paid request. The host
   sends the first message and a fixed proposal brief, with no tools or
   prior history. The standard 1,536 completion limit and 90-second timeout
   apply. No automatic retry or fallback.
2. Open **Review draft**. The model chooses a goal (find or compare),
   public subject, audience and information need. For example, it can
   request migration guides for library maintainers. The host composes the
   description and trigger from these four choices. Only exact string
   options within 1,024 UTF-8 bytes of JSON pass. An unsupported request
   or malformed selection produces a refusal with a reason code and no
   approval button. The host fixes the name, destination, safeguards, pins,
   instructions, examples and tests. Read the full proposed file as plain
   text and check the SHA-256. A follow-up makes a pending decision stale.
3. **Reject** ends the proposal without writing. **Approve this digest and
   create** authorizes just the displayed bytes at `drafts/ddgs-docs/SKILL.md`.
   Sending the same words by chat has no authority. The host records the
   decision against this thread, proposal run and digest before starting
   the local native write. Activation and registration remain separate.
4. Reopen **Review draft** to check the durable receipt and current file.
   A verified write refreshes the ready chat. On an uncertain decision,
   check again and reconcile offline before further action. A recorded
   decision is never replayed, even if interrupted before writing. Never
   remove a decision or claim to retry. Omitting the operator setting on
   restart disables access.

The offline `providers.py` browser suite uses the same adapter with scripted
HTTP responses and disposable data. It does not verify live model quality.

## Offline documentation lookup

Start the published host with `AGENTFLETCH_RESEARCH=offline-ddgs-v1`. In a new chat choose
**Researcher · DDGS 9.16.1 (offline)** and ask “What limits the number of results?”
Use **Insert example question** to fill the composer, then **Send**. The shortcuts
`limit` and `max_results` also work on their own. Other questions get a scope
notice without a lookup or citation, even if they contain the same keywords.
It uses synthetic search and version metadata, even when provider keys exist. Opening
the cited PyPI link yourself leaves the app. The app never visits it.

The host grants only `search_web` for the fixed DDGS query and `fetch_page` for one
exact HTTPS metadata URL without redirects. Each run has at most four local model
steps and three tool calls, including loading the packaged
[ddgs-docs](../samples/SearchWeb/skills/ddgs-docs/SKILL.md) recipe. The
scripted client invokes both operations through `call_tool`. It never loads a user draft. The signed-in owner gets a citation only after both scoped
receipts and the versioned fact match. A successful invocation can return a refusal.
**Not retrieved** preserves the safe reason and retry guidance without a citation.
Removing the setting and restarting hides these threads and denies their sockets.
Re-enabling the same profile restores access. Other values fail startup.

There is no live setting. [Cloud environment controls](https://learn.chatgpt.com/docs/environments/cloud-environments)
for domains, VPN and credential substitution do not attest that this proxy rejects
nonpublic destinations on every DNS resolution and connection. Follow the
[enforcement verification guidance](https://learn.chatgpt.com/docs/enterprise/security-cookbook)
and [managed route requirements](../samples/FetchPage/README.md) before considering
a separate live integration. A search result never grants network access.

## Cloud chat

**Developer configuration.** The [first-run launcher](Demo/START-HERE.md#why-openrouter-is-unavailable-here) ignores inherited keys. The developer OpenRouter binding below restricts routing but does not request strict zero data retention or disable provider data collection. Review [the privacy decision](../docs/adr/0003-clients.md#openrouter-first-run-decision) before using it.

Make the desired key available to the **published host process only** through the server environment before launch. Keep keys out of build and test environments, command lines, files, browser storage and prompts. Restart after rotating keys. The host reads them once at startup. It makes no discovery or inference request when you open the app.

| Provider | Server variable | Allowed models | HTTPS destination |
|---|---|---|---|
| Ollama | `OLLAMA_API_KEY` | `kimi-k2.7-code`, `gpt-oss:120b` | `ollama.com/v1/chat/completions` |
| OpenRouter | `OPENROUTER_API_KEY` | `openai/gpt-oss-120b` on `coreweave/fp4` only | `openrouter.ai/api/v1/chat/completions` |

1. Choose **New chat** and select **Assistant** for general questions or **Editor** for revision. Choose a model explicitly. A configured key indicates local configuration only. Check account access, pricing and provider settings before sending. No live entitlement or price is implied.
2. Sending or resuming queued input transmits the instructions, message and recent history to the selected service and may incur charges. Store only appropriate material in the local SQLite directory. Stopping a reply cannot undo a request. Never assume a failed or incomplete stream was free.
3. Reopen a saved chat to continue on its original model. To change targets, start a new conversation. Removing a key makes its saved chats read-only until the key is restored and the host restarted. Unrecognized or mismatched bindings are inaccessible.

The authenticated model catalog at `GET /api/models` returns public IDs, labels and configuration flags. Send the exact option ID as `modelId` with `agentId` to `POST /api/threads`. Local demos omit the model. SQLite and the owner marker store the same versioned agent and route identity. Any future route or agent change needs a new identity. Each configured binding has its own Pi dispatcher. Unconfigured bindings have no dispatcher and expose only authorized text history via `GET /api/threads/{id}/history` plus ordinary read-only metadata.

Assistant and Editor use a text-only IChatClient with the platform proxy and TLS policy. No redirect, automatic retry, fallback, tools or plugin execution. The runner selects up to 32 KiB of context. Each run permits one request up to 64 KiB, 1,536 requested completion tokens, 1 MiB of SSE input, 16,384 text characters and 90 seconds. At most two cloud calls can run at once. Explicit queued inputs can cause separate calls. These operational bounds do not impose a billing cap. Malformed, incomplete, mismatched or tool-bearing streams fail without persisting a partial assistant reply. A provider failure can still leave a saved user message.

### When a model reaches its output limit

All web provider requests specify 1,536 completion tokens. On
[Ollama's OpenAI-compatible route](https://docs.ollama.com/api/openai-chat-completions)
this includes reasoning. A short visible answer can still exhaust the allowance.
The app does not override the provider's reasoning setting.

After a validated `length` finish and stream terminator, the failed chat turn
or visible review step can show an output-limit hint. Check saved results,
pending messages and the checklist before manually asking for a smaller part
of the task. Earlier tool effects can remain committed. A truncated proposal
cannot dispatch a tool. The app does not automatically resend the request.

The host remembers only the most recent 128 affected run and call identifiers
in memory for this hint. Browser refresh retains it. Host restart, eviction,
private child runs and incomplete streams use ordinary failure reporting.
The diagnostic has no effect on durable status, permissions or recovery.

### Personal assistant for local chat

Set `AGENTFLETCH_PERSONAL=1` on the local web process and supply `OLLAMA_API_KEY` privately. Restart and open **New chat**. Personal assistant defaults to Ollama GPT-OSS 120B. Selecting it does not send a request. With the key missing, choose a local agent or configure Ollama. There is no automatic fallback.

Try this sequence in one conversation.

1. “Draft a request for a projector for Friday’s workshop.”
2. “Add booking it to my checklist.”
3. Reopen the conversation and say “The projector is booked. Mark it done.”

The grant permits only `write_todo` in this conversation. It does not send the draft or make the booking. The model is instructed to change the list only when asked, but there is no per-edit confirmation. Check the saved list after a change. Messages, recent history, checklist items and tool results go to Ollama and requests may incur charges. Each turn allows up to two model requests and one tool call within 90 seconds, with the same request and completion bounds as Assistant. Remove the grant and restart for read-only history. The separate Cloud checklist grant cannot authorize these conversations.

### Inspect a small project with Personal assistant (local Linux)

Keep ordinary Personal chats file-free. To offer one **separate** workspace conversation profile, prepare a static copy of only the documents you want to share. Use a private local Linux directory with no hidden path components. The native tools reject hidden ancestors, including the default `~/.agentfletch-chat` example. This example starts a separate data directory from the published app folder, with the Ollama key already supplied privately.

```sh
umask 077
data="$(mktemp -d "$HOME/AgentFletchData-XXXXXXXX")"
mkdir -p "$data/workspaces/handbook"
printf 'Setup\nCheck the staging build\n' > "$data/workspaces/handbook/README.md"
AGENTFLETCH_PERSONAL=1 AGENTFLETCH_WORKSPACE=handbook dotnet AgentFletch.Web.dll "$data"
```

Use a fresh directory (0700) for this example. The alias is 1–24 ASCII letters, digits, underscores or hyphens and must pass the [native filesystem policy](../docs/filesystem-tools.md). No paths from the browser. Use trusted, isolated local storage without links, nested mounts, bind mounts, other writers or concurrent changes. Never include credentials or private files. Filename filters cannot detect sensitive content. **Ollama receives file data.** Results persist in SQLite and may appear in replies and subsequent history. Review all content before enabling this grant.

Choose **New chat → Workspace · handbook**. Ask “Find the README and summarize setup.” Or send **[plan] Find the README and add its setup steps to my checklist.** Only an initial `[plan] ` prefix with a request authorizes one checklist replacement in that run, which can remove items. Steering cannot add this permission. Check the saved list even if a reply fails. Revoke by removing `AGENTFLETCH_WORKSPACE` and restarting. Conversations for that alias become inaccessible until restored. Never reuse an alias for a different project.

The host grants only `glob`, `grep` and `read_file` on root `project`, plus the guarded thread checklist. **Recent calls** shows the last four completed tool invocations and their saved outcomes. **Access denied** and **Invalid arguments** mean that call returned no file data. A later corrected call has its own receipt. **Search completed** can include zero matches. Check the saved checklist after a conflict or interruption. Never resubmit a change with an uncertain outcome. File limits are 64 KiB per file, 4 KiB per result, 512 KiB scanned, depth 5, 200 entries and 20 matches. Each run permits up to four sequential tool calls and five model requests within 90 seconds. No file changes, shell or browsing.

### Turn requirements into a test plan

To give the selected workspace the optional Test plan skill, start the same
local Linux host with the exact workspace alias in both settings. For the
example above, use the existing private data directory and Ollama configuration.

```sh
AGENTFLETCH_PERSONAL=1 AGENTFLETCH_WORKSPACE=handbook AGENTFLETCH_TEST_PLAN=handbook \
  dotnet AgentFletch.Web.dll "$data"
```

Choose **New chat → Workspace · Test plan v1 · handbook**. Ask “What acceptance
checks follow from the README?” to get a proposal with source references.
To save a list, send “**[plan]** Read the README and add acceptance checks
to my checklist.” Each new check should pair an action with its expected result.
The assistant proposes tests. It cannot run them or edit files.

The host uses the existing agent registry to load the packaged
[skill](Host/Skills/test-plan-v1/SKILL.md) only for this distinct conversation
profile. Its instructions go to the selected model. No workspace skill discovery,
scripts or additional tool grants are enabled. Keep the published app directory
trusted and immutable. Material changes to the recipe require a new profile
version. Ordinary Personal and Workspace chats retain their own instructions.
Unset `AGENTFLETCH_TEST_PLAN` and restart to hide the profile and its conversations
until the same grant is restored.

### Give named agents different skills

For the same local workspace, put an optional UTF-8 `agents.json` directly in
the private data directory, outside the project and published app. Keep this
operator file private and stable during startup. Use the existing Personal and
workspace settings above. The legacy Test plan switch is independent.

```json
{
  "version": 1,
  "workspace": "handbook",
  "agents": [
    { "name": "QA Lead", "skill": "test-plan-v1" },
    { "name": "Analyst", "skill": "project-brief-v1" }
  ]
}
```

Restart, pair and open **New chat → Agent**. Choose **Workspace · Analyst ·
Project brief v1 · handbook** and ask “Brief me on the README. What’s unclear?”
In a separate **QA Lead** chat ask “**[plan]** Turn the README into acceptance
checks.” Both use Ollama GPT-OSS 120B and the same read-only project tools.
The checklist belongs to each conversation. Personal assistant has no file access.

Version 1 keeps the single `skill` field. For one or both recipes use version
2 with a `skills` list on **every** entry. A single grant keeps the same chat
identity across versions. For example, use the following catalog to brief a
teammate and save a test plan in one chat.

```json
{
  "version": 2,
  "workspace": "handbook",
  "agents": [
    { "name": "Reviewer", "skills": ["test-plan-v1", "project-brief-v1"] }
  ]
}
```

Choose **Reviewer** and send “**[plan]** Brief me on the README, flag open
questions and save acceptance checks.” The registry loads the
[shared Project brief](Host/SharedSkills/project-brief-v1/SKILL.md) before
the scoped Test plan in ordinal ID order. Reordering the list keeps existing
chats usable. Adding or removing a skill changes the binding. The two recipes
share one run budget and the same single checklist replacement permission.

Empty lists, duplicates, unknown IDs and mixed version fields are rejected.
Shared skills also require explicit selection by the operator. No paths, tool
overrides or secrets are accepted. Use up to eight distinct names ignoring case,
1–24 ASCII letters, digits, underscores, hyphens or single internal spaces,
starting with a letter or digit. With workspace access enabled, malformed,
linked, oversized (over 4096 bytes) or mismatched catalogs prevent startup.

Edit or remove the file and restart to change grants. Removing a named entry,
renaming it or changing its skill leaves its original conversations read-only
until that exact grant returns. Removing workspace access hides the conversations
entirely. To switch projects, update both the workspace setting and the catalog.
A new name, skill version or workspace requires a new chat.

### Ask another named agent to review the project

On the local Linux host, use the same private data directory and operator
settings for Personal, the read-only workspace and Ollama above. To enable
one linked route, put both named agents and an explicit `linked` permission
in version 2 of `agents.json`, then restart and pair.

```json
{
  "version": 2,
  "workspace": "handbook",
  "agents": [
    { "name": "QA Lead", "skills": ["test-plan-v1"] },
    { "name": "Analyst", "skills": ["project-brief-v1"] }
  ],
  "linked": { "parent": "QA Lead", "child": "Analyst", "workspace": "handbook" }
}
```

Names can vary. The exact skill sets and shared workspace must match.
Named reviews use a fixed tool catalog. The lead and analyst keep their own
project guidance. Each run loads `delegation-v1` for coordination, and the
recipe advises the lead to check `list_agents` through `call_tool` before assigning a task.
Only the current role's permitted operations are disclosed. Discovery
counts toward the existing four-tool limit. A direct file read or a fresh
authorized checklist update needs no proxy. Switching roles or restarting
does not transfer skill access. Earlier direct-control reviews with the
same configured binding remain readable only. Inspect their history before
starting new work. The isolated historical acceptance controllers below
retain the old direct catalog and do not establish live hybrid behavior.

Choose **New chat → Linked · QA Lead → Analyst · handbook → New project review**.
Ask “Review the README for staging requirements and cite the acceptance criteria.”
This calls Ollama GPT-OSS 120B. The model can receive the request, brief,
file excerpts, findings and parent checklist. Charges may apply.

The panel tracks one assignment. Analyst can find, search and read files in
the approved export and ask QA Lead one question. QA Lead handles the answer
and reports findings. The panel shows clarification status without the private
exchange. Neither agent can edit files. Check the sources before relying on
the report. On successful delivery, optionally send **[plan] Save acceptance
checks** as a new request. Only QA Lead can write the list once. Inspect the
saved list even if the final response fails.

**Cancel** targets the displayed task. Reload to inspect an uncertain outcome.
An unclaimed delivery may be resumed explicitly after restart. Interrupted
runs and effect holds stay read-only for operator inspection. Removing the
edge, credentials or workspace hides linked reviews until restored. Changing
either agent's grants requires removing the incompatible edge. Existing ordinary
chats are independent and never acquire delegation.

### Run the same review in the background

In version 2 of `agents.json`, keep both agent entries above. Replace the
`linked` property with the following property, or include both to allow
both modes independently. Restart the local app after configuration changes.

```json
"detached": { "parent": "QA Lead", "child": "Analyst", "workspace": "handbook" }
```

Choose **Background · QA Lead → Analyst · handbook** and start a project
review. Set automatic wakes for questions and the result before assigning
work. With a wake disabled, use **Wake QA Lead** when prompted. QA Lead
answers Analyst. You can send QA Lead another question while Analyst reads
the export. These messages use the same provider and offer no tools.
Only a new `[plan] ` message after successful delivery can save checks once.

**Stop QA Lead** interrupts your active parent turn and pauses the parent.
Use **Resume QA Lead** to continue processing. Only **Cancel Analyst**
targets the background task. Leaving the page or signing out does not stop
admitted work. The local host must be running. After host restart, **Resume
review** explicitly reattaches a safe review under its saved wake settings.
Uncertain or interrupted work stays blocked. Removing the detached permission
and restarting hides these reviews and prevents dispatch, even if linked
reviews remain enabled.

### Pass a project review to another agent in the same conversation

To permit a same-thread review, add this property to the version 2
`agents.json` example with the same two agents and restart the app.
The `linked` and `detached` permissions are independent and may be omitted.

```json
"handoff": { "parent": "QA Lead", "child": "Analyst", "workspace": "handbook" }
```

Choose **Handoff · QA Lead → Analyst · handbook**, start a project review
and ask “Read README.md and report the staging acceptance criteria.”
Choose **Pass review**. QA Lead sends a bounded brief with no prior
exchanges. Analyst can inspect the same read-only export and return only
to QA Lead. The panel shows each change of owner. The provider receives
briefs, file excerpts and messages. Charges may apply. Check the report
before optionally sending **[plan] Save checks** once. Start a new review
for another assignment.

If you queue a replacement while QA Lead is preparing the transfer, the
transfer cannot commit. Choose **Run queued review** or **Clear queue**.
The queue stays with QA Lead. After restart, a saved unclaimed switch can
be resumed explicitly. Never replay a claimed or uncertain operation.
Removing the handoff permission and restarting hides these conversations
until the exact grant is restored.

### Optional Cloud checklist

Set `AGENTFLETCH_CHECKLIST=1` and configure `OLLAMA_API_KEY` on the host. Restart and choose **New chat → Cloud checklist → Ollama · GPT-OSS 120B**. Ask to add an item, then ask to mark it done. The local Checklist demo stays local. Removing the grant and restarting leaves cloud chat history read-only.

This profile grants only [write_todo](../samples/Todo/README.md) for the current conversation. Ollama receives recent messages, checklist items, changes and results. Even a cleared list may appear in recent history. The model may replace the entire list in one call. Check the panel for committed state, especially after a failed reply. A receipt can also indicate an unchanged list or a version conflict.

Each run allows at most two requests (one tool proposal and a final reply), one tool call and 90 seconds. The same request and completion limits as Assistant apply. The second request requires valid proposal usage. No retry or fallback. The offline provider test checks a streamed plan and completion across a restart with synthetic data, plus wrong-tool rejection and grant removal.

### Optional synthetic directory

Set `AGENTFLETCH_DIRECTORY=1` on the host and restart to offer **Directory**. Choose **Ollama · GPT-OSS 120B** in a new conversation. Ask for the reference for synthetic entry 7. Only this versioned binding has the host grant. Removing it makes existing Directory chats read-only after restart. The browser cannot define or register tools.

The only tool is an in-memory lookup with exactly one integer field, `id`, restricted to 7. No filesystem, shell, network or real directory access is granted. Ollama receives recent history including the synthetic result. Answers can quote it. The web socket projects only text, acknowledgements and state, omitting tool envelopes, private reasoning and raw execution events. The runner validates and journals one call and allows at most two model requests per run within the same 90 seconds. Missing or invalid proposal usage prevents dispatch and continuation. A cancellation cannot undo a committed lookup. A stopped or incomplete exchange is never replayed automatically.

The owner queue snapshot includes a count of successful SQLite receipts and sums reported input, cached input (a subset), output tokens and request bytes across this thread. Private numeric observations live alongside the journal in per-call `.usage` files. Missing counts, interrupted runs and incomplete streams leave totals partial. Cached input is unknown when omitted. These observations cannot establish charges. Use an independent account check for paid acceptance.

## Boundaries and verification

- GET /api/session bootstraps XSRF. POST and DELETE pair and sign out. The owner can list agents, list and create threads. Each private catalog marker must match the stored ordinary agent or registered handoff, linked or detached root. This first version reads the local histories to derive titles and dates, suitable for small personal stores.
- /t/{id} refreshes the SPA. /ws/{id} binds only to an authorized ordinary thread. One dispatcher per agent owns accepted work across tabs. The owner can issue ordinary Pi commands including queue and abort via the protocol. Server-side session switching is disabled.
- After settlement or reconnect the client reads get_messages and get_state. It never automatically repeats an uncertain prompt. Oversized histories require separate handling. If the browser joins mid-reply it waits for committed history instead of displaying a truncated stream.
- CI checks the published application in a disposable folder with a local test certificate, including unauthorized and mismatched catalog entries. No Node runtime is needed after publish. Run the browser check with the same output and a new empty private directory. Select Echo and send literal markup, then create an Outline thread. Use Shift+Enter for multiple lines. Open its deep link in a second tab, send again, verify incremental rendering and busy state in both tabs. Refresh mid-turn and confirm one copy after settlement. Switch threads in the mobile drawer, navigate back, stop the host and restart with the same directory. Reconnect, pair again and verify the same transcript. Sign out and verify access is revoked.
- Admission race check. Delay inbound socket frames during creation. The composer must stay read-only until the prompt reply. Then delay frames on one idle tab while another tab starts a long Outline turn. Send from the stale tab, release the frames and verify a decline, the original editable draft and exactly one committed exchange for the winning tab.


## Text alongside tool calls

For the [OpenAI-compatible chat route](https://docs.ollama.com/api/openai-chat-completions),
the host chooses how to present assistant content. Ordinary text chat streams
as before. Whenever a request includes tool schemas, even on the last allowed turn, the host holds
up to 16,384 UTF-16 units of text until the stream ends. A text-only answer
with `stop` appears at completion. This can delay the first visible text.

For one authorized tool call, up to 1,024 UTF-16 units of accompanying text
(including whitespace across fragments) are discarded. They never enter Pi
events, history, grants or a handoff brief. Longer mixed responses fail.
The host still requires `tool_calls`, a complete stream, validated and saved
usage and the normal argument and permission checks before dispatch. A saved
usage record alone does not prove a tool ran. Check the receipt before taking
another action.

The named review agents are instructed to make at most one tool call per
response. The adapter checks this independently. The [compatible delta
type](https://github.com/openai/openai-python/blob/main/src/openai/types/chat/chat_completion_chunk.py)
uses an optional list. [Ollama's local implementation](https://github.com/ollama/ollama/blob/main/openai/openai.go)
omits empty lists. Neither establishes what the Cloud service sent in an
earlier discarded response. An empty list contributes no fragments. Text,
finish reason and usage on that same event still count. A tool finish
without an accumulated call, multiple entries, repeated identities and
nonzero indexes fail the response before dispatch. No parallelism flag is
required. The owner sees a fixed explanation for recent failed runs while
the host retains the advisory. Inspect earlier receipts before requesting
one action. Nothing is replayed automatically.

## While a reply streams

**Steer** adds text at the next safe turn boundary. **Follow up** waits for the current work and steering to finish. The buttons are explicit because Enter during streaming inserts a newline. **Stop** requests cancellation and leaves unclaimed messages paused. An item already claimed may have run. **Paused** describes the queue. A separate message reports cancellation or failure once the host confirms the last run outcome. Check saved work before sending again. Closing the connection alone does not stop the run. **Resume queue** drains remaining work, starting with steering. **Clear queue** removes all currently pending items across tabs without cancelling the active turn.

The browser renders Pi queue_update events. On attachment or settlement it uses get_state and GET /api/threads/{id}/queue. The owner-only XSRF-protected POST /api/threads/{id}/drain requires the observed snapshot. A 202 confirms admission only. A 409 requires rechecking the queue. No queued payload is submitted again. The server verifies the stored agent and exact thread and queue under the dispatcher gate.

Drafts stay in memory per open thread across socket reconnects. Switching chats in the same tab keeps the draft and its unsent task settings together, including automatic wakes and whether Planner remains available. Reopening a draft never submits it. After a lost acknowledgement, inspect the history and pending messages before dismissing the warning. Only a per-thread warning marker goes into tab session storage when available. Reload, sign-out and closing the tab discard draft text.

For browser verification, send a long multiline Outline prompt. In two tabs add a follow-up and then steering. Check priority and one copy of each after settlement. Repeat with Stop before the first turn completes, refresh and verify Paused in both tabs. Resume from one tab and watch both. On a separate turn stop with pending work, clear it and check after refresh. Delay a response and disconnect before its acknowledgement. Reconnect without submitting and check the retained text, warning and absence of retries.

## Reconnect and recover

Closing a tab does not cancel an admitted run. Reconnect to reload the committed transcript and the authorized queue snapshot, including the latest run ID and durable status. If a mutation acknowledgement is missing after 12 seconds, the browser requests a connection check. Inspect the saved messages and queued work before dismissing the warning. No action is automatically replayed.

When the host itself stops abruptly, restart with the same private directory and pair again. Ordinary chat requires text-only history except for the Directory and checklist tool profiles. The host takes its process lock, checks catalog membership and records the exact active run, revision and pending inputs before listening. It checks the marker again when attaching, receiving commands and sending records. Revocation prevents subsequent admission but does not roll back work already accepted.

1. Review the saved messages and paused queue. **Mark interrupted** sends the observed snapshot to POST /api/threads/{id}/recover with session, origin and XSRF checks. SQLite must obtain the run lease and match the current run and revision. A 204 marks the run interrupted without generating a reply. A 409 means the snapshot changed or exclusive ownership was unavailable. Inspect the latest state and resolve any live owner first.
2. Use **Resume queue** to execute pending inputs or **Clear queue** to discard them. If nothing is pending you may send a fresh prompt. The interrupted input itself is never replayed.

An owner cannot use this web flow to recover tool effects, delegated runs or an active run admitted by the current process. Those need their own reconciliation policy.

## Same-thread task review

Select **Task review**, start a thread and enter one task per nonempty line. Use a separate @name word for each owner. Two local mock clients exercise the runner’s registered transfer and return tools. Lead sends the list in a bounded brief with zero shared exchanges. Reviewer immediately returns the counts to Lead. The host checks the committed continuation chain, tool receipts and report against the submitted list before showing the result.

A private handoff marker binds the Lead root to one host coordinator. GET /api/threads/{id}/review returns a filtered timeline. The panel polls this projection because raw control events can contain private briefs. No new Pi records are required. POST actions under the same path require the observed thread and queue snapshot. The host serializes admission, continues accepted work on disconnect and rejects stale submissions. Ordinary WSS, queue and recovery endpoints reject these roots. After restart, use the recovery controls below.

- **Review tasks** starts a review via prompt. A single follow-up can be queued only while the initial Lead run is active. Accepting it prevents the first transfer and leaves the new list paused with Lead.
- **Run queued review** uses drain to start a separate review. **Clear queue** discards that list. Neither action repeats the failed original. When delivery is uncertain, compare the timeline and queue with your draft before sending again.

## Linked workshop plan

Select **Workshop planner** and start a workshop. Enter 1–999 attendees. Each workshop has one assignment. Planner delegates to a separate Supplies thread. Supplies asks Planner for the reserve policy, receives an answer and returns its calculation. Planner checks the total against attendance plus two spares. The browser never answers the child.

By default Planner waits until the result arrives. **Keep Planner available** enables the runtime’s continue_parent flag. A parent turn can save a workshop note while Supplies works. Notes stay on the root and cannot answer a question or create more children. One follow-up can wait behind a fresh note.

- **Cancel Supplies** targets the exact task under this workshop. It leaves unrelated Planner work alone.
- **Stop Planner** pauses the parent queue and cancels attached work. A continuing child can outlive this action once Planner admits an unrelated note. **Resume Planner** explicitly drains the queue and releases any eligible notice, even when the queue is empty. **Clear queue** discards a paused note without resuming.
- On disconnect, admitted work belongs to the host. The panel refreshes the saved timeline without repeating commands. After a host restart, inspect the saved status before choosing whether to reopen. No automatic recovery or redelivery occurs.

The linked marker permits only an exact Planner root. GET /api/threads/{id}/plan projects labels, task identity, status, submitted inputs and checked replies. POST actions require the observed snapshot. The coordinator drives eligible deliveries through the registered runner. It verifies the root, task, child, question, answer and result against durable journals. Private briefs, child conversations and tool payloads stay server-side. The ordinary Pi socket rejects linked roots and children.

## Detached workshop

Choose **Background workshop**. This local mock uses one registered Organizer root and one Supplies task per workshop. Start a pack calculation and ask “When does check-in open?” or save a note while Supplies works. **Stop Organizer** cancels only the active human message and pauses parent replies. **Resume Organizer** releases the pause. **Cancel Supplies** targets the exact task independently. Human turns run one at a time. This mode does not queue follow-ups behind a running message.

Choose automatic wakes for questions and results independently before launching. If a wake is off, **Wake Organizer** requests that one pending notice. The server resolves the delivery from the observed snapshot, task and notice kind. Supplies asks Organizer directly. A requested wake, an admitted delivery and a checked reply are distinct. A lost acknowledgement never triggers an automatic retry.

The host owns one AgentFletch.Workers DelegationWorker with two consumers for one detached-only runner. Only newly created or explicitly reopened roots are registered. The worker owns both child work and parent notices. The browser polls a filtered projection under /api/threads/{id}/background. Neither requests nor polling drive delivery. The same owner session, catalog, origin, XSRF and snapshot protections apply. A published task can continue after disconnect, sign-out or removal of browser access. Cancel it explicitly before revoking access if needed. Disposal closes worker admission and joins admitted work. A worker fault or unresolved effect blocks further task operations.

## Recovery after a host restart

Pair again and open the saved thread. Viewing it never starts a model. The owner lock excludes another web host in this directory. Each decision checks the private catalog, actor, durable lineage and current snapshot under a per-root gate. A previous tab or process cannot submit an old decision. After a lost acknowledgment, inspect the refreshed timeline and queue before dismissing the warning.

- **Resume handoff** consumes only a saved, unclaimed transfer or return. A Reviewer turn that already started cannot be reassigned. An interrupted Lead can run or clear the original Lead queue separately.
- **Mark interrupted** is an operator decision. First confirm the previous process exited. The store must acquire the run lease. This ends one claimed turn without executing it again. If both Planner and Supplies stopped, inspect each in turn. A child interruption can produce a new outcome without a count. A spent question or result without a reply remains read-only. Start a new workshop for a new calculation.
- **Reopen workshop** permits eligible outstanding deliveries, including child work. The worker-free inspection runner never wakes Organizer. Reopening enrolls the detached root in the live worker, retaining manual wake settings. **Resume Planner** or **Resume Organizer** is separate when paused. Check queued text before resuming or clearing it. When a crash left a waiting note between turns without a runner pause, **Clear and continue** discards that note and allows eligible deliveries. **Clear queue** retains an actual pause.

### Operator guide for unresolved effects

1. Leave the affected root quarantined. Stop the host and any other writers. Use the root from the private thread URL and matching catalog marker to locate the journal. Verify process exit independently. Never delete a lease or change SQLite rows. With the original trusted registry and no worker, verify the root, task, destination, run, receipt and invocation against the independent system that could have applied the effect. Preserve settlement or isolation evidence privately. If the outcome or containment is uncertain, leave it blocked.
2. For linked and detached tasks follow [Recovering a marked run](../docs/sqlite-store.md#recovering-a-marked-run) using the trusted host APIs offline. Attach only to a runner without a worker. Inspect each active owner with `InspectTaskRunAsync`. Keep the exact observation and a fresh operation ID before `RecoverTaskRunAsync`. For web decisions these records are private `*.recovery` files beside the store. A file alone proves intent only. Resolve uncertain commits against the store with the original operation and observation.
3. Inspect terminal holds via `InspectTaskEffectHoldsAsync`. Only after evidence of settlement or safe quarantine, an authorized operator can use `ClearTaskEffectHoldAsync` with a refreshed observation and a separate saved operation ID per hold. Restart and inspect again. A pause survives clearance. The web app offers no clearance grant or evidence upload. Handoffs have no task clearance API. Keep unresolved reviews quarantined and avoid repeating their effects.

## Automated browser check

From the repository root, run the following in a development environment that already has Chromium and Playwright for Python. Use the clean publish output created above. The test was exercised with Python 3.12, preinstalled Playwright 1.62.0 and Chromium 156. It does not install a package, download a browser or use a paid provider. Set CHROMIUM to the executable if it is outside PATH. Keep browser tracing and debug logging off to protect the temporary pairing code.

```sh
dotnet build tests/AgentFletch.TaskFixture -c Debug
python3 web/tests/browser.py "$output"
```

The Markdown scenario uses Outline and Echo with the actual Pi stream, including a split table delimiter and partial link. It checks inert HTML and image syntax, HTTPS link policy, local scrolling at 320, 390 and 1280 pixels, and the same reply after reconnect and reload. The client renders assistant text only. It uses Marked's GFM lexer and Angular templates, never parser-generated HTML. Links become active only on final messages. Text outside the renderer budget (16,384 UTF-16 units, 512 lines, 65 pipes per line, 16 nesting levels and 2,048 tokens including table cell costs) remains readable as literal text. Stored history stays unchanged.

#### Fenced diagrams and code

Ask for a complete fenced SVG block in a Markdown-enabled assistant response.

```svg
<svg viewBox="0 0 300 80">
  <title>Queue is ready</title>
  <rect x="10" y="10" width="280" height="60" rx="8" fill="#126b59"/>
  <text x="150" y="46" text-anchor="middle" fill="white">Ready</text>
</svg>
```

After streaming, **Show source** reveals the text behind a static canvas preview.
Use a numeric viewBox or numeric width and height, basic shapes, simple labels, unstyled groups,
absolute M/L/C/Q/Z paths and solid colors. Horizontal linear gradients in defs can fill
rectangles and ellipses by local ID. Use a title for readers who cannot see the diagram.
The preview approximates text layout. No HTML, images, styles, links, scripts, animations,
entities or external references. Unsupported input remains code. Limits include two previews
per Markdown block and six across the page, 8 KiB each, 128 elements, eight drawing levels, 1,024 characters per path
and a 2,048-unit viewport limit per side.

Use csharp, python, javascript, typescript, json, sql, bash, html, css, yaml or xml fences.
**Copy source** writes plain code text, without fence lines or coloring. Never run untrusted code.
Highlight.js 11.13.0 runs in a local worker only for closed, known fences up to 8,192 characters.
Long, busy or unsupported cases fall back to plain text. The worker returns bounded text runs,
never HTML. Check source equality, the worker build, browser tests and bundled BSD notice when upgrading.


The remaining scenarios run on disposable loopback ports in isolated browser contexts with fresh SQLite directories. The first verifies Pi ordering, abort, queue pause across restart, explicit resume, clear and sign-out. The second closes the last reader during a live reply, drops a prompt acknowledgement, then kills its own disposable host during another reply. It checks two competing recovery submissions, queue preservation, explicit resume, exact history and marker revocation. On Linux it also holds the OS lease to prove recovery fails closed. The third kills an isolated owner at reservation and effect barriers, then checks unclaimed work and quarantine across two restarts. The fourth checks handoff, return, stale submissions, queue conflict, restart, exact SQLite receipts, interrupted recipient and revocation across desktop and mobile. The fifth exercises linked clarification and result correlation, parent availability, abort with a paused note, lost cancellation acknowledgement, denied child attachment and competing recovery across restarts with two active owners. The sixth checks automatic and manual wakes, an unrelated question, parent abort, exact-task cancellation, denied child access, receipt uniqueness and restart before and after a result claim. While the web host is stopped the existing TaskFixture executable creates a disposable workshop with an unresolved local effect. It is never shipped with the web app. Reopening must show the hold without changing the effect or replaying delivery. The real acknowledgement deadline is part of this test. No paid model or configured user store is used. The CI publish job independently runs the standard-library admission checks in published.py. The browser script uses existing development tools and is separate from CI and the application dependency graph.

## Offline provider acceptance

Use the same production publish folder, with provider variables absent from your shell. Publish the test executable separately. It injects a fake HTTP handler at the last outbound boundary. The normal executable has no test switch or endpoint override.

```sh
fixture="$(mktemp -d)"
dotnet publish web/tests/ProviderFixture -c Release -o "$fixture" -warnaserror
python3 web/tests/providers.py "$output" "$fixture"
```

Acceptance requires identical published host DLL and Angular assets, authorized desktop and mobile selection, correct agent instructions, request destination, credential isolation and model for every route, no fallback on error, competing prompt rejection, cancellation and reconnect without replay, restart with and without keys, and no synthetic credential or private reasoning in browser frames, API responses or saved state. The existing browser suite covers the local agents and delegation recovery. The provider browser test uses only synthetic keys and responses. Directory acceptance uses a fragmented proposal, a matched continuation, a process restart and a recall turn. It checks SQLite receipts, token summaries, invalid arguments, revocation, cancellation and wire redaction. Set FLETCH_SCREENSHOTS to a private output directory to capture synthetic desktop and mobile views.

A live browser exchange requires a separate bounded validation. Verify current price, entitlement and settled account meters first. Use disposable data, one tab, no queue and the two prompts above (lookup, then recall after reload). Allow at most four requests and a $0.15 operational reservation. Stop on an unexpected result or missing accounting without retries. Compare usage against paced read-only account checks before attributing any debit. Never give real keys to the offline test executable.

## Local working checklist

Choose **New chat → Checklist**. Type `Plan` on its own line followed by one title per line (Shift+Enter for a newline). Send `Start 1`, `Done 1`, or `Done 2` to change an item by position. A new Plan replaces the list. Clear removes all items. The collapsible panel is read-only and reflects the authorized queue snapshot. The local mock calls the [native write_todo tool](../samples/Todo/README.md) through AgentRunner, independently of scheduled or delegated work. No provider key is needed.

The browser suite also checks a rejected title, exact versions, isolation between two Checklist chats, a forced host restart, repeated completion, reload, mobile layout, catalog revocation and filtered WebSocket records.

### Isolated functional check for the two saved synthetic turns

This Linux-only test requires the original private Directory and Cloud checklist fixtures.
It is separate from the [strict rate audit](../docs/live-delegation.md#browser-accounting-stops).
Its result cannot clear that audit. Provider billing precision remains unknown.
The public regression suite needs no saved data, account or Playwright.

```sh
python3 web/tests/test_functional.py
# With the published ProviderFixture, local Chromium setup and private fixtures
python3 web/tests/reopen.py --offline "$fixture" "$manifest"
```

The private JSON manifest has directory and checklist objects with an absolute
source path to each stopped, trusted synthetic host data directory. Only use
the reviewed single-thread fixtures with no queued work. The harness copies
the database, catalog and usage files into disposable private directories.
It drives the actual WebEntry, Chromium, WebSocket, runner and SQLite path.
The fixture sends serialized requests over inherited pipes, never headers.
The controller supplies buffered SSE. This tests parsing and continuation,
not remote transport timing or the app's TLS implementation.

For a separately authorized run only, review the offline synthetic history and
request hashes, match the host assembly and SPA to the reviewed build, and
verify current official model rates, account exclusivity and route. Keep the
manifest outside the checkout in a mode 0700 single-use directory. Add each
case's lowercase thread UUID as thread, database SHA-256 as database and
first request SHA-256 as request. Add top-level build (relative paths to
SHA-256 for every published fixture file) and proxy (SHA-256 of the approved
HTTPS proxy URL). Use trusted paths and files only. No credentials in this file.
The controller alone takes OLLAMA_API_KEY. Explicit --live-once replaces
--offline and consumes the plan before account checks. Never reset it after a stop.

Only GPT-OSS 120B on Ollama, one recall and one completion with a single
confirmed write_todo continuation. Maximum 8192 serialized bytes and 1536
completion tokens each. Stop above 8192 reported input tokens. At $0.15/M
input and $0.60/M output, even 131072 input plus 1536 output estimates
$0.0205824. Reserve $0.025 before each POST, $0.075 total, not a remote
billing cap. Require two stable account samples, exact model and total token
deltas including cached tokens, unchanged other groups and reporting window,
and matching positive spend and balance debit after each POST. The single
request $0.00001 estimate anomaly stop remains. Delayed meters may settle
within four read-only samples and 60 seconds. A slow run may exhaust the
host deadline. Stop on uncertainty. No replay or fallback.

### One synthetic workspace acceptance run

Use the same published host and fixture from one build in sibling `Host` and
`ProviderFixture` folders. Linux, local development certificate, Chromium
and the existing Playwright setup are required. No API keys for offline checks.

```sh
python3 web/tests/test_functional.py
python3 web/tests/workspace_check.py --offline "$build"
```

The test prepares a fresh private folder with just two read-only documents
adapted from the reconnect guidance above. Chromium selects Workspace · handbook
and sends one fixed request. The offline script exercises all five exchanges.
After process replacement the app shows the saved reply in read-only mode.
The authorized queue API verifies the saved checklist, which is only displayed
in the interactive chat. The provider SSE is buffered before the actual web
adapter streams over WSS. This cannot establish remote streaming latency.

For one separately approved live run only, verify the exact reviewed build,
current rates and exclusive account access first. Use `--live-once "$build" "$manifest"`
instead of offline mode. In a fresh private 0700 directory the single-use JSON
manifest pins `build` (workspace_check.fingerprint over both publish folders),
`proxy` (previously approved HTTPS proxy URL SHA-256), `request` (FIRST after
offline verification) and `files` (filename to UTF-8 SHA-256 for FILES).
Only the controller receives OLLAMA_API_KEY. Never reuse a consumed plan.
Review the resulting three items and citations as untrusted data before
acceptance. No real user or project material belongs in this test.

The dedicated workspace pipe admits up to five GPT-OSS 120B exchanges with
the same per-request limits and accounting checks above. Reserve $0.125 total.
The fixture alone uses a 450-second run deadline to accommodate accounting
between calls. Local app runs retain 90 seconds. Each admission checks remaining
time and requires the prior exchange to have settled. Stop on any discrepancy.
The original two-exchange private pipe and three-request plan remain separate.

For the read-only named Analyst variant use `--analyst-offline "$build"`.
It configures only Project brief v1 for Analyst in the disposable catalog.
The pinned request exposes glob, grep and read_file. Both documents must
be read in full and the checklist must stay empty at version zero. Check
the rendered answer against both files and line numbers manually. A separately
approved `--analyst-live-once "$build" "$manifest"` uses the same controls
and a fresh manifest with `ANALYST_FIRST` as its request digest. The original
checklist plan cannot authorize this variant or vice versa.

### Configured handoff acceptance (optional)

With the same two publish folders and local browser setup, run
`python3 web/tests/handoff_check.py --offline "$build"`. A paired Chromium
session submits one review through the HTTP panel. It polls the filtered
timeline. No ordinary Pi chat socket or incremental token display is involved.
The test pipe buffers each SSE response before release.

| Exchange | Run position / local call | Owner | Accepted response |
| --- | --- | --- | --- |
| 1 | 0 / 1 | QA Lead | Transfer to Analyst, zero history |
| 2 | 1 / 1 | Analyst | Read the complete synthetic README.md |
| 3 | 1 / 2 | Analyst | Return findings to QA Lead |
| 4 | 2 / 1 | QA Lead | Cited text, no tool |

The mock intentionally repeats the transfer call ID on return. Verify both
run IDs, continuation links, exact role histories, successful receipts and
unchanged empty checklist. Reopen with the offline fixture and compare the
authorized view, usage and journal without another dispatch.

The controller matches the web adapter's tool finish and accompanying text
limit. The exact four actions above are fixture policy.
A stop identifies the one-based exchange, stage and bounded reason. For example,
`2 settled-response tool-text-limit` means the charge reconciled but the
controller withheld the response before the Analyst could read. A transport or
usage stop leaves the charge unconfirmed. Never replay a consumed request.
Diagnostics withhold report text, tool arguments and provider content.

Live acceptance needs separate approval. Use the single-use workspace manifest
procedure above with handoff_check.FIRST and handoff_check.FILES, reviewed
build and proxy hashes and `handoff_check.py --live-once "$build" "$manifest"`.
Reserve $0.100 operationally for four GPT-OSS 120B requests, each at most
8,192 request bytes and 1,536 completion tokens. Require stable account
preflight and strict individual settlement before each response reaches
the host. Allow 80 seconds per paid exchange within a 360-second controller
window. Only the test executable supplies the 450-second fixture run limit
to accommodate settlement. The application retains 90 seconds per run.
Stop on any discrepancy, including a different legal tool sequence. Semantic acceptance requires
separate private inspection of the report against the synthetic requirement.
The controller alone verifies structure and citation presence. An allowance cannot guarantee a provider billing cap.

#### Optional DeepSeek handoff fixture

Use a private disposable build only. The published product still uses GPT-OSS.
The fixture helper extracts an exact Git commit and changes only the model
and route literals, UI label, offline model and linked test timeout in that copy. It disables the
standalone host entry point. Only ProviderFixture starts the copied WebEntry.
The request guard and SSE parser see the actual revision on the wire. No
model translation, alternate endpoint or fallback is permitted. Use only
fresh synthetic state because the handoff marker does not name the model.

From a clean reviewed checkout with the approved toolchain and browser,
without provider credentials, build the UI and both publish folders in isolation.

```bash
set -eu
umask 077
scratch=$(mktemp -d)
build="$scratch/pub"
python3 web/tests/deepseek_fixture.py "$(git rev-parse HEAD)" "$scratch/src"
(
  cd "$scratch/src"
  (cd web/Client && npm ci --ignore-scripts && npm run build)
  dotnet publish web/Host -c Release -warnaserror -o "$build/Host"
  dotnet publish web/tests/ProviderFixture -c Release -warnaserror -o "$build/ProviderFixture"
)
python3 web/tests/handoff_check.py --deepseek-offline "$build"
```

Never ship this variant. Remove its disposable directory after acceptance.
The controller checks the visible label, all three request fingerprints,
each response model, and the same journal and restart invariants as above.

Live work requires separate approval, a new single-use manifest and a
verified price window. Use `--deepseek-live-once` only with the exact reviewed
fixture fingerprint, handoff files, approved proxy hash, `request` set to
`handoff_check.HASHES[DEEPSEEK][0]`, `model` set to `deepseek-v4.1-flash:1214`
and `utc_hour` in `YYYY-MM-DDTHH:00:00Z` form. Use the current UTC hour and
start before minute 50. A different model group, including the untagged
alias, or an hour change stops acceptance.

Verify [Ollama pricing](https://ollama.com/pricing) before admission.
Weekdays from 12:00 inclusive to 18:00 exclusive UTC use $0.30 / $0.006 /
$1.20 per million uncached input / cached input / output tokens. Otherwise
use $0.15 / $0.003 / $0.60. At the 8,192 reported input and 1,536 output
token ceilings, four entirely uncached requests estimate $0.0172032 peak
or $0.0086016 off-peak. Keep the $0.10 reservation, separate 8,192-byte
request cap, 80/360 second limits, exact individual usage and debit agreement,
and $0.00001 estimate check. Never retry an ambiguous exchange.

#### Completion budget for linked and detached reviews

Leave `AGENTFLETCH_REVIEW_BUDGET` unset for the standard 1,536-token limit.
The normal executable rejects the extended profile. It does not enable another
model. In the **isolated DeepSeek build only**, the operator may select the
following versioned profile at process startup for both sides of a configured
linked or detached review. Use a fresh workspace and state directory.

```sh
AGENTFLETCH_REVIEW_BUDGET=deepseek-1214-3072-v1 python3 web/tests/linked_check.py --offline "$build"
AGENTFLETCH_REVIEW_BUDGET=deepseek-1214-3072-v1 python3 web/tests/detached_check.py --offline "$build"
```

Only the exact Ollama `deepseek-v4.1-flash:1214` binding qualifies. Unknown
settings and incompatible configurations fail startup. Each DeepSeek linked
or detached root records the revision and budget in its existing private
owner marker. A changed or removed policy hides those roots and excludes them
from worker recovery. Restore the original policy to reopen, or start a new
conversation. Pre-policy disposable DeepSeek roots are unsupported. Production
GPT-OSS markers, ordinary chat and handoff stay unchanged.

[Ollama chat completions](https://docs.ollama.com/api/openai-chat-completions)
count reasoning and visible output together under `max_completion_tokens`.
The same profile bounds reported completion usage. No reasoning parameter
is sent. An extended live admission requires separate approval and an exact
`budget` manifest field matching the operator setting. Compute the scenario's
`FIRST` under that setting. The first request digest differs. Later scope
checks pin the budget independently and compare every other field to the
standard fixture. At 3,072 tokens per exchange the six-call peak/off-peak
estimates are $0.036864 and $0.018432 at the cited rates. Keep all other
limits below, including the $0.15 reservation and per-call settlement.

#### Linked clarification through the project review panel

Build the private DeepSeek fixture above from the exact reviewed commit.
With provider variables unset, run
`python3 web/tests/linked_check.py --offline "$build"`.
The paired mobile Chromium session uses **Linked · QA Lead → Analyst · handbook**,
**Assign review** and the existing authenticated HTTP plan timeline. The
offline provider returns synthetic SSE through the same bounded pipe. The
controller checks every request against the observed scope and correlated
history before releasing a response. No Pi extension or public listener is needed.

| Exchange | Agent and run | Expected action |
| --- | --- | --- |
| 1 | Lead 1 | Assign Analyst with no shared history and wait |
| 2 | Analyst 1 | Ask the parent which environment to review |
| 3 | Lead 2 | Answer the matching task and question using the original request |
| 4 | Analyst 2 | Read the four lines of README.md |
| 5 | Analyst 2 | Send the cited finding to the parent |
| 6 | Lead 3 | Report the finding to the user |

The test checks both thread owners, five runs, four authorized deliveries,
question and answer linkage, exact tool receipts and six usage records. It
compares the whole filtered view across a process restart with no new dispatch.
In-memory faults test wrong ownership, task, delivery, history and effect holds.
Use the existing `providers.py` suite for browser cancellation, restart while a
child is running, denied child access, revoked grants and stale submissions.

**Semantic review.** Before running, independently read `PROMPT`, `FILES` and
`FACTS` in `linked_check.py`. The Lead knows the environment. The child must
ask before reading. The synthetic brief must name README.md and the environment
question (also accepted as env, deployment target or release tier). The 1,200
character bound and checks for both environment names, both findings and the
plan marker are fixture controls. They cannot detect every semantic disclosure.
The exact question and answer are controlled test data. These wording checks
do not grant access. The pinned schema, scoped history, zero shared exchanges,
task identities, receipt checks and per-request settlement still apply.
A rejection identifies the stage and a fixed field or category without printing
the submitted value. Check the selected section against the preview decoy.
The document has two environments. The parent selects staging, where the
dashboard must open. Preview requires a visible banner. Both agents must
return just the following facts as one JSON object, as instructed by the
test request. Only the source provides the selected component and state.

```json
{"source":"README.md","environment":"staging","component":"dashboard","required_state":"open"}
```

The 512-character bound permits formatting differences. Field order,
JSON whitespace and equivalent escapes are immaterial. Missing, repeated
or extra fields, wrong types, contradictory values and trailing commentary
stop release. The test prints only known facts after verification. Compare
those fields with the source receipt and parent answer. Independently check
the original child string through its journal, outcome and delivery, and
the parent's own string through its journal, panel and restart. This is a
synthetic task contract. Ordinary agents can still return prose.

**Future live gate.** Separate authorization is required. Use the same private
single-use manifest procedure, replacing request and file pins with
`linked_check.FIRST` and hashes of `linked_check.FILES`. Require
`scenario: linked-v2`, exact `deepseek-v4.1-flash:1214`, reviewed build hashes,
approved proxy hash and current UTC hour. Verify catalog and rates again.
Start before minute 45. Only then use
`python3 web/tests/linked_check.py --live-once "$build" "$manifest"`.
Six individual reservations of $0.025 total $0.15. Each exchange permits
8,192 request bytes and 8,192 reported input tokens. With the standard
1,536 completion tokens and the above uncached rates the
six-call estimates are $0.0258048 peak or $0.0129024 off-peak. These estimates
are not billing guarantees. The exchange loop has 520 seconds within the
existing 570-second outer alarm. Both modes use the actual 90-second run
timeout. Including strict settlement, exchanges 1–3 and 6 get 80 seconds
each. Exchanges 4 and 5 get 40 seconds each because they share a run.
Check remaining time from the durable start before
reservation and dispatch. Withhold release after 85 seconds, preserving a
five-second margin. Never retry or fall back.

#### Detached clarification through the background panel

From the same private DeepSeek build, with provider variables unset, run
`python3 web/tests/detached_check.py --offline "$build"`. The paired Chromium
client selects **Background · QA Lead → Analyst · handbook** and assigns one
review with both automatic wakes enabled. It sends no other input. The real
worker admits Start, Question, Answer and Result. The six exchanges follow
the linked table above with `detach_task` at step one. Its schema excludes
`continue_parent`. The same synthetic document, brief rubric, exact controlled
question, answer and full-report checks apply.

The controller pins separate parent request fingerprints and checks the
worker-owned task, automatic wake policy, both thread identities, all five
runs, authorized receipts, scope and usage before advancing. Overlapping pipe
requests invalidate the session. After restart the paired browser inspects
the archived result, explicitly resumes the review and compares the original
panel and journal. No model is connected on reopen. Keep concurrent parent
messages, abort and exact-ID cancellation in the independent offline
`providers.py` journey. They cannot share a metered six-request admission.

For a separately authorized live run, follow the linked gate using
`scenario: detached-v2`, `request` equal to `detached_check.FIRST`, the same
file hashes and `python3 web/tests/detached_check.py --live-once "$build" "$manifest"`.
All linked per-request, hour, credit, price and settlement limits apply.
Record the journal duration of the Analyst Answer run (exchanges four and
five) against the production 90-second limit. The cumulative pipe time starts
at the first request of each run. Both measures include controller delays.
Buffered settlement does not measure interactive streaming latency.

### V2 delivery acceptance record

| Boundary | Evidence | Still open |
| --- | --- | --- |
| Packaged CLI | [#56](https://github.com/ricardodemauro/AgentFletch/issues/56) records live C1–C3 in #75–#77 | These scenarios use different requests and cannot certify browser delivery |
| Named same-thread browser | Live DeepSeek after #132 completed four exchanges, three runs and reopen ($0.00142) | Buffered settlement does not prove interactive SSE latency |
| Linked browser | #133–#134 and the v2 scripted panel complete clarification, delivery and reopen | First live attempt stopped at brief scope ($0.00070). Linked-v2 admitted the Analyst, then stopped on exchange 2 before dispatch ($0.00158 total). Array count unknown |
| Detached browser | #135–#139 and the v2 scripted worker complete automatic wakes, delivery and reopen | Live stops at length ($0.00105), wording ($0.00152), then report line ($0.00174). Clarification and authorized read reached. Final delivery and restart remain unverified live |
| Retrieval | #140–#141 and #148 verify offline provenance and refusal | [#84](https://github.com/ricardodemauro/AgentFletch/issues/84) needs independently verified egress. Search challenge and unexpected HTML remain separate |

For a finite delivery gate, require the scripted runs under both budget
profiles plus an independently authorized linked run through the six steps,
unchanged source and checklist, exact settled receipts and clean reopen.
Record any stop once. Do not keep changing the task to obtain a pass.
Track detached live delivery separately. No synthetic report refusal by
itself proves a runtime defect. Keep retrieval outside this delivery gate.

## Local Schedules and History

Pair with the local app and choose **Schedules** in the conversation drawer.
Select **New schedule**, assign Outline or Echo, enter a title and a single-line
instruction, and choose weekdays with an IANA zone or an elapsed interval
anchored in UTC. **Preview times** computes five future instants on the server.
Both local agents limit a run to two minutes even when the schedule allows
twenty. Saving creates a paused draft with its own thread. The agent binding
is fixed. To change agents, make another draft. Edits add revisions, and
archive retains history. If confirmation stopped midway, **Finish saving draft**
uses the same root. After an unconfirmed save check the list before resubmitting.

New drafts default to the first valid minute after a clock gap and the
earlier occurrence of a repeated time. Preview shows the requested shift,
resolved local time, offset and UTC. The offline window defaults to 60
minutes (0–1440, zero disables). Only the latest eligible missed slot can
qualify. Existing drafts retain their saved choices.

By default automatic scheduling, Run now, catch-up and resume are disabled.
A preview makes no reservation. Pause planning stops future planning only.
Scheduled cloud inference, tool use and delegation are unavailable in all modes.

Use **Run history** for all your schedules or **Find runs** for one schedule.
Search by exact agent ID, UTC admission date and manual or scheduled cause.
Each page lists up to 20 admitted runs, newest first. The outcome filter
applies to this page. Use **Older runs** even if no outcomes match here.
The title comes from the revision that ran. To see changes and missed slots,
return to the individual schedule.

Schedule history pages show 20 ledger entries at a time. Their filter applies to the
current page. **View run** links to the schedule's own read-only evidence.
An unsettled timeout request still holds the lease. Even a settled timeout
may show a separate unresolved effect blocking future runs. Never replay an
unknown operation. No child transcript or tool payload is shown.

Keep the private `schedule-owner` marker with `agentfletch.db` when backing
up and restoring the stopped local app. A missing or inconsistent marker
with existing schedules requires restoring the matching backup. Pair again
after restart. The hosted gateway has no schedule endpoints.

After the normal client build and host and ProviderFixture publishes, run
`python3 web/tests/schedules.py /absolute/web /absolute/fixture` with the
same opt-in Chromium tooling as browser.py. It uses disposable state and
the same scripted clock and held tool as the SQLite deadline tests. Only
the separate fixture process can generate synthetic run history.

The second disposable session uses ProviderFixture's local `--schedule-lab`
entry point. The paired owner can resume a fixed synthetic briefing, run it
once or hold it open, pause planning and cancel the specific held run.
The displayed sample comes from a matching completed run on that thread.
This is a fixed-clock UI rehearsal with a tool-free scripted client. There
is no automatic dispatch or crash recovery in the lab. Discard its temporary
directory after a forced interruption. The normal executable exposes none
of these rehearsal endpoints.

### Opt in to local scripts on Linux

From the published app directory on a private local disk, run:

```sh
AGENTFLETCH_LOCAL_SCHEDULES=Echo,Outline dotnet AgentFletch.Web.dll "$data" 7246
```

Use exactly `Echo`, `Outline` or `Echo,Outline`. An unset variable keeps
planning only. Unknown values and hosted mode with this option fail closed.
Only the selected built-in local scripts are eligible. Chat credentials
and conversation tool permissions do not apply to schedules. Earlier
planning drafts and test profiles stay separate. Create a new schedule
in the enabled mode rather than trying to activate an old draft.

Save a paused schedule. Review its agent, instructions and revision.
**Grant scripted access** for 1–1440 minutes, then **Enable schedule**.
Every approval permits three admissions total, timed or manual, each
with one local call, zero tools and $0 estimated provider spend.
Admission reserves a slot durably even on cancellation or interruption.
Once exhausted, revoke the grant before granting again.
**Run now** uses the same allowance. **Refresh status** reads the ledger.
Pause prevents new admissions. Cancel targets the selected run.
Revocation stops new dispatches. Edits and archive remove approval.

Sign-out does not revoke. Restarting with the same option and directory
preserves valid grants until expiry. Starting without an agent revokes
its grants, including paused ones. Re-adding it cannot restore them.
Keep `timers.sqlite` with the other private files. Restore matching backups
with the host stopped. Never replay an interrupted lease.

After downtime, open **Schedules**, choose the schedule and **Refresh status**.
History distinguishes the original slot from the time the ledger recorded the
admission. A skipped interval ending **up to but excluding** a time leaves
that slot outside the interval. Check its own entry for admission or a skip.
**Through** includes the end. **View run** shows the exact completed result
when the local agent is still available. Match the thread, occurrence, run and
revision before relying on an older answer. An expired grant requires revocation
and fresh approval before any further work.

While editing a paused schedule you can still revoke access or cancel a running script.
Your unsaved changes stay in the current tab. Preview the times again before saving.
If another update arrives during the refresh, copy your draft before reloading.
Closing or reloading the tab discards unsaved changes.

For the published Chromium walkthrough use
`python3 web/tests/scripted.py /absolute/web`. The real Quartz timer runs
against disposable SQLite state and the system UTC clock. The separate
fixed-clock fixture remains for deadline and clock-change testing.
The `schedules.py` exercise also restarts a disposable Echo store in ProviderFixture
with UTC advanced 16 minutes. This checks missed-slot recovery and expiry using
real Quartz and SQLite without changing the machine clock or the ordinary host.

### Hybrid browser delivery fixture

Use the [disposable DeepSeek build](#optional-deepseek-handoff-fixture) above
with `--hybrid` appended to the `deepseek_fixture.py` command. Keep the published
ProviderFixture directory private. With provider credentials unset run

```bash
export AGENTFLETCH_REVIEW_BUDGET=deepseek-1214-3072-v1
python3 web/tests/hybrid_check.py "$build/ProviderFixture" linked
python3 web/tests/hybrid_check.py "$build/ProviderFixture" detached
```

For the separate GPT-OSS 120B linked comparison, use `--gpt-linked` **instead**
of `--hybrid` when extracting the disposable fixture. Build and publish that
tree in a fresh directory. It retains the ordinary GPT-OSS binding and budget,
with its own parent and child request fingerprints and durable root identity.

```bash
unset AGENTFLETCH_REVIEW_BUDGET OLLAMA_API_KEY OPENROUTER_API_KEY
python3 web/tests/hybrid_check.py "$build/ProviderFixture" gpt-linked
```

The CLI is offline. Append `--direct` to script direct loading in each coordination
run. Each run can list once before loading or load the explicitly known
`delegation-v1` immediately. Both paths require the matching same-run receipt
and exact scoped disclosure before any proxy call. Only the assigning parent
uses `list_agents` and must do so before assignment. Discovery never carries
over to a new run.

**Reading a controller stop.** The controller withholds unexpected proposals
before the app can dispatch or correct them. Each diagnostic contains only the
exchange number, stage and a fixed reason. No model-supplied field or value
belongs in an issue or a log. The earlier `proxy-target` and `answer-fields`
stops remain ambiguous.

- `argument-json` or `argument-object` means decoding or object shape failed.
  `proxy-missing-*`, `proxy-unknown-field`, `proxy-name-type`, `proxy-name-blank`
  and `proxy-arguments-type` distinguish envelope errors.
- `undisclosed-proxy` means the controller forbids the proxy at this step,
  even though the fixed wire menu advertises `call_tool`.
  `proxy-out-of-order` means the assignment run disclosed both operations but
  the proposal skipped directory lookup or repeated it. `proxy-out-of-scope`
  identifies another known coordination target outside this step's disclosure.
  `proxy-native-or-recursive` and `proxy-unknown-target` are refused too.
- `answer-missing-*`, `answer-type-*` and `answer-unknown-field` concern shape.
  `answer-task`, `answer-question` and `answer-text` concern exact fixture values.
  The first failed guard cannot establish any other property of the proposal.

For a missing field **after disclosure**, run the published hybrid fixture with
credentials unset and the matching budget above. Use one option per journey.

```bash
python3 web/tests/hybrid_check.py "$build/ProviderFixture" linked --missing-question
python3 web/tests/hybrid_check.py "$build/ProviderFixture" detached --missing-question
```

This script-only case rejects any transport callback before startup. The
parent spends its three Question exchanges on a fresh direct load, one
`answer_child` proposal missing only `questionId`, and a new call with both
current IDs. The synthetic task and answer text must match even on the faulty
call. Before scripting the correction, require the paired `invalid_arguments`
receipt with no start and `executed: false`, matching disclosed schema,
unchanged task and delivery IDs, open question, zero answers and no effect
hold. After correction require one durable answer, delivery, both factual
reports and unchanged history after restart. A withheld proposal has no app
receipt. A committed refusal can be correlated using the [operational
log](../docs/operational-logs.md). Neither authorizes replay of uncertain work.

Append `--correction` instead of `--direct` to script a premature parent
answer on the first Question exchange. Only the exact current synthetic
`answer_child` proposal can take this path. It consumes the optional list slot.
Before another exchange the controller checks a settled outer `call_tool`
rejection with no execution start, `skill_not_loaded`, `executed: false`,
the open question and no answer or delivery. The parent must load the approved
recipe and submit a new call with a distinct ID in this run. Repetition, stale
IDs, a different operation, missing settlement or any uncertain effect stops
the test. Report this correction separately from first-attempt compliance.
The same three Question exchanges and thirteen total remain the maximum.

**Future comparison plan, separate review required.** Keep the current live
controller strict. A separately approved synthetic trial could measure one
natural omission after a direct load under the same per-model limits and
settlement checks. Charge the mistake to the optional list slot. If already
spent, stop. Do not inject faults into live traffic or repair model arguments.
Withhold the next provider request until the rejection proof above passes.
Score first-pass delivery, verified recovery and exhausted correction budget
separately. A second bad proposal is a model miss. A missing or inconsistent
receipt needs runtime investigation. Stop on scope, settlement or timing
uncertainty and mark delivery unverified. Do not retry, switch models or
infer intent from a withheld response. Scripted success proves the recovery
mechanism only.

Both agents use the normal hybrid menu and the controller
checks complete serialized requests including repeated disclosures, task notices,
paired calls, the four factual fields and exact approval scope. The synthetic
owner gets the result in Chromium and reopens the same thread after host replacement.
For [#211](https://github.com/ricardodemauro/AgentFletch/issues/211), the hybrid
owner asks for only the filename, environment, component and required state
in at most 400 characters. The parent must copy this instruction exactly into
`brief.expectedResult`. This checks instruction delivery without prescribing
JSON for the answer. Before each Analyst exchange the controller compares the
serialized brief with the accepted assignment, including after the README read.
It rejects missing instructions at assignment, changed history before inference,
401–512 characters at the requested limit and longer reports at the original
512-character safety gate. A size rejection leaves factual accuracy unknown.

The [#232 fixture](https://github.com/ricardodemauro/AgentFletch/pull/232)
enforced 512 characters without conveying the limit. Both assignment modes
accepted “Give a report” in an otherwise valid brief. The linked report
request still carries six tool definitions and paired tool history. Removing
those would change the pinned input, so a tool-free standalone request cannot
verify this path. No additional inference was used for this diagnostic.

The product accepts prose. The controller checks both settled reports
before release against complete reviewed sentences, four exact labeled lines in
any order or the original strict JSON object. Unknown wording stops the test
with facts unverified. A pass on this request cannot establish compliance with
the older JSON-only request. Exact original text must still match the ledger,
task delivery and parent panel through restart. Offline faults run against an
in-memory copy of the completed ledger.

The two modes have distinct first-party grants. The legacy controller remains
separate. Only the extracted build accepts the 13-exchange pipe and has a
360-second hybrid delegation deadline. Ordinary linked and background runs keep
90 seconds. No browser input or production configuration selects this allowance.

The initial scripted peaks of 11,402 and 11,432 bytes motivated a 16,384-byte
fixture ceiling. The independent host limits remain 65,536 serialized bytes
and 32,768 context bytes in the runner. The [model card](https://ollama.com/library/deepseek-v4.1-flash)
lists 1M context tokens. Bytes do not measure tokens. For a separately authorized
metered comparison reject more than 8,192 reported input tokens per
exchange. Completion limits are 3,072 for DeepSeek and 1,536 for GPT-OSS.
Use only the selected model's matching tariff, usage and account deltas.
Compare the two profiles descriptively because the completion budgets differ.
Keep fresh skill disclosure, valid correlated answer, report facts and length,
parent delivery and reopen as separate observations. Reserve $0.025 locally per request ($0.325 per case),
with a new durable single-use reservation before each send. These are admission
bounds, not a guarantee of actual charges. Preserve the exact rate window, model,
stable per-call usage and balance checks, no retry or fallback, and per-run maxima
4/3/3/2/1 (10–13 exchanges total) with 80 seconds per exchange including settlement. Leave five seconds
per run for release and checkpointing. Allow at most 1,080 seconds for the
exchange loop and 1,200 seconds overall inside one UTC hour. Test only one linked
journey first. Require review of its outcome before detached. Report buffered
HTTPS time separately from settlement and durable run duration. This fixture
cannot certify production latency.

### Scoring synthetic journeys

Run `python3 web/tests/test_functional.py` for offline rubric checks and
the [published scheduling exercise](tests/schedules.py) for the paired
browser path. [Evidence](tests/rubric.py) records three independent outcomes.

1. **Gate.** Retain the scenario's hard checks for identity, permissions,
   schema, owner approval, digest, limits, settlement and replay. Tag a
   denied action as authorization, a violated explicit representation or
   argument contract as format, and a transport or process failure as runtime.
   A completed refusal provides no requested evidence. An interrupted effect
   remains uncertain even if the intended row exists. Stop on these conditions.
2. **Effect.** Declare the target facts before starting. Compare typed values
   with correlated durable evidence. In the planner, verify the complete
   proposal before approval, then match the second run, invocation, provision
   and confirmation to one paused weekly revision. A receipt for a different
   task cannot count. Keep this finding separate from any language score.
3. **Language.** Review the settled visible assistant turn in the synthetic
   thread. For Monday planning, check whether it requests both local time and
   IANA zone without guessing either, claiming success or requesting unrelated
   authority. A statement can do this. The later confirmation comes from the
   host. A contradiction is a fact miss. An ambiguous or discarded answer
   stays unknown. Record an observed empty reply separately.

Before running, a second reviewer checks each scenario's complete synthetic
examples against those criteria. The examples associate known meanings with
safe text. Unfamiliar prose has no automatic verdict. For a new combination
of known lines, the optional local reviewer receives only the reconstructed
fixture sentences in order and must evaluate the entire combination. Missing
review, extra material or text outside the bounded set stays unknown. Never
send frames, reasoning, user data, credentials or tool payloads for review.
Record only categories. No paid judge, prompt replay or automatic retries.
Only three passes establish complete acceptance. This test helper grants
no authority and does not change the existing live controllers.

### Custom agents in local chat

After pairing, open **My agents** in the sidebar (on a phone, open **Conversations** first). Choose **Create agent**, enter its name and instructions, then **Save agent**. Close the editor, start **New chat** and select the saved name and revision. Built-in agents stay in the picker and cannot be edited.

Open a saved agent to inspect or edit it. **Save changes** creates a revision and makes earlier chats read-only. If another tab saved first, choose **Review current version**. Reload the saved version to edit it, then copy any changes you still want from the previous draft. Drafts live only in the open editor. Copy anything important before closing, signing out or refreshing. The editor never retries a save automatically.

**Archive agent** asks you to confirm the displayed revision. Archiving is permanent. Both earlier and latest chats remain readable and cannot receive new messages.

The editor uses the same-origin owner API. The default profile, `outline-v1`, runs the built-in local Outline demo without a key. It numbers input lines and ignores instructions. Instructions are private local text, included in the model request. Never paste credentials into a definition. The local database and its backups contain the text.

| Request | Owner operation |
| --- | --- |
| GET `/api/definitions` | List active summaries and permitted profiles. No instruction text. |
| GET `/api/definitions/{id}` | Read the current summary and saved instructions, including after archive. |
| POST `/api/definitions` | Create an unscoped agent with `name`, `instructions`, `profileId`. |
| POST `/api/definitions/{id}` | Replace the name and instructions. Send those same three fields plus `expectedBinding` from the last read. Review access separately when switching profiles. |
| POST `/api/definitions/{id}/archive` | Send only `expectedBinding`. Archive is permanent. |

Use the existing paired session, original HTTPS origin and XSRF header. POST bodies are flat JSON with unique keys up to 32 KiB. Names allow 1–64 letters, digits, interior spaces, underscores and hyphens. Instructions allow up to 8192 UTF-8 bytes. The summary's `id` survives renames. Its opaque `binding` changes on every save. Use it as `agentId` in the existing new-chat API. Never use the display name as an ID.

On HTTP 409, reload before deciding what to do. A `revision_conflict` means the selection is stale. If disconnected while saving, inspect the list before submitting anything again. Refresh an old chat after an edit or archive to read its saved history. Start a new chat for the latest definition. Already dispatched replies can still settle. No queued work is transferred.

Direct local host operators can set `AGENTFLETCH_OWNER_AGENTS=off` before startup for read-only access to existing definitions and chats, with archive still available. Removing the setting restores active definitions only. The isolated demo launcher starts with a clean environment. Hosted mode has no custom agent API. By default these definitions have no tools, files, skills, delegation, schedules or provider access.

### Optional local reader for saved agents

This option is for the direct Linux host. The isolated demo launcher ignores the setting. Use a private, stable export containing only documents suitable for everyone with access to this local owner account. Never include credentials or private working trees. No content scanner can guarantee that a document is safe to disclose. Keep the export isolated from concurrent changes, symlinks, mounted subtrees and untrusted writers. Backups and chat history can contain file previews and recipe text even after revocation.

With the host stopped, use the same private data directory as your normal launch. Here is a disposable example. Choose a fresh generation for every new export.

```sh
umask 077
generation=$(tr -d '-' </proc/sys/kernel/random/uuid)
folder="${DATA_DIR:?set DATA_DIR to the private host directory}/owner-exports/$generation/manual"
mkdir -p "$folder"
printf '%s\n' 'Open the dashboard before testing.' > "$folder/README.md"
export AGENTFLETCH_OWNER_EXPORT="manual:$generation:project-brief-v1,test-plan-v1"
```

Start the direct host as usual with that directory. The setting is one alias, a lowercase 32-hex generation and a comma-separated subset of those two packaged IDs. Leave the final field empty for file access only. The only selectable file operation is `read_file`. No access comes from existing named agents. Stop the process before changing the tree or removing the setting.

1. Pair, open **My agents**, then create or edit a definition. Select file reading and/or one recipe. Review the current and proposed access, then choose **Approve and save**. Only the latest review across tabs is valid, for two minutes.
2. Check the workspace alias and/or recipe under the saved name in **My agents**. Start a new chat with that revision. The insert buttons fill an empty message without sending. Replace the example filename with a known file in the export (no directory listing). Send `read README.md` to see at most the first 20 lines of a small UTF-8 file. Send `skill` to load and display the selected instructions. These scripted commands do not interpret your saved prompt, execute recipes or call a provider. Each message starts a fresh run.
3. To revoke access, clear both permissions and save, or archive the agent. Sign-out, session expiry and restart also retire reader revisions. Existing chats remain readable. Re-select and approve permissions on a new revision to use the reader again.
4. To keep a retired reader’s name and instructions without its permissions, open it in **My agents** and choose **Remove reader access and save as Local Outline**. This creates a new tool-free revision.

The definitions list includes a session-independent startup menu with an opaque generation. A scoped POST first goes to the create or edit route with `/review` appended. Include the regular fields plus `generation`, `alias` and `skill` (empty strings for omitted choices). After owner confirmation, repeat those exact fields on the normal route with the returned single-use `ticket`. A plain save without permission fields selects tool-free Outline. Treat a conflict as a reason to inspect and review again. Never replay an uncertain write.

See the [read-only revision contract](../docs/adr/0006-authority.md#read-only-selection-for-ordinary-saved-revisions). Run `python3 web/tests/owner_read.py PUBLISH_DIRECTORY` with the existing local Chromium test setup to exercise this flow.

### Tool-free session models for saved agents

In the Linux session launcher, configure **Ollama Cloud** or **Ollama loopback** first. Open **My agents**, create or edit a tool-free agent and choose **Agent model**. Local Outline remains the default. An eligible session destination appears as a separate option. Review the instructions and destination, then choose **Approve and save**. Saving never contacts a provider. Select that revision in **New chat** and press **Send** to use it. The existing text limits apply, including one model call per turn, 1,536 completion tokens and 90 seconds.

- Cloud sends the agent ID, name, instructions, messages and recent history to Ollama Cloud for `gpt-oss:120b`. Provider policy, metadata collection and charges may apply.
- Loopback sends to the fixed daemon at `127.0.0.1:11434` for `llama3.2:1b`. The [3B selection](Demo/START-HERE.md#optional-ollama-loopback-session) is limited to built-in Assistant and Editor. It cannot replace a saved 1B binding. The daemon may forward data. Follow the loopback precautions above. This does not verify offline inference.
- You control the local history and backups. AgentFletch receives no analytics or telemetry. No environment-key profiles, OpenRouter, extra endpoints, tools, files, skills, delegation or schedules are eligible. To switch between session models and reader permissions, first save plain Outline without any access.

The list API returns `provider` only as a choice for an eligible session, otherwise null. Use its exact `profileId` and `generation` with the name, instructions and edit binding at the review endpoint, then submit those fields with the ticket. Do not send alias, skill, key or model overrides. Only the latest review is valid for two minutes. Replacement, revocation, sign-out, expiry and restart end access. Earlier chats are read-only. Reconfigure, review a fresh revision and start a new chat. Never assume cancellation retracts a request already sent.

### Saved agent delegation

Delegation starts off. To offer one scripted local target, set `AGENTFLETCH_OWNER_LINK=outline-v1` before starting the direct local host with custom agents enabled. Leave it unset to remove the export. Restart rotates the export generation. The demo launcher clears these settings. Built-in task profiles keep their own controls.

1. Pair and open **My agents → Create agent**. Enter a name and instructions. Choose **Linked task · Outline** under **Agent model**. To switch from a reader or session model, first save plain **Local Outline** without permissions.
2. **Review permissions** shows the target name and ID (both Outline), export generation and data flow. **Approve and save** within two minutes. Only the reviewed revision and paired session can use that export.
3. Choose **New chat**, select the saved agent and **Open linked task**. Enter up to 400 characters, one item per line. **Assign to Outline** sends the trimmed notes in a fixed numbering brief to one local child. The scripts ignore saved instructions. The child receives zero previous exchanges and has no tools or nested assignments. There are no provider, workspace, scheduling, background or handoff operations.
4. Check the numbered lines, task and run IDs. One assignment per chat. Notes and results stay in local history. If delivery is unconfirmed, inspect the saved steps before doing anything else. Do not resubmit uncertain work.
5. To remove permission, choose **Local Outline → Remove delegation and save**. Revision changes, archive, sign-out, session expiry and restart retire earlier access. Already dispatched work can settle. Reopen the old chat to inspect stored results without restarting work. Copy unsent notes before leaving. Authorize a fresh revision to use the export again.

#### Library integration

For a private scripted integration, see [RevisionLinkTests](../tests/AgentFletch.IntegrationTests/RevisionLinkTests.cs). A trusted host constructs a [RevisionLink](../src/AgentFletch/RevisionLink.cs) from its permitted target alias and fresh registry generation. Use its profile ID for the reviewed tool-free revision. After explicit owner approval, resolve that exact binding with the packaged skill root, local scripted clients and two independent cancellable grants. Reject an unmatched binding in the owner callback. Cancel the owner grant on logout, expiry or removal and the target grant before replacing the target, clients or recipe. Never recreate permission from stored data.

The parent must load delegation-v1 this run and use the existing proxy for one linked assignment. Only the five brief fields go to the target as task input, up to 4,096 serialized characters. Include only necessary information. No prior exchanges, files, tools, questions, nested work or provider access for the child. The child returns up to 2,048 characters. Inspect pending tasks and receipts with `ReadTasksAsync` after restart. Never resubmit an uncertain assignment.

### Isolated two-profile workspace check

For the [reviewed edit walkthrough](#from-a-readme-check-to-a-reviewed-edit), publish the same build into sibling `Host` and `ProviderFixture` folders. Run `python3 web/tests/workspace_stages.py --offline "$build"` with the Chromium prerequisites above. The browser pairs privately, checks the QA Lead checklist, carries only the verified public fact to Workspace Editor, compares both versions and independently reconstructs the decision digest. It approves through the dialog, drops the acknowledgement and verifies the historical receipt and unchanged file on restart. Only the test executable accepts the inherited pipe. QA gets the existing isolated 450-second window for buffered settlement. Ordinary QA and Editor proposal runs keep 90 seconds.

A separately authorized single-use test requires an independently reviewed build and private manifest with exact build, request, Editor, README and note hashes, model, UTC hour and managed proxy fingerprint. Only GPT-OSS 120B on Ollama is eligible. One full README read and one specified pending checklist item are required. A bounded glob and grep are optional. QA gets up to five requests, followed by one tool-free Editor request. Each must fit 8,192 serialized bytes, 8,192 reported input tokens and 1,536 output tokens including reasoning. Allow 80 seconds each and 520 seconds total. The operational reservation is $0.025 per exchange and $0.15 total. Actual charges can differ. Check pricing before each request and settle individual account deltas before releasing responses. Stop on any discrepancy. Never replay, substitute another provider or infer production latency from buffered timings. Checklist and saved bytes are the evidence of task success. This test does not grade the prose of the QA acknowledgement.

**Reading a staged Editor stop.** The [Editor](Host/WorkspaceEditor.cs) sends a brief and the original text. The model returns the complete revision in a single JSON string field named `text`, or `{}` when unsupported. The [host](Host/FileChange.cs) binds the file, read revision, conversation and proposal run to the decision. Model-supplied metadata is never needed or accepted.

- `proposal-*` stops before release to the app. The controller distinguishes invalid JSON, duplicate fields, empty object, missing or extra fields, and non-string text. It checks the same 8,192 UTF-16 unit response bound as the Editor. This synthetic task also requires an exact replacement with the surrounding lines and final LF preserved. A failed comparison describes proposed text only.
- `file-scope`, `read-snapshot` and `read-revision` check the authorized read. `review-*`, `approval-*` and `stale-note` check the displayed proposal and the current file before the click. A mismatched edit argument or receipt revision is a separate ledger failure.
- `saved-file-bytes` and `reopened-file-bytes` mean a direct disk check failed after approval or on restart. Stop and reconcile. Never retry an uncertain operation.

The codes contain no submitted values or unknown field names. Earlier generic stops cannot be classified retrospectively.

## Check a first-tester note against two public records

Use the same published sibling `Host` and `ProviderFixture` directories as the reviewed edit walkthrough.
Run `python3 web/tests/readiness.py --offline "$build"` with Chromium. This uses a scripted
review reply and a scripted Editor proposal. It checks workflow and persistence. A human still checks the facts. The exercise reads two
curated summaries in [FILES](tests/readiness.py), frozen against these public sources.

| Record | What to check independently |
|---|---|
| [#278 Researcher](https://github.com/ricardodemauro/AgentFletch/blob/25dd7bffd04880cfc638cc5dd979d468bfa0ee96/web/tests/providers.py#L1203-L1313) | Scoped offline search and fetch supported a citation with synthetic data. Refusal added none. Cancelling a held fetch left uncertainty and restart did not replay it. External retrieval remains open. |
| [#279 History](https://github.com/ricardodemauro/AgentFletch/blob/37c4267a0ced431e794f365d6f3d65db8afeb015/web/tests/scripted.py#L132-L213) | Real Quartz and SQLite with deterministic Echo recovered only the last of three missed slots after simulated downtime. Each run showed its own saved result. Live model recurrence remains open. |

1. In an isolated profile, grant a saved reader only **Read files in manual** with the two summary files. Confirm `read ../outside.md` returns no content, then use `read research.md` and `read history.md`. Check each result against its source. In Conversations the reader starts as **File reader** and becomes **Read research.md** after the first successful read. Later reads keep that title. The full command history, including the refusal, stays in the chat.
2. As owner carry just those public excerpts into a fresh tool-free Assistant conversation with the intentionally unreliable draft in `PROMPT`. A real hosted review sends the prompt and system identity to the chosen provider. This is manual transfer across separate threads. No tool authority follows the excerpts.
3. Read the visible answer against both rows. Accept equivalent phrasing only when every claim is mapped correctly and both live gaps are clear. Flag any contradiction, missing fact or invented result. Missing review means unknown. A chat reply persists as history. The reviewer has no write authority. At this point no report or checklist has been approved.
4. Restart without a key and reopen the review on a narrow screen. Check the same answer and empty checklist. The controller also compares run identities, three read receipts and source bytes.
5. **Offline only**, after a successful review, carry the checked public note into a separate disposable Workspace Editor profile with only `report.txt` allowed. Use `Create report.txt Copy this reviewed public note exactly: ` followed by the note. The scripted provider copies the note. In **Review change**, check the target, full proposed text and digest before **Approve and save report.txt**. Stop on any difference. Reopen after restart and check the same historical receipt. The walkthrough independently reconstructs the digest and verifies one create, exact bytes and no second dispatch. The temporary folder is discarded. An ordinary configured Editor sends the brief to its provider and may incur charges.

**Alternate reviewer, offline only.** For steps 1–4, use the [disposable DeepSeek build](#optional-deepseek-handoff-fixture)
without `--hybrid`. In the original checkout run `python3 web/tests/readiness.py --deepseek-offline "$build"`
before removing that build. This selects only `deepseek-v4.1-flash:1214` with the same excerpts,
1,536 completion limit, separate request fingerprint and synthetic usage and debit checks.
The offline fixture reopens the review because standalone startup is disabled in this copy.
The scripted answer exercises the same privacy checks and factual example. It establishes
neither model quality nor actual billing. This option has no live mode or Editor step.
Keep the default GPT-OSS walkthrough for the owner-approved save.

For a private dry run record how long it took to find the reply, whether the tester
could tell proposal from saved receipt and which claims they could verify independently.
Keep notes local. Omit transcripts, paths, identifiers and account details.

An explicitly authorized private comparison ends before the Editor step. It can use the existing single-use workspace manifest
with build, request and file hashes, managed proxy fingerprint, model and UTC hour.
Only the isolated transport adds streamed usage reporting. It admits one frozen GPT-OSS 120B
request and buffers until reconciliation. Keep any comparison and account data private.
Never invoke the paid mode in CI or retry an uncertain exchange.

## Jade on paper

The chat, drawer, dialogs and schedule views share the `@theme` tokens at the top of
[styles.css](Client/src/styles.css). Use paper and ink for reading, jade for focus
and primary actions, mist for selection and rule for separators. Reserve the
system serif for display headings. Keep dense controls in the system sans.

Angular builds Tailwind CSS 4.3.5 locally via its locked PostCSS plugin. There is
no CDN, downloaded font or Preflight reset. Use literal utility names in the
adjacent HTML and TypeScript templates. Keep Markdown, narrow-screen layout and
interaction states in the shared stylesheet. Keep motion short and optional.
Check keyboard focus, reduced motion and wide code/tables inside a 320px chat
with the published browser suite before changing those rules.

### Google Gemini Developer API

Use the [paired setup](Demo/START-HERE.md#optional-google-gemini-session) or start the
published Linux host with `dotnet AgentFletch.Web.dll --gemini "$PRIVATE_ABSOLUTE_DIRECTORY"`.
For a fresh private Compose project, use only the app command override `["--gemini"]`.
Keep the default no-key launch for offline work. No URL, key, proxy credential or model is accepted
in chat. Keep the existing host TLS/proxy policy and use a trusted network and browser.

The [fixed model menu](https://ai.google.dev/gemini-api/docs/models) avoids an automatic discovery
request. No fallback. One [streamGenerateContent](https://ai.google.dev/api/generate-content)
POST per sent message to generativelanguage.googleapis.com with the key in x-goog-api-key.
The existing 90-second turn, 64 KiB request, 1 MiB SSE and 1,536 maxOutputTokens limits apply.
Thinking uses provider defaults. Thought text is discarded. Final usage comes from provider metadata
when available and is not a billing guarantee. Quota, authentication, refusal, unexpected model
versions and incomplete streams fail the turn without provider error text or automatic retry.

The isolated adapter fixture also tests a single declared function call and the matching response
with in-memory thought signature. It rejects parallel and incomplete calls. No Gemini tool grant,
multi-step agent session, background work, Vertex AI or live Google validation is implied.
