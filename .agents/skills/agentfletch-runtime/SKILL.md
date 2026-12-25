---
name: agentfletch-runtime
description: Use when changing or testing AgentFletch runs, streaming, typed tools, middleware, cancellation, thread leases or persistence.
---

Trace the public [runner](../../../src/AgentFletch/AgentRunner.cs) against the [store contract](../../../docs/in-memory-store.md) and [v1 design](../../../docs/architecture.md). Distinguish planned behavior from implemented paths.

1. Keep RunAsync on the StreamAsync loop. Accept input, acquire the per-thread lease and start the run atomically. Check revision and owner on writes. Rejections leave the snapshot unchanged.
2. Preserve ordered [typed blocks](../../../src/AgentFletch/AgentMessage.cs) and complete call/result pairs. Validate complete arguments again after rewrites. Correlate rejection by call ID with zero invocations. Record executing state before external effects, then commit result and transcript together. Keep I/O outside transactions.
3. Bound rounds, calls, time, context, accumulated output and buffers. Test overflow and slow readers. Exclude secrets, raw provider metadata and hidden reasoning from history, events and logs.
4. Cancellation, timeout or early disposal requests shutdown. Hold the lease until settlement or safe quarantine. Use a usable token to commit terminal state and release together before reporting completion once. Mark uncertain execution interrupted and never replay it automatically.

Use a fake client and gated tool. Show invocation counts, event order and snapshots during cancellation, competing starts, stale writes and recovery. Check another thread can progress independently.
