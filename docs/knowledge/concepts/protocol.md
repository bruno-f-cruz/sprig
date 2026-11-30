---
type: Component
title: Protocol declaration
description: Protocol, Rpc, Channel, rpc(), channel(), Direction, Empty, Bytes; FipProtocol.start is the typed operation object; checks run when a protocol class is defined.
resource: src/comrx/protocol.py
tags: [protocol, validation, typing]
timestamp: 2026-11-30T00:00:00Z
---

A protocol subclasses `Protocol` (usually via [BaseProtocol](base-protocol.md)) with `name` and `version` class keywords. Members are annotations:

- `op: Rpc[Request, Reply] = rpc(errors=[ErrType])`
- `ch: Channel[Payload] = channel(direction=Direction.CLIENT_TO_SERVER, retain_last=True)`

After the class is defined, each member is an `Rpc` or `Channel` object holding its name and model types. `FipProtocol.start` is typed `Rpc[StartRequest, StartReply]` by its annotation, which is what lets the [server](server.md) and [client](client.md) APIs be checked by mypy/pyright.

`Empty` is the model for operations with no parameters or reply. `Bytes` (from `comrx.types`) is binary data: `bytes` in Python, base64 on the wire, `byte[]` in C#.

## Checks at class definition

- Annotation is `Rpc` or `Channel`.
- Member names are snake_case; `describe` is reserved.
- A base member is not redefined.
- Type names are unique across the protocol (otherwise C# would get `module__Name`).
- No plain `bytes` fields (pydantic would write them as UTF-8 text); use `Bytes`.

`scripts/demo_checks.py` shows each failure.

## Related
[manifest](manifest.md) · [jsonschema](jsonschema.md)

# Examples
```python
class FipProtocol(BaseProtocol, name="fip", version="0.2.0"):
    start: Rpc[StartRequest, StartReply] = rpc(errors=[AlreadyRunning])
    state: Channel[AcquisitionState] = channel(retain_last=True)
    led_power: Channel[LedPower] = channel(direction=Direction.CLIENT_TO_SERVER)
```
