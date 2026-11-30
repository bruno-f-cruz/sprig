---
type: Component
title: Bonsai operators
description: What codegen emits per protocol (info table, selector enums, call classes, server/client sources, Parse, Reply, Request, Publish) and the guarantees the operators give.
resource: src/comrx/codegen/bonsai.py
tags: [bonsai, sgen, codegen, operators]
timestamp: 2026-11-30T00:00:00Z
---

`scripts/build.py` writes, per protocol, `protocol.yml` and the sgen schema to `generated/<protocol>/`, and the payload types (bonsai.sgen 0.9.0, local dotnet tool) and operators to `examples/bonsai/Extensions/`. Generated C# is C# 5, the language Bonsai compiles Extensions with. Generated operators are thin subclasses of the generic ones in the [runtime](csharp-runtime.md); each adds one enum property.

# Schema

| Operator | Property | Does |
|---|---|---|
| `Create<P>Server` | addresses, `Name`, `Timeout` | Serves; emits every request and notification as `IMessage`. Shared between branches. |
| `Create<P>Client` | addresses, `Name`, `Timeout` | Connects; emits every event as `IMessage`. |
| `Parse` | `Type` (`<P>Message`) | Keeps one request or channel and types it: `<Op>Call` or `Event<T>`. |
| `Reply` | `Operation` (`<P>Operation`), `Server`, `MaxConcurrency`, `RaiseErrors` | Nested. Runs the inside once per request; the first output is the reply. `Operation` is inferred from a parsed `<Op>Call` input. |
| `Raise` | | Runtime operator. Inside a `Reply`: sends the input as a declared error. |
| `Request` | `Operation`, `Client` | Sends each input; emits `Message<TReply>`. `Operation` needed only when several operations take the input type. Error replies raise `RpcException`. |
| `Publish` | `Channel` (`<P>Channel`), `Connection` | Sends each input on the channel. |

Also generated: `<P>Info` (manifest JSON and the operation/channel type table) and one `<Op>Call : RpcCall<TReq, TRep>` per operation, marked `[RpcOperation("op")]`.

## Guarantees

| Situation | Result |
|---|---|
| Inside of `Reply` outputs the wrong type | build error |
| `Reply` on raw messages without `Operation` | build error |
| `Publish` input is not the channel's payload type | build error |
| `Request` input taken by several operations, `Operation` unset | build error |
| Two `Reply` for one operation | error when the workflow starts |
| Inside throws | declared error (via `Raise`) or `internal_error` |
| Inside completes empty / too slow | `no_reply` / `timeout` |
| No `Reply` for an operation | immediate `method_not_found`; logged after start; `handled: false` in `describe` |

`dotnet/BonsaiHost checks` shows each error.
