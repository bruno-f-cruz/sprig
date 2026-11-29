---
type: Component
title: Server
description: Transport-independent Server - handlers, dispatch, publish with seq and retained values, receive() for client-to-server channels, RpcFault.
resource: src/comrx/server.py
tags: [server, runtime]
timestamp: 2026-11-29T00:00:00Z
---

`Server(ProtocolClass)` takes one handler per operation and provides:

- **dispatch**: validates params, calls the handler, maps exceptions to [error codes](envelopes.md).
- **publish**: assigns `seq`, stamps time, stores the value when `retain_last`.
- **receive(channel)**: client→server messages.
- **RpcFault**: raised by a handler to return a declared error.

Transports ([ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md)) wrap a Server; one Server can sit behind both. Wiring example: `scripts/servers.py`.

C# equivalent: [runtime](../codegen/csharp-runtime.md).
