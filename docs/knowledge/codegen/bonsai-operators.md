---
type: Component
title: Bonsai operators
description: The per-protocol generated operators and the runtime ones (Reply, Raise, RaiseFromError, Record), input order, and the guarantees they give at build and at run time.
resource: dotnet/src/Bonsai.Sprig/Operators.cs
tags: [bonsai, operators, codegen]
timestamp: 2026-11-30T00:00:00Z
---

```text
CreateFipProtocolServer -> ResourceSubject (Fip)
SubscribeSubject (Fip) -> Parse (Type = Start) -> Reply { ... -> StartReply }
SubscribeSubject (Fip) ---------------------------^
SubscribeSubject (Fip) -> Parse (Type = LedPower) -> SetLed -> Publish (Channel = Heartbeat)
SubscribeSubject (Fip) ---------------------------------------^
```

# Schema

| Operator | Property | Does |
|---|---|---|
| `Create<P>Server` | addresses (spec ports), `Name`, `Timeout`, `HeartbeatPeriod` | Emits one `<P>Server` and completes; keep it in a `ResourceSubject`, which disposes it when the workflow stops. Lifecycle, heartbeat, schema checks, expiry, client table built in. |
| `Create<P>Client` | addresses, `Name`, `Timeout` | Emits one `<P>Client`; checks protocol and major version on connect; reports `lost`; counts dropped events. |
| `Parse` | `Type` (dropdown; empty = every message) | Input: server or client. Operation (server only): claims it, emits `<Op>Call`. Channel: `Event<T>`. |
| `Reply` | none | Runtime, nested. Inputs: requests, then the server. Runs the inside per request, concurrently; first output is the reply. |
| `Raise` | | Inside a `Reply`: sends the input as a declared error. |
| `Request` | `Operation` (only when ambiguous) | Inputs: requests, then the client. Emits `Reply<TReply>` as replies arrive; errors are values (`Reply.Error`). |
| `RaiseFromError` | | After `Request`: emits the payload, or throws `RpcException` on an error reply. |
| `Publish` | `Channel` | Inputs: values, then the server or client. |
| `Record` | `Path`, `Folder`, `Append` | Sink after a server or client: writes a [recording](../concepts/recording.md). |

The server or client is always the last input. `Parse`, `Reply`, `Request` and `Publish` bind to the first endpoint they receive; a different one later is an error. `Reply` has no properties because Bonsai copies nested operators keeping only the inner workflow.

## Guarantees

| Situation | Result |
|---|---|
| Inside of `Reply` outputs the wrong type; `Reply` without requests and server | build error |
| `Parse` input is not this protocol's server or client; unknown `Type`; channel in the wrong direction | build error |
| `Publish` payload type or direction wrong; `Publish(Lifecycle)`; inputs reversed | build error |
| `Request` input taken by several operations, `Operation` unset | build error |
| Two `Parse` for one operation on one server; a second endpoint reaching an operator | error when started |
| Request violates the spec's schema | `invalid_params` with each problem's path; invalid notifications dropped |
| Inside throws / completes empty / too slow | declared error or `internal_error` / `no_reply` / `timeout` |
| Request older than the timeout; workflow stops while it runs | `expired`; `server_stopped` |
| No `Parse` for an operation | `method_not_found`; `handled: false` in `describe` |
| Client connects to another protocol or major version | the client faults; its streams and requests fail with both versions named |

`dotnet/tests/Sprig.Tests` asserts each.
