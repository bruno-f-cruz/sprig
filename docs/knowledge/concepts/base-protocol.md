---
type: Component
title: BaseProtocol
description: The heartbeat channel every protocol inherits (retained; a health code and free text). Shipped once in the C# runtime.
resource: src/comrx/base.py
tags: [protocol, heartbeat]
timestamp: 2026-11-30T00:00:00Z
---

# Schema

| Channel | Payload | Notes |
|---|---|---|
| `heartbeat` | `Heartbeat{code: HeartbeatCode, message: str}` | `retain_last=True`; late subscribers get the last value. |

`HeartbeatCode`: OK 0, WARNING 1, ERROR 2, CRITICAL 3.

Running state is not part of the base; each protocol declares its own (the examples use a retained `state` channel).

In C#, `Heartbeat` and `HeartbeatCode` live in the `ComRx` runtime; [codegen](../codegen/bonsai-operators.md) leaves them out of the sgen schema and refers to `ComRx.Heartbeat`.
