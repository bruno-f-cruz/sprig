---
type: Component
title: ZeroMQ transport
description: ROUTER/DEALER for requests and notifications, XPUB/SUB for events with retained-value replay, IMMEDIATE clients, flush on stop, default ports from the spec; Windows event-loop caveat.
resource: src/comrx/transports/zmq.py
tags: [zmq, transport]
timestamp: 2026-11-30T00:00:00Z
---

- Requests and notifications: client DEALER -> server ROUTER, one JSON frame (the full [message](../concepts/envelopes.md)).
- Events: server XPUB -> client SUB, frames `[name, json]`. The Python client subscribes per channel at `listen()`; the C# client subscribes to all and keeps the latest retained values for late subscribers.
- `XPUB_VERBOSE` re-sends the retained value when a client subscribes.
- Clients set `IMMEDIATE` (NetMQ `DelayAttachOnConnect`): nothing is queued for a server that is not connected.
- Servers have zero linger while running; stopping sends `server_stopped` and `lifecycle` stopping, then closes with a 500 ms flush.
- Addresses default to `tcp://*:<rpc>` / `tcp://*:<events>` from the spec's `endpoints`.

## Windows

pyzmq's asyncio needs the selector event loop (`examples/behavior/task.py`, `tests/conftest.py`). That loop cannot spawn subprocesses, so the interop host is started with Popen and a reader thread.

C# counterpart: [runtime](../codegen/csharp-runtime.md) over NetMQ.
