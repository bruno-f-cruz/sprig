---
type: Component
title: Python server
description: Transport-independent Server - typed handle(op), dispatch with exactly one response, publish with seq and retained values, receive() for client-to-server channels, lifecycle and heartbeat, expiry, server_stopped, internal client table, recorder taps.
resource: src/sprig/server.py
tags: [server, runtime, python]
timestamp: 2026-11-30T00:00:00Z
---

`Server(ProtocolClass, name=None, timeout=10.0, heartbeat_period=1.0)`; `name` is the `source` of its messages (default: protocol name).

- **handle(op, sequential=False)**: decorator; the handler takes `Request[TReq]` and returns `TRep` (sync or async). An operation of another protocol is refused. `sequential` runs the operation's requests one at a time (an `asyncio.Lock` per operation): the timeout covers the queue wait plus the handler, a request timed out while queued never runs, and a timed-out handler is cancelled (in both modes), which releases the lock for the next.
- **dispatch(raw)**: validates, calls the handler, returns one reply or error message. `RpcFault(model)` returns a declared error; others become `internal_error`; a slow handler `timeout`; an operation without a handler `method_not_found` (allowed; `describe` says `handled: false`).
- **publish(channel, payload)**: assigns `seq`, stores retained values; publishing `Heartbeat` sets the status re-sent every period; `lifecycle` is refused.
- **receive(channel)**: async iterator of `Notification[P]` for client-to-server channels.
- **start(*transports)** / **stop()**: announce `Lifecycle` started/stopping; stop is server-wide: it answers running requests with `server_stopped`, keeps every transport open for the 500 ms flush (requests that arrive then also get `server_stopped`), then closes them together.
- **clients**: `{name: ClientInfo(name, last_seen, alive)}`, alive = heard within 3 heartbeat periods. Internal: not published.

Transports default to the spec's ports: `ZmqServerTransport()`, `HttpServerTransport()` ([ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md)); one Server can sit behind both. Example: `examples/behavior/task.py`.

C# equivalent: [runtime](../codegen/csharp-runtime.md).
