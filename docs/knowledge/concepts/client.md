---
type: Component
title: Python client
description: connect() builds a client from the server's describe reply. Typed API (invoke, listen, send) returns messages; dynamic API (call, subscribe, publish) returns payloads.
resource: src/comrx/client.py
tags: [client, python, typing]
timestamp: 2026-11-30T00:00:00Z
---

`connect("zmq://host:port" | "http://host:port", protocol=None, timeout=10.0, name=None)` fetches `describe`. `name` is the `source` of its messages.

Typed, with the protocol class's members:

- `invoke(FipProtocol.start, StartRequest(...))` -> `Reply[StartReply]`
- `listen(FipProtocol.frames)` -> `Subscription[Event[FrameStats]]`
- `send(FipProtocol.led_power, LedPower(...))`

Dynamic, without the protocol package:

- `client.call.<op>(**kwargs)`, `client.subscribe.<channel>()`, `client.publish.<channel>(**kwargs)`
- results are `Record`s, or models when `connect(url, protocol=...)` was given

Behavior:

- Values are checked against the manifest's JSON Schema before sending (`ParamsError`).
- Error replies raise `RemoteError(code, message, data)`; `.error` is the declared error's model when the client knows it.
- A typed call with an operation or channel the server does not have raises `TypeError`.
- Subscriptions drop duplicate seqs and count gaps; `.first(predicate, timeout)` waits for a match.

# Examples
```python
async with await connect("zmq://rig:6555", FipProtocol, name="clabe-1") as fip:
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    state = await fip.listen(FipProtocol.state).first(lambda s: s.payload.running)
```
