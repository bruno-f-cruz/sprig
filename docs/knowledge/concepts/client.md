---
type: Component
title: Python client
description: connect() checks the server's describe reply against the protocol; invoke/listen/send return messages; replies are values; client.module builds classes from the manifest; lifecycle, clock offset, keepalive.
resource: src/sprig/client.py
tags: [client, python, typing]
timestamp: 2026-11-30T00:00:00Z
---

`connect("zmq://host[:port]" | "http://host[:port]", protocol=None, timeout=10.0, name=None)` fetches `describe` and refuses another protocol or major version. Without a port, the protocol's spec gives it.

- `invoke(FipProtocol.start, StartRequest(...))` -> `Reply[StartReply]`; error replies and timeouts come back with `reply.error` set; `reply.raise_from_error()` raises `RemoteError` (`.error` = typed declared error) or returns the payload. Only misuse raises (`ParamsError` before sending, unknown operation, closed client).
- `listen(FipProtocol.frames)` -> `Subscription[Event[FrameStats]]`, subscribed at the call; drops duplicate seqs, counts gaps; `.first(predicate, timeout)`.
- `send(FipProtocol.led_power, LedPower(...))`.
- `client.module`: the protocol module built from the manifest (`sprig.load`), for servers whose code you do not have.
- `client.alive`, `client.lifecycle`, `listen(P.lifecycle)` (adds `lost`), `client.clock_offset` (local minus server clock, seconds, an upper bound).

Never queues for an absent server (ZeroMQ `IMMEDIATE`); a request not sent within the timeout is never sent. Sends `_alive` every server heartbeat period.

# Examples
```python
async with await connect("zmq://rig", FipProtocol, name="clabe-1") as fip:   # port from the spec
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    session = reply.raise_from_error().session_id
```
