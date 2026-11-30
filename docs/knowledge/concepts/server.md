---
type: Component
title: Python server
description: Transport-independent Server - typed handle(op) registration, dispatch with exactly one response, publish with seq and retained values, receive() for client-to-server channels, RpcFault.
resource: src/comrx/server.py
tags: [server, runtime, python]
timestamp: 2026-11-30T00:00:00Z
---

`Server(ProtocolClass, name=None, timeout=10.0)`; `name` is the `source` of its messages (default: protocol name).

- **handle(op)**: decorator; the handler takes `Request[TReq]` and returns `TRep` (sync or async). Checked against the operation's types by mypy/pyright; an operation of another protocol is refused.
- **dispatch(raw)**: validates, calls the handler, returns one reply or error message. `RpcFault(model)` returns a declared error; an undeclared one or any other exception becomes `internal_error`; a handler slower than `timeout` becomes `timeout`.
- **publish(channel, payload)**: assigns `seq`, stores the value when `retain_last`.
- **receive(channel)**: async iterator of `Notification[P]` for client-to-server channels.
- **start(*transports)**: refuses to start without a handler for every operation.

`describe` marks each operation `handled`. Transports ([ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md)) wrap one Server; one Server can sit behind both. Wiring example: `scripts/servers.py`.

C# equivalent: [runtime](../codegen/csharp-runtime.md).
