---
type: Reference
title: Messages
description: The one message header every message shares (kind, name, timestamp, source, id/seq, payload), its Python and C# types, and the error codes.
resource: src/comrx/envelope.py
tags: [wire, envelope, errors, message]
timestamp: 2026-11-30T00:00:00Z
---

# Schema

| Field | On | Meaning |
|---|---|---|
| `kind` | all | `request`, `reply`, `error`, `event`, `notification` |
| `name` | all | operation (request, reply, error) or channel (event, notification); ZeroMQ topic frame |
| `timestamp` | all | sender's UTC clock, ISO 8601 |
| `source` | all | server or client name |
| `id` | request, reply, error | correlation id |
| `seq` | event, notification | per-channel counter |
| `payload` | all | the model; for `error`: `{code, message, data}` |

The payload type follows from `(kind, name)` through the [manifest](manifest.md); messages carry no type field. `name: "describe"` returns the manifest.

## Types

| Python | C# |
|---|---|
| `Message[P]` (root) | `IMessage` |
| `Request[P]` | `<Operation>Call : RpcCall<TReq, TRep>` (server side) |
| `Reply[P]` | `Message<TRep>` (client side) |
| `ErrorReply` (payload `ErrorInfo`) | `RpcException` (client side) |
| `Event[P]`, `Notification[P]` | `Event<T>` |
| `parse_message(raw)` | `RawMessage` (before `Parse`) |

## Error codes

`method_not_found`, `invalid_params`, `internal_error`, `timeout`, `no_reply`, `expired` (older than the server's timeout), `server_stopped` (the server stopped first), or the declared error's type name (e.g. `AlreadyRunning`), whose `data` is the error model.

Framing per transport: [ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md).

# Examples
```json
{"kind": "event", "name": "frames", "seq": 1204, "source": "fip",
 "timestamp": "2026-11-29T10:02:14.510Z", "payload": {"fps": 29.9, "frames_acquired": 1204}}
```
