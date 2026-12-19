---
type: Component
title: Python client
description: connect() over zmq:// or http:// checks the server's describe reply against the protocol; invoke/listen/send return messages; replies are values; client.module builds classes from the manifest; lifecycle, keepalive, event-stream reconnect.
resource: src/sprig/client.py
tags: [client, python, typing]
timestamp: 2026-12-19T00:00:00Z
---

`connect("zmq://host[:port]" | "http://host[:port]", protocol=None, timeout=10.0, name=None)` fetches `describe` and refuses another protocol or major version. Without a port, the protocol's spec gives it; with none there, `connect` raises (no default ports). A server that does not answer `describe` within the timeout makes `connect` raise `TimeoutError`, on both transports.

- `invoke(FipProtocol.start, StartRequest(...))` -> `Reply[StartReply]`; error replies and timeouts come back with `reply.error` set (over HTTP too: a server that does not answer in time, or cannot be reached, gives `timeout` at the deadline, as over ZeroMQ and in the C# client); `reply.raise_from_error()` raises `RemoteError` (`.error` = typed declared error) or returns the payload. Only misuse raises (`ParamsError` before sending, unknown operation, closed client).
- `listen(FipProtocol.frames)` -> `Subscription[Event[FrameStats]]`, subscribed at the call; drops re-sent retained values (same `seq` and `timestamp`), delivers an event with a lower `seq` as new (a restarted server), counts gaps; `.first(predicate, timeout)`.
- `send(FipProtocol.led_power, LedPower(...))`.
- `client.module`: the protocol module built from the manifest (`sprig.load`), for servers whose code you do not have.
- `client.alive`, `client.lifecycle`, `listen(P.lifecycle)` (adds `lost`).

Never queues for an absent server (ZeroMQ `IMMEDIATE`); a request not sent within the timeout is never sent. Sends `_Alive` every server heartbeat period.

Over HTTP the client keeps one SSE stream per channel and reopens it after 1 s when it ends or fails, logging only the first failure of an outage. On `lost` it replaces its connections (`reconnect()`), because a dead peer can leave a stream open without data; requests already in flight finish on the old connection. ZeroMQ reconnects by itself, and `reconnect()` does nothing there. The .NET client does the same (`HttpClientTransport`).

# Examples
```python
async with await connect("zmq://rig", FipProtocol, name="clabe-1") as fip:  # port from the spec
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    session = reply.raise_from_error().session_id

fip = await connect("http://rig:6557", FipProtocol)  # the same API over HTTP
```
