---
type: Component
title: BaseProtocol
description: Channels inherited by every protocol - heartbeat (retain_last) and log - with their payload models.
resource: src/comrx/base.py
tags: [protocol, heartbeat, log]
timestamp: 2026-11-29T00:00:00Z
---

# Schema

| Channel | Payload | Notes |
|---|---|---|
| `heartbeat` | `Heartbeat{status: HeartbeatStatus, running: bool}` | `retain_last=True`; ~1 Hz. Late subscribers get the last value. |
| `log` | `LogEntry{level: LogLevel, message: str}` | Levels 10 to 50 (DEBUG to CRITICAL). |

`HeartbeatStatus`: OK 0, WARNING 1, ERROR 2, CRITICAL 3.

These types are regenerated in each protocol's C# namespace (see [known gaps](../workflows/known-gaps.md)).
