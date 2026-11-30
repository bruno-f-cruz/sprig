---
type: Component
title: Bonsai operators
description: What codegen emits per protocol (info table, endpoint classes and sources, Parse, Request, Publish, call classes), the runtime Reply and Raise, and the guarantees the operators give.
resource: src/comrx/codegen/bonsai.py
tags: [bonsai, sgen, codegen, operators]
timestamp: 2026-11-30T00:00:00Z
---

`scripts/build.py` writes, per protocol, `protocol.yml` and the sgen schema to `generated/<protocol>/`, and the payload types (bonsai.sgen 0.9.0, local dotnet tool) and operators to `examples/bonsai/Extensions/`. Generated C# is C# 5, the language Bonsai compiles Extensions with. Generated operators are thin subclasses of the generic ones in the [runtime](csharp-runtime.md).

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
| `Create<P>Server` | addresses, `Name`, `Timeout`, `HeartbeatPeriod` | Emits one `<P>Server` and completes. A `ResourceSubject` holds it and disposes it when the workflow stops. Announces lifecycle and sends heartbeats itself ([base protocol](../concepts/base-protocol.md)). |
| `Create<P>Client` | addresses, `Name`, `Timeout` | Emits one `<P>Client` and completes. Reports `lost` on lifecycle after 3 missed heartbeats. |
| `Parse` | `Type` (string; dropdown of operations and channels, plus empty) | Input: server or client. Empty: every message as `IMessage`. Operation (server only): claims it, emits `<Op>Call`. Channel: `Event<T>`; a client replays the latest value of retained channels to late subscribers. |
| `Reply` | none | Runtime operator, nested. Two inputs: `<Op>Call` requests, then (last) the server they came from. Runs the inside once per request, concurrently, with the request as its first input and the server as its second; the first output is the reply. |
| `Raise` | | Runtime operator. Inside a `Reply`: sends the input as a declared error. |
| `Request` | `Operation` (`<P>Operation`) | Two inputs: requests, then (last) the client. Emits `Message<TReply>` as replies arrive; requests overlap. `Operation` needed only when several operations take the input type. Error replies raise `RpcException`. |
| `Publish` | `Channel` (`<P>Channel`) | Two inputs: values, then (last) the server or client. Sends each value. |

Also generated: `<P>Info` (manifest JSON, endpoint types, operation and channel table), `<P>MessageNames` (the `Type` dropdown), and one `<Op>Call : RpcCall<TReq, TRep>` per operation, marked `[RpcOperation("op", declared errors...)]`.

`Parse`, `Reply`, `Request` and `Publish` bind to the first server or client they receive and keep it while they run; a different one arriving later is an error. Using a disposed server or client throws `ObjectDisposedException`.

`Reply` has no properties because Bonsai copies nested operators by passing only the inner workflow to their constructor; the operation comes from the input type and each call carries its server.

## Guarantees

| Situation | Result |
|---|---|
| Inside of `Reply` outputs the wrong type | build error |
| `Reply` without both requests and a server | build error |
| Endpoint not connected as the last input of `Reply`, `Request` or `Publish` | build error (says when the inputs are reversed) |
| `Reply` gets a request from a server other than its server input | the caller gets `internal_error`; the `Reply` fails |
| `Parse` input is not this protocol's server or client | build error |
| `Parse`/`Publish` on a channel in the wrong direction; `Parse` of an operation on a client | build error |
| `Parse` with an unknown `Type` | build error listing the valid names |
| `Publish` values are not the channel's payload type | build error |
| `Request` input taken by several operations, `Operation` unset | build error |
| Two `Parse` for one operation on one server | error when the workflow starts |
| A second, different server or client reaches an operator | error |
| Server or client used after it is disposed | `ObjectDisposedException`; a `Reply` answering after its server stopped fails that `Reply` |
| Inside throws | declared error (via `Raise`) or `internal_error`; the `Reply` keeps running |
| Inside completes empty / too slow | `no_reply` / `timeout` |
| Request older than the server's timeout | `expired`, not handled |
| Workflow stops while a request runs | `server_stopped` |
| `Publish(Channel = Lifecycle)` | build error: the server publishes it |
| No `Parse` for an operation | immediate `method_not_found`; logged after start; `handled: false` in `describe` |

`dotnet/BonsaiHost checks` shows each error.
