---
type: Component
title: ZeroMQ transport
description: ROUTER/DEALER for requests and notifications, XPUB/SUB for events with retained-value replay; Windows event-loop caveat.
resource: src/comrx/transports/zmq.py
tags: [zmq, transport]
timestamp: 2026-11-30T00:00:00Z
---

- Requests and notifications: client DEALER -> server ROUTER, one JSON frame (the full [message](../concepts/envelopes.md)).
- Events: server XPUB -> client SUB, frames `[name, json]`. The Python client subscribes per channel; the C# client subscribes to all.
- `XPUB_VERBOSE` re-sends the retained value when a client subscribes.
- Slow joiner: a subscriber can miss events sent right after it connects; demos wait briefly after subscribing.

## Windows

pyzmq's asyncio needs the selector event loop (set in `scripts/servers.py`). That loop cannot spawn subprocesses, so the Bonsai host is started with Popen and a reader thread.

C# counterpart: [runtime](../codegen/csharp-runtime.md) over NetMQ.
