---
type: Component
title: ZeroMQ transport
description: ROUTER/DEALER for requests and notifications, XPUB/SUB for events with retained-value replay, IMMEDIATE clients, flush on stop, default ports from the spec, any asyncio event loop, Bonsai addresses.
resource: src/sprig/transports/zmq.py
tags: [zmq, transport]
timestamp: 2026-12-18T00:00:00Z
---

- Requests and notifications: client DEALER -> server ROUTER, one JSON frame (the full [message](../concepts/envelopes.md)).
- Events: server XPUB -> client SUB, frames `[name, json]`. The Python client subscribes per channel at `listen()`; the C# client subscribes to all and keeps the latest retained values for late subscribers.
- `XPUB_VERBOSE` re-sends the retained value when a client subscribes.
- Clients set `IMMEDIATE` (NetMQ `DelayAttachOnConnect`): nothing is queued for a server that is not connected. The other side of it: when the server disconnects, the client drops replies it received but has not read yet.
- Servers have zero linger while running. Stopping sends `server_stopped` and `Lifecycle` stopping, then keeps the sockets open for the 500 ms flush window (a grace period, so clients read the farewell before the disconnect), then closes with a 500 ms linger. A client stalled for longer than the window can still lose the reply and see `timeout`.
- Python servers take `tcp://` endpoints, taking a missing port from the spec's `endpoints` (`tcp://*` becomes `tcp://*:<rpc>`); with no spec port, a `ValueError` names the address. Clients take `zmq://host[:port]`.
- A server with several transports answers Describe with the `bound` entries of the transport the request came in on, so each client learns its own events address.

## Event loops

The sockets work on any asyncio loop. On Windows' default Proactor loop, pyzmq falls back to tornado's selector thread (`tornado` is a dependency); `sprig.run(main)` uses a selector loop on Windows, which pyzmq uses natively. Tests run on the default loop.

## Bonsai addresses

Generated Create nodes take addresses, parsed by `Bonsai.Sprig.Transports`: servers a comma-separated list of `zmq://bind[:rpc][?events=port]`, clients `zmq://host[:rpc]`. Missing ports come from the spec; a client takes the events address from the server's Describe reply.

C# counterpart: [runtime](../codegen/csharp-runtime.md), with NetMQ in `Sprig.ZeroMQ`.
