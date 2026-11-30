---
type: Component
title: BaseProtocol
description: The heartbeat and lifecycle channels every protocol inherits, and what servers and clients (Python and Bonsai) do with them without user code - heartbeat re-sending, started/stopping announcements, lost detection, expiry, server_stopped.
resource: src/sprig/base.py
tags: [protocol, heartbeat, lifecycle]
timestamp: 2026-11-30T00:00:00Z
---

# Schema

| Channel | Payload | Notes |
|---|---|---|
| `heartbeat` | `Heartbeat{code: HeartbeatCode, message: str}` | Retained. The server re-sends the latest status every heartbeat period. |
| `lifecycle` | `Lifecycle{state: started \| stopping \| lost, instance: str, heartbeat_period_s: float}` | Retained. Published by the server itself; user code cannot publish it. |

`HeartbeatCode`: OK 0, WARNING 1, ERROR 2, CRITICAL 3. `instance` is unique per server run: a new value means the server restarted.

## Done for the user

| Who | What |
|---|---|
| Server (Python `Server`, Bonsai `Create<P>Server`) | Publishes `started` when it starts and `stopping` when it stops; re-sends the heartbeat status every `heartbeat_period` / `HeartbeatPeriod` (1 s default). Publishing on `heartbeat` sets that status. |
| Server | Refuses requests older than its timeout with `expired` (they were queued while it was unreachable; the caller gave up). Needs clocks within a fraction of the timeout. |
| Server | On stop, answers every request still running with `server_stopped`, then flushes before closing. |
| Client (Python `connect`, Bonsai `Create<P>Client`) | Never queues messages for a server that is not connected (ZeroMQ `immediate`), and never sends a request whose caller already gave up. |
| Client | Reports `lost` on `lifecycle` after 3 heartbeat periods without a heartbeat (not after `stopping`); reports the server's lifecycle again when heartbeats from the same instance resume. Python: `client.alive`, `client.lifecycle`. Bonsai: `Parse(Type = Lifecycle)`; C# `RpcClient.IsAlive`. |

A `lost` event's `source` is the client that reported it.

Running state is not part of the base; each protocol declares its own (the examples use a retained `state` channel).

In C#, `Heartbeat`, `HeartbeatCode`, `Lifecycle` and `LifecycleState` live in the `Sprig` runtime; [codegen](../codegen/bonsai-operators.md) leaves them out of the sgen schema.
