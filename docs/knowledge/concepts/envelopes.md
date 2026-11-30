---
type: Reference
title: Messages
description: The one message header every message shares (kind, name, timestamp, source, id/seq, payload), receive timestamps, replies as values, Python and C# types, and the error codes.
resource: src/sprig/envelope.py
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

The payload type follows from `(kind, name)` through the [spec](spec.md). `name: "Describe"` returns the manifest. `_Alive` is an internal notification (client liveness). Header and error fields are lowercase; payload fields carry the spec's PascalCase names.

Not on the wire: on client replies, `request`, `error`, `declared`.

## Types

| Python | C# |
|---|---|
| `Message[P]` (root) | `IMessage` |
| `Request[P]` | `<Operation>Call : RpcCall<TReq, TRep>` (server side) |
| `Reply[P]` (`request`, `error`, `ok`, `raise_from_error()`) | `Reply<T>` (`Request`, `Error`, `Ok`, `RaiseFromError()`) (client side) |
| `ErrorInfo` (`code`, `message`, `data`, `as_(Model)`) | `ErrorInfo` (`Code`, `Message`, `Data`, `As<T>()`) |
| `Event[P]`, `Notification[P]` | `Event<T>` |
| `parse_message(raw)` | `RawMessage` |

Errors are values on clients: an error reply or a client-side timeout is a reply with `error` set and no payload. `raise_from_error()` / `RaiseFromError` raise `RemoteError` / `RpcException` or return the payload.

## Error codes

`method_not_found`, `invalid_params`, `internal_error`, `timeout`, `no_reply`, `server_stopped` (the server stopped first), or the declared error's type name (e.g. `AlreadyRunning`), whose `data` is the error model.

Framing per transport: [ZeroMQ](../transports/zmq.md), [HTTP](../transports/http.md).

# Examples
```json
{"kind": "event", "name": "Frames", "seq": 1204, "source": "Fip",
 "timestamp": "2026-11-29T10:02:14.510Z", "payload": {"Fps": 29.9, "FramesAcquired": 1204}}
```
