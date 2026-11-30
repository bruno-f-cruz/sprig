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
| `Messages.cs` | `IMessage`, `IEndpoint`, `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `RpcOperationAttribute` (name and declared errors), `RpcFault`, `RpcException`, `Heartbeat`, `Lifecycle` |
| `RpcServer.cs` | Abstract; generated `<P>Server` derives from it. ROUTER + XPUB. `Claim(op)` (one per operation), pending table with per-request timeout (zero waits forever), first response wins, retained events, `describe` with `handled`. Idempotent `Dispose`; use afterwards throws `ObjectDisposedException`. Poller on a background thread. |
| `RpcClient.cs` | Abstract; generated `<P>Client` derives from it. DEALER + SUB. Concurrent `Request(op, payload)` with timeout, `Publish(channel, payload)`, `Events(channel)` replaying the latest retained value. Throws `ObjectDisposedException` after `Dispose`. Poller on a background thread. |
| `Operators.cs` | `ProtocolInfo`, `MessageNameConverter`, `ParseBuilder`, `Reply` (a `WorkflowExpressionBuilder`), `RequestBuilder` and `PublishBuilder` (two inputs), `Raise` |

JSON is read with date parsing off, so timestamps and date-like strings stay text. `byte[]` is base64.

## Bonsai specifics

- Bonsai connects a node with several outputs only after all of them subscribe. `Request` and `Publish` subscribe to both inputs at once, so the endpoint and the values can come from the same `SubscribeSubject`.
- An error raised while handling a message tears the workflow down on the endpoint's own NetMQ poller thread; `Dispose` then finishes on another thread, since the poller cannot wait for itself. Server sockets have zero linger, so ports are free as soon as the server stops.
- `ResourceSubject` is an AsyncSubject: it emits once its source completes. The `Create` sources emit the endpoint and complete; the subject disposes it when the workflow stops.
- Bonsai copies nested operators with `Activator.CreateInstance(type, workflow)` and keeps only `Name`, `Description` and `InstanceNumber`, so `Reply` has no settings.
- .NET Framework's `XmlSerializer` cannot read `TimeSpan`; generated sources serialize `Timeout` through a string `TimeoutXml` property, as Bonsai's own operators do.
- Extensions compile as C# 5 against the `PackageReference`s in `Extensions.csproj` next to the workflow.

## BonsaiHost

`dotnet/BonsaiHost` builds `ExpressionBuilderGraph`s from the generated operators and `examples/bonsai/Extensions`, and runs them with `ToInspectableGraph().BuildObservable()`, the editor's path. Modes: `serve`, `call-behavior`, `checks`, `export <dir>` (writes the `.bonsai` files, then reloads and builds them).
