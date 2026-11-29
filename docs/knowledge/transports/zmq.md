---
type: Component
title: ZeroMQ transport
description: ROUTER/DEALER for RPC and notifications, XPUB/SUB for events with retained-value replay; Windows event-loop caveat.
resource: src/comrx/transports/zmq.py
tags: [zmq, transport]
timestamp: 2026-11-29T00:00:00Z
---

- RPC and client→server notifications: client DEALER → server ROUTER.
- Events: server XPUB → client SUB, frames `[channel, json]`.
- `XPUB_VERBOSE` re-sends the retained value when a client subscribes.
- Slow-joiner: a subscriber can miss messages sent right after connecting; `demo_bridge.py` sleeps 100 ms. See [known gaps](../workflows/known-gaps.md).

## Windows

pyzmq's asyncio needs the selector event loop (set in `scripts/servers.py`). That loop cannot spawn subprocesses, so the C# host is started with Popen and a reader thread.

C# counterpart: [runtime](../codegen/csharp-runtime.md) over NetMQ.
