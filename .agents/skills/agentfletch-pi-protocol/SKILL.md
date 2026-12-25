---
name: agentfletch-pi-protocol
description: Use for AgentFletch Pi wire compatibility, RPC fixtures, session queues, stdio JSONL or WebSocket transport changes.
---

1. Compare the [matrix and pinned sources](../../../docs/pi-protocol.md) for Pi v1.11.0 at `968e93846beaa5c881d32ed95dd8b7be072e323f`. Classify required, optional and unsupported cases. Preserve field types, casing and optional IDs. Return one correlated response per command. Explicitly fail unsupported inputs such as images on text-only hosts. Add no custom types, envelope or internal IDs.
2. Separate prompt acceptance from completion. Apply steer at a safe turn/tool boundary and follow_up serially after steering drains. An agent_end can precede more work. Expect one agent_settled when the episode drains.
3. Acknowledge clear_queue before abort. Clearing pending input and cancelling active work are separate operations. Test intervening arrivals and claims because the pair is not atomic. Reconcile actual state and uncertain tool effects.
4. Drive one codec and dispatcher with matching synthetic fixtures via both transports. Compare structural JSON and event order, normalizing only generated values. Test LF-delimited UTF-8 with protocol-only stdout and fragmented WebSocket text messages. Cover malformed records, duplicate IDs, limits, disconnects, slow readers and unauthorized attachment.

Report fixture, client build, commands, failures and transport coverage. Limit claims to exercised behavior. Record missing client validation explicitly.
