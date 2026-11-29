---
type: Component
title: Protocol declaration
description: Protocol, Rpc, Channel, rpc(), channel(), Direction, Empty, and the checks run when a protocol class is defined.
resource: src/comrx/protocol.py
tags: [protocol, validation]
timestamp: 2026-11-29T00:00:00Z
---

A protocol subclasses `Protocol` (usually via [BaseProtocol](base-protocol.md)) with `name` and `version` class keywords. Members are annotations:

- `op: Rpc[Request, Reply] = rpc(errors=[ErrType])`
- `ch: Channel[Payload] = channel(direction=Direction.CLIENT_TO_SERVER, retain_last=True)`

`Empty` is the model for operations with no parameters or reply.

## Checks at class definition

- Annotation is `Rpc` or `Channel`.
- Member names are snake_case.
- `describe` is reserved.
- A base member is not redefined.
- Type names are unique across the protocol (otherwise C# would get `module__Name`).

`scripts/demo_checks.py` shows each failure.

## Related
[manifest](manifest.md) · [jsonschema](jsonschema.md)

# Examples
```python
class FipProtocol(BaseProtocol, name="fip", version="0.1.0"):
    start: Rpc[StartRequest, StartReply] = rpc(errors=[AlreadyRunning])
    led_power: Channel[LedPower] = channel(direction=Direction.CLIENT_TO_SERVER)
```
