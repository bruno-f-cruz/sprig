---
type: Component
title: Client
description: connect() builds a client at runtime from the server's describe reply; call, subscribe, publish; untyped Records or typed pydantic models.
resource: src/comrx/client.py
tags: [client, python]
timestamp: 2026-11-29T00:00:00Z
---

`connect("zmq://host:port" | "http://host:port", protocol=None)` fetches `describe`, then exposes:

- `client.call.<op>(**kwargs)`
- `client.subscribe.<channel>()` — async iterator; `.first(predicate)` waits for a match
- `client.publish.<channel>(**kwargs)` — client→server channels

Behavior:

- Values are checked against the manifest's JSON Schema before sending.
- Without `protocol=`, results are `Record`s. With it, results are pydantic models, declared errors become their models, and the major version is checked.
- Subscriptions drop duplicate seqs and count gaps.

# Examples
```python
async with await connect("zmq://rig:5555") as fip:
    await fip.call.start(frame_rate_hz=30)
    await fip.subscribe.heartbeat().first(lambda h: h.running)
```
