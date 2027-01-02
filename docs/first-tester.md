# Private first-tester worksheet

**Bring your own LLM. Keep your own data.** This exercise needs no key or account.
Use only synthetic notes. Keep the candidate and feedback private.
AgentFletch is source-available under MITNC-1.1, outside the OSI open-source
definition. Preserve the existing Apache-2.0 grants and third-party notices.
See `notices/LICENSE` and `notices/LICENSE-SCOPE.txt` in the archive.

## Before starting

Use a trusted Linux x86-64 desktop, normal user, private local home, dedicated
Chromium profile, Bash, GNU utilities and the .NET 10 SDK including ASP.NET Core.
The runtime alone lacks certificate management. No Node installation is needed
to run the extracted folder. Close other localhost services. Keep port 7246 free.

Record the setup time. Check the archive digest against a trusted owner record
before extracting. Open the included **START-HERE.md** and follow its HTTPS
instructions. Trust changes affect your account beyond this demo. Stop if the
browser warns about the certificate. Never bypass the warning.

From the extracted folder run `./start-demo` without options. Open
https://localhost:7246 on that computer and pair with the one-use code from
`~/.agentfletch-demo/pairing.txt`. Keep the terminal open.

| Task | Try | Check |
|---|---|---|
| Make a list | Choose Outline, insert example notes, edit one line and send. | Insertion alone sends nothing. Check the numbered reply and order. |
| Switch chats | Start a new Echo chat. Put two asterisks on either side of an invented item. Send once. | The request stays literal. The reply shows bold text. Find both chats in Conversations. |
| Resume | Sign out, stop with Ctrl+C, restart and pair with a fresh code. Narrow the window, reopen both chats and reload. | Check for one answer per request. Inspect history and pending messages before resending anything. |

Try another synthetic task of your choice. Which action was hardest to find?

## What is covered

| In this demo | Still separate |
|---|---|
| Local deterministic Outline and Echo, Markdown and saved history | LLM quality, local Ollama, external research, autonomous reviews and file approvals |
| Planning-only schedules and narrow Chromium layouts | Recurring live inference, physical phones and Windows |

The no-key demo sends no prompts to a provider. Optional provider sessions have
separate data and billing policies. Leave those options off. Fresh Linux user
profiles have been exercised. A [separate Debian 13 check](https://github.com/ricardodemauro/AgentFletch/issues/260#issuecomment-8291756866)
of the #283 package with a fresh official SDK passed certificate-validated
HTTPS/WSS, two chats and history restoration after the user-local OpenSSL
trust step in START-HERE.md. Chromium was missing and its installer returned
HTTP 403. Ordinary desktop browser trust and independent browser acceptance
of the #284 build remain open.

Sign out and stop the process before backup or cleanup. Local history and backups
are plaintext. Follow **START-HERE.md** to copy the whole private data directory,
restore into an empty location or discard only disposable test data. Clearing
cookies leaves saved chats. Certificate trust is separate.

## Local feedback

Build (from COMMIT) ___ · OS ___ · browser ___ · SDK ___ · setup minutes ___

Mode and model (no-key Outline or Echo) ___ · Optional outcome (blocked,
completed with friction, incorrect result or uncertain) ___

| Step | Unaided / helped / blocked | Expected vs observed | Surprise or missing control |
|---|---|---|---|
| Setup and pairing | | | |
| List | | | |
| Two chats | | | |
| Resume | | | |
| Free exploration | | | |

Describe one short synthetic reproduction and its impact. Choose bug,
UX friction, feature request or quality discrepancy. For quality, note the
expected fact and observed difference without assuming a cause. If an
action might have taken effect, do not repeat it. For suspected exposure
or unauthorized access, stop and keep details private. No private reporting
channel is verified. Wait for confirmed instructions from the owner.

Keep notes local. There is no automatic upload.
Public issues are public. Exclude prompts, chat text, logs, keys, pairing codes,
paths, private screenshots, account usage, backups, trace IDs and receipt IDs.
