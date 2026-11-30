---
type: Component
title: C# runtime and Bonsai host
description: dotnet/ComRx (net472 + net8.0, packed as the ComRx NuGet package) - message types, RpcServer with claims and a pending table, RpcClient, endpoint registry, operator bases - and the BonsaiHost that runs and exports the example workflows.
resource: dotnet/ComRx/
tags: [csharp, netmq, bonsai, nuget]
timestamp: 2026-11-30T00:00:00Z
---

`dotnet/ComRx` targets net472 and net8.0 (Bonsai.Core 2.9.1, NetMQ 4.0.1.12, Newtonsoft.Json) and packs to `dotnet/artifacts/ComRx.<version>.nupkg`.

| File | Contents |
|---|---|
| `Messages.cs` | `IMessage`, `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `RpcFault`, `RpcException`, `Heartbeat` |
| `RpcServer.cs` | ROUTER + XPUB. `Claim(op)` (one per operation), pending table with per-request timeout (zero waits forever), first response wins, retained events, `describe` with `handled` |
| `RpcClient.cs` | DEALER + SUB. `Request(op, payload)` with timeout, `Publish(channel, payload)` |
| `Endpoints.cs` | name registry for servers and clients; names must be unique |
| `Operators.cs` | `ParseBuilder`, `ReplyBuilder` (a `WorkflowExpressionBuilder`), `RequestBuilder`, `PublishBuilder`, `Raise` |

JSON is read with date parsing off, so timestamps and date-like strings stay text. `byte[]` is base64.

## Bonsai specifics

- `Reply` and `Publish` attach when their named server or client registers: Bonsai connects a shared source only after every branch has subscribed.
- Bonsai clones nested operators before running a workflow and keeps only `Name` and `Description`. `ReplyBuilder`'s clone constructor finds the original `Reply` through the inner operators both share and copies `Operation`, `Server`, `MaxConcurrency` and `RaiseErrors`.
- .NET Framework's `XmlSerializer` cannot read `TimeSpan`; generated sources serialize `Timeout` through a string `TimeoutXml` property, as Bonsai's own operators do.
- Extensions compile as C# 5 against the `PackageReference`s in `Extensions.csproj` next to the workflow.

## BonsaiHost

`dotnet/BonsaiHost` builds `ExpressionBuilderGraph`s from the generated operators and `examples/bonsai/Extensions`, and runs them with `ToInspectableGraph().BuildObservable()`, the editor's path. Modes: `serve`, `call-behavior`, `checks`, `export <dir>` (writes the `.bonsai` files, then reloads and builds them).
