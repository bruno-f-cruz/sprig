---
type: Component
title: C# runtime and Bonsai host
description: dotnet/ComRx (net472 + net8.0) - message types, RpcServer with claims and a pending table, RpcClient, endpoint registry, operator bases - and the BonsaiHost that runs example workflows with Bonsai's compiler.
resource: dotnet/ComRx/
tags: [csharp, netmq, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

`dotnet/ComRx` targets net472 and net8.0 (Bonsai.Core 2.9.1, NetMQ 4.0.1.12, Newtonsoft.Json).

| File | Contents |
|---|---|
| `Messages.cs` | `IMessage`, `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `RpcFault`, `RpcException`, `Heartbeat` |
| `RpcServer.cs` | ROUTER + XPUB. `Claim(op)` (one per operation), pending table with per-request timeout, first response wins, retained events, `describe` with `handled` |
| `RpcClient.cs` | DEALER + SUB. `Request(op, payload)` with timeout, `Publish(channel, payload)` |
| `Endpoints.cs` | name registry for servers and clients; names must be unique |
| `Operators.cs` | `ParseBuilder`, `ReplyBuilder` (a `WorkflowExpressionBuilder`), `RequestBuilder`, `PublishBuilder`, `Raise` |

JSON is read with date parsing off, so timestamps and date-like strings stay text. `byte[]` is base64.

`Reply` and `Publish` attach when their named server or client registers: Bonsai connects a shared source only after every branch has subscribed.

## BonsaiHost

`dotnet/BonsaiHost` builds `ExpressionBuilderGraph`s from the generated operators and runs them with `BuildObservable()`, the editor's compile path. Modes: `serve <rpc> <events>` (FIP server), `call-behavior <rpc> <events>` (client driving the behavior server), `checks` (broken workflows). Used by `demo_bonsai.py` and `demo_bridge.py`.
