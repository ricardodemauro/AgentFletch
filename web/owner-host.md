# Persistent single-owner host · local design and acceptance

Keep one Linux .NET 10 process serving Angular, HTTP and the existing Pi WebSocket on IPv4 loopback. Keep one private SQLite directory, thread catalog and worker. No new transport, demo lease, default cloud thread or new protocol. The first slice supports existing local agents, checklist and delegation workflows. Cloud histories remain readable but provider dispatch is disabled even with ambient credentials.

## Boundary

Use an explicit hosted command and a one-time initialization of a new empty 0700 directory under a trusted persistent parent. Bind its exclusive owner.lock to the canonical HTTPS origin. Reject wrong modes, missing database, stale or missing configuration and changed origins. Never silently recreate lost state. Do not share with the temporary preview or local installations. Back up and restore the whole directory offline. One host only.

An independently administered same-machine gateway authenticates one owner on every path including upgrades, validates SNI and authority, terminates HTTPS on a dedicated DNS name at 443 and closes existing sockets on revocation. No alternate access, caching, payload logs or URL logs. Reject ambiguous requests, strip client admission and forwarding headers, and inject one secret X-AgentFletch-Admission only after authentication. Forward exact canonical Host and original Origin without synthesis. Use HTTPS to 127.0.0.1 with verified localhost identity. Gateway proof conveys admission only. Pair separately via a private operator channel. Retain secure session, XSRF and WebSocket origin enforcement. On compromise block ingress, stop host and rotate proof before reopening. Sign-out revokes the app session. Use Stop and clear queued work separately because accepted work can finish after disconnect.

## Done for this slice

Publish the normal Angular and .NET artifact. Require negative tests for wrong mode, forwarded claims, wrong proof, Host and Origin, missing pairing and XSRF. Through a disposable TLS gateway exercise a real paired browser with two conversations, streaming, checklist receipts, restart, fresh pairing and sign-out. Preserve local defaults and existing worker, queue and delegation paths. No real external identity or provider exercised.

## Before enabling real inference

Require explicit server-side route grants and separately approved native tools. Keep provider secrets in service-only secret injection. Retain existing run limits (one ordinary call or at most two calls with one granted tool), no fallback and no implicit retries. Add finite durable dispatch allowance shared across threads and restarts, counting continuations and uncertain sends before dispatch. Verify against a mock transport before authorizing a live trial. Confirm actual gateway owner rejection, active socket revocation, trusted backend TLS, storage recovery and service supervision separately before deployment.
