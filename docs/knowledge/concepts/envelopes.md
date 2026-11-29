---
type: Reference
title: Wire envelopes
description: JSON shapes for requests, replies, events and notifications, and the error code vocabulary. Same on every transport.
resource: src/comrx/envelope.py
tags: [wire, envelope, errors]
timestamp: 2026-11-29T00:00:00Z
---

# Schema

| Message | Shape |
|---|---|
| `RpcRequest` | `{id, method, params}` |
| `RpcReply` | `{id, result}` or `{id, error: {code, message, data}}` |
| `Event` (server→client) | `{channel, seq, timestamp, payload}` |
| `Notification` (client→server) | `{notify: channel, payload}`, no reply |

`method: "describe"` returns the [manifest](manifest.md).

## Error codes

`method_not_found`, `invalid_params`, `internal_error`, or the declared error's type name (e.g. `AlreadyRunning`), whose `data` is the error model.

## Sequence numbers

Events carry a `seq`. Subscriptions drop duplicate seqs and count gaps.

Framing per transport: [ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md).
