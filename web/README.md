# Local chat

One ASP.NET Core 10 process serves the Angular browser build, a same-origin API and the existing Pi protocol over WSS. This is a private, single-owner desktop development host. There is no paid inference, agent tool, background worker or provider configuration. Echo returns the input. Outline streams a numbered version of the nonempty lines.

## Run the published app

Use SDK 10.0.405 and Node 24.22.3 for the build. The [Angular compatibility table](https://angular.dev/reference/versions) pairs Angular 22 with Node 24.15+ on the 24 line and TypeScript 6.0.x. The client locks its own dependency graph. Run these commands from the repository root.

```sh
(cd web/Client && npm ci --ignore-scripts && npm run build)
output="$(mktemp -d)"
dotnet publish web/Host -c Release -o "$output" -warnaserror
dotnet dev-certs https --trust
python3 web/tests/published.py "$output"
cd "$output"
dotnet AgentFletch.Web.dll "$HOME/.agentfletch-chat"
```

Open https://localhost:7246 on that machine. Trust the local development certificate in the browser if your platform requires a separate trust step. Use a dedicated owner-only local data directory outside the application. On Windows configure the directory ACL yourself. Read the one-use code from pairing.txt in that directory and enter it in the app. Keep it private. No credentials go in URLs. An optional second argument sets the loopback port.

Use a trusted workstation and browser profile without untrusted local HTTPS services. Cookies are scoped to localhost, **not isolated by port**. Do not expose via a tunnel, reverse proxy, public binding or shared environment. The host checks the exact Host and mutation Origin, requires a secure strict XSRF cookie plus Angular header, and independently checks session and Origin on WebSocket upgrade. Sign out closes sockets and rotates the pairing code. Restart invalidates sessions. Eight hours after pairing the socket expires and the next session check generates a new code. If browser cookies are lost, restart the process.

## Boundaries and verification

- GET /api/session bootstraps XSRF. POST and DELETE pair and sign out. The owner can list agents, list and create threads. Each private catalog marker must match the stored agent. This first version reads the local histories to derive titles and dates, suitable for small personal stores.
- /t/{id} refreshes the SPA. /ws/{id} binds only to an authorized ordinary thread. One dispatcher per agent owns accepted work across tabs. The owner can issue ordinary Pi commands including queue and abort via the protocol. Server-side session switching is disabled.
- After settlement or reconnect the client reads get_messages and get_state. It never automatically repeats an uncertain prompt. Oversized histories require separate handling. A crash leaving an interrupted lease can require recovery outside this slice.
- CI checks the published application in a disposable folder with a local test certificate, including unauthorized and mismatched catalog entries. No Node runtime is needed after publish. Run the browser check with the same output and a new empty private directory. Select Echo and send literal markup, then create an Outline thread. Use Shift+Enter for multiple lines. Open its deep link in a second tab, send again, verify incremental rendering and busy state in both tabs. Refresh mid-turn and confirm one copy after settlement. Switch threads in the mobile drawer, navigate back, stop the host and restart with the same directory. Reconnect, pair again and verify the same transcript. Sign out and verify access is revoked.
- Admission race check. Delay inbound socket frames during creation. The composer must stay read-only until the prompt reply. Then delay frames on one idle tab while another tab starts a long Outline turn. Send from the stale tab, release the frames and verify a decline, the original editable draft and exactly one committed exchange for the winning tab.


## While a reply streams

**Steer** adds text at the next safe turn boundary. **Follow up** waits for the current work and steering to finish. The buttons are explicit because Enter during streaming inserts a newline. **Stop** requests cancellation and leaves unclaimed messages paused. An item already claimed may have run. **Resume queue** drains remaining work, starting with steering. **Clear queue** removes all currently pending items across tabs without cancelling the active turn.

The browser renders Pi queue_update events. On attachment or settlement it uses get_state and, if pending, GET /api/threads/{id}/queue. The owner-only XSRF-protected POST /api/threads/{id}/drain requires the observed snapshot. A 202 confirms admission only. A 409 requires rechecking the queue. No queued payload is submitted again. The server verifies the stored agent and exact thread and queue under the dispatcher gate.

Drafts stay in memory per open thread across socket reconnects. After a lost acknowledgement, inspect the history and pending messages before dismissing the warning. Only a per-thread warning marker goes into tab session storage when available. Reload, sign-out and closing the tab discard draft text.

For browser verification, send a long multiline Outline prompt. In two tabs add a follow-up and then steering. Check priority and one copy of each after settlement. Repeat with Stop before the first turn completes, refresh and verify Paused in both tabs. Resume from one tab and watch both. On a separate turn stop with pending work, clear it and check after refresh. Delay a response and disconnect before its acknowledgement. Reconnect without submitting and check the retained text, warning and absence of retries.

## Automated browser check

From the repository root, run the following in a development environment that already has Chromium and Playwright for Python. Use the clean publish output created above. The test was exercised with Python 3.12, preinstalled Playwright 1.62.0 and Chromium 156. It does not install a package, download a browser or use a paid provider. Set CHROMIUM to the executable if it is outside PATH. Keep browser tracing and debug logging off to protect the temporary pairing code.

```sh
python3 web/tests/browser.py "$output"
```

This opt-in check exercises both desktop and mobile in one isolated profile. It starts the published process twice against one temporary SQLite directory, uses real Pi messages, drops delivery of a single acknowledgement on one tab and holds the actual queue GET until the UI blocks dismissal. It asserts run order, abort, pause, explicit resume, clear, reconnect, sign-out and committed text. The CI publish job independently runs the standard-library admission checks in published.py. The browser script uses existing development tools and is separate from CI and the application dependency graph.
