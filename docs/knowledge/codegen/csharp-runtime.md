---
type: Component
title: C# runtime
description: The ComRx package (messages, RpcServer, RpcClient, SchemaValidator, Recorder; no Bonsai dependency) and Bonsai.ComRx (operators), their behaviors, and the Bonsai specifics behind them.
resource: dotnet/src/
tags: [csharp, netmq, bonsai, nuget]
timestamp: 2026-11-30T00:00:00Z
---

`dotnet/src/ComRx` and `dotnet/src/Bonsai.ComRx` target net472 and net8.0. ComRx uses NetMQ 4.0.1.12, Newtonsoft.Json and the Rx Bonsai.Core 2.9 uses (Rx-Linq 2.2.5 on net472, System.Reactive 6.0.1 on net8.0).

| File | Contents |
|---|---|
| `ComRx/Messages.cs` | `IMessage` (`ReceivedAt`), `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `Reply<T>`, `ErrorInfo`, `Exchange`, `RpcFault`, `RpcException`, `Empty`, `Heartbeat`, `Lifecycle`, `ClientInfo`, `ManagedChannels` |
| `ComRx/Protocol.cs` | `ProtocolInfo` (manifest JSON, spec YAML, endpoint types, operation/channel table) |
| `ComRx/RpcServer.cs` | ROUTER + XPUB; `Claim`, pending table, schema checks, expiry, lifecycle, heartbeat status, `Clients`, farewell on dispose (`server_stopped`, stopping, flush) |
| `ComRx/RpcClient.cs` | DEALER + SUB; `Send` (exactly one `Exchange`, errors as values), `Request`, `Publish`, `Events`; backlog that never sends a request whose caller gave up; describe check (`Fault`); `lost`; `Dropped(channel)`; `ClockOffset`; `_alive` keepalive |
| `ComRx/SchemaValidator.cs` | validation for the spec's JSON Schema subset |
| `ComRx/Recorder.cs` | the recording layout |
| `Bonsai.ComRx/Operators.cs` | `ParseBuilder`, `Reply`, `RequestBuilder`, `PublishBuilder`, `Raise`, `RaiseFromError`, `Record`, `MessageNameConverter` |

JSON is read with date parsing off; `byte[]` is base64.

## Bonsai specifics

- Bonsai connects a node with several outputs only after all subscribe; two-input operators subscribe to both at once.
- `ResourceSubject` is an AsyncSubject: sources emit the endpoint and complete; the subject disposes it.
- Bonsai copies nested operators with `Activator.CreateInstance(type, workflow)`, so `Reply` has no settings.
- An error raised on the NetMQ poller thread disposes the endpoint on that thread; `Dispose` finishes on another thread.
- Pollers run on background threads; `.NET Framework`'s XmlSerializer cannot read `TimeSpan`, so sources serialize it as text.
- Extensions compile as C# 5 against the packages in `Extensions.csproj`.

## Interop host

`dotnet/tests/ComRx.Interop` builds the example workflows from code and runs them as the editor does (`ToInspectableGraph().BuildObservable()`). Modes: `serve [rpc events [record dir]]`, `call-behavior`, `watch-behavior <s>`, `export <dir>`.
