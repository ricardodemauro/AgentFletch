# Persistent single-owner host · local design and acceptance

Keep one Linux .NET 10 process serving Angular, HTTP and the existing Pi WebSocket on IPv4 loopback. Keep one private SQLite directory, thread catalog and worker. No new transport, demo lease, default cloud thread or new protocol. The first slice supports existing local agents, checklist and delegation workflows. Start offline. Hosted startup rejects ambient model keys or cloud tool flags without an explicit grant. No import of local or preview conversations.

## Boundary

Use an explicit hosted command and a one-time initialization of a new empty 0700 directory under a trusted persistent parent. Bind its exclusive owner.lock to the canonical HTTPS origin. Reject wrong modes, missing database, stale or missing configuration and changed origins. Never silently recreate lost state. Do not share with the temporary preview or local installations. Back up and restore the whole directory offline. One host only.

An independently administered same-machine gateway authenticates one owner on every path including upgrades, validates SNI and authority, terminates HTTPS on a dedicated DNS name at 443 and closes existing sockets on revocation. No alternate access, caching, payload logs or URL logs. Reject ambiguous requests, strip client admission and forwarding headers, and inject one secret X-AgentFletch-Admission only after authentication. Forward exact canonical Host and original Origin without synthesis. Use HTTPS to 127.0.0.1 with verified localhost identity. Gateway proof conveys admission only. Pair separately via a private operator channel. Retain secure session, XSRF and WebSocket origin enforcement. On compromise block ingress, stop host and rotate proof before reopening. Sign-out revokes the app session. Use Stop and clear queued work separately because accepted work can finish after disconnect.

## Done for this slice

Publish the normal Angular and .NET artifact. Require negative tests for wrong mode, forwarded claims, wrong proof, Host and Origin, missing pairing and XSRF. Through a disposable TLS gateway exercise a real paired browser with two conversations, streaming, checklist receipts, restart, fresh pairing and sign-out. Preserve local defaults and existing worker, queue and delegation paths. No real external identity or provider exercised.

## Optional Ollama grant

Require explicit server-side route grants and separately approved native tools. Keep provider secrets in service-only secret injection. Retain existing run limits (one ordinary call or at most two calls with one granted tool), no fallback and no implicit retries. After offline initialization, supply these only to the service running --hosted.

* Set AGENTFLETCH_HOST_MODEL to v1/ollama/gpt-oss:120b and AGENTFLETCH_HOST_LIMIT to a cumulative request ceiling from 1 through 10000. Inject OLLAMA_API_KEY privately. Leave OPENROUTER_API_KEY and AGENTFLETCH_DIRECTORY unset.
* New chats default to Assistant with this one model. Assistant and Editor have no tools. To add Cloud checklist with write_todo, also set AGENTFLETCH_CHECKLIST=1. The local Checklist stays independent. Remove all four provider settings and restart to disable cloud access without resetting the counter.
* One host-wide slot is durably marked in the exclusive owner.lock before each send, including continuation. Uncertain sends consume slots even if no charge results. A checklist run temporarily holds space for its second request and releases unused capacity at settlement. The UI shows a snapshot, which may be stale across tabs. The host enforces admission. Increasing the ceiling by one grants at most one more dispatch. This is neither a dollar limit nor a billing record.
* Never roll back or replace the lock. Protect the entire directory against rollback. Restoring an older backup also restores an older count. Keep a restored copy offline until the operator reconciles usage and decides a new safe ceiling. The first provider grant upgrades the file format. Old hosts will reject the upgraded state.

Run the browser test with the separate absolute published ProviderFixture directory as the second argument for the offline provider simulation. Only this fixture uses synthetic credentials and simulated responses. Never give tests a live key.

Verify against a mock transport before authorizing a live trial. Confirm actual gateway owner rejection, active socket revocation, trusted backend TLS, storage recovery and service supervision separately before deployment.

## Operator rehearsal

Use one Linux VM, one dedicated unprivileged service account and a trusted parent on a managed persistent block disk with a local filesystem (for example ext4). Require native exclusive file locks and Unix permissions. Avoid temporary VM disks, SMB/NFS shares, shared replicas and autoscaling. Preserve mode 0700 on the state directory and 0600 on the database. Stop the service before copying all files together, including SQLite sidecars. Restore to separate private scratch storage with ingress closed and providers disabled. Verify ownership, receipts and no extra effects before considering a cutover. Never run two active copies.

Build as in [web setup](README.md). From the repository root set web to the absolute published host directory. With the existing Linux browser tooling and a localhost development certificate, run

```sh
python3 web/tests/published.py "$web"
python3 web/tests/owner_browser.py "$web"
```

The second command launches the packaged app, Chromium and a disposable HTTPS/WSS loopback simulator. It checks wrong modes, headers and pairing, local mock conversations, task handoff, exclusive locking, a restart and a cold restore. It uses temporary trust for the simulated edge. It does not verify a real upstream identity, certificate provisioning, physical disk or access revocation. Never expose the simulator.

For a later separately authorized rehearsal behind a verified gateway, set AGENTFLETCH_HOST_ORIGIN to the exact canonical HTTPS origin, lower-case DNS name with no explicit port, path or trailing slash. Inject the same random 32 bytes encoded as 64 hex characters into AGENTFLETCH_HOST_PROOF and the gateway's private admission header. Use service secret injection only. Leave provider keys and optional cloud tool switches unset. Kestrel needs a trusted localhost certificate available to the service account. Keep the directory outside both the application and static roots.

```sh
umask 077
mkdir -m 700 "$state" && dotnet "$web/AgentFletch.Web.dll" --init-host "$state"
# Only after successful initialization. Restart only this command.
dotnet "$web/AgentFletch.Web.dll" --hosted "$state" 7246
```

Use absolute paths. Initialization does not start a listener. Never put it in automatic startup. Pair using pairing.txt sent privately to the authenticated owner after every restart. Keep the gateway off until anonymous and wrong-owner access, WSS revocation and inability to reach the backend directly have been checked. With both gateway variables unset the ordinary local command remains unchanged for local directories.
