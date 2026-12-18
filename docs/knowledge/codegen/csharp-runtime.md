---
type: Component
title: C# runtime
description: BFC.Sprig (messages, RpcServer, RpcClient, transport interfaces, SchemaValidator, Recorder), BFC.Sprig.ZeroMQ (NetMQ transports) and Bonsai.Sprig (operators, address factory), their behaviors, and the Bonsai specifics behind them.
resource: dotnet/src/
tags: [csharp, netmq, bonsai, nuget]
timestamp: 2026-12-18T00:00:00Z
---

`dotnet/src/Sprig` (package BFC.Sprig), `dotnet/src/Sprig.ZeroMQ` (BFC.Sprig.ZeroMQ) and `dotnet/src/Bonsai.Sprig` (BFC.Bonsai.Sprig) target net472 and net8.0. Sprig uses Newtonsoft.Json and the Rx Bonsai.Core 2.9 uses (Rx-Linq 2.2.5 on net472, System.Reactive 6.0.1 on net8.0); it knows no socket library. Sprig.ZeroMQ adds NetMQ 4.0.1.12. Bonsai.Sprig depends on both.

| File | Contents |
|---|---|
| `Sprig/Messages.cs` | `IMessage`, `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `Reply<T>`, `ErrorInfo`, `Exchange`, `RpcFault`, `RpcException`, `Empty`, `Heartbeat`, `Lifecycle`, `ClientInfo`, `ManagedChannels` |
| `Sprig/Protocol.cs` | `ProtocolInfo` (manifest JSON, spec YAML, endpoint types, operation/channel table) |
| `Sprig/Transport.cs` | `IServerTransport`, `IServerHost`, `IClientTransport`, `IClientHost`: the server and client own the protocol, transports move strings |
| `Sprig/RpcServer.cs` | over one or more server transports; replies and Describe go back on the transport the request came in on; `Claim`, pending table, schema checks, expiry, lifecycle, heartbeat status, `Clients`, farewell on dispose (`server_stopped`, stopping, flush) |
| `Sprig/RpcClient.cs` | over one client transport; `Send` (exactly one `Exchange`, errors as values), `Request`, `Publish`, `Events`; backlog that never sends a request whose caller gave up; describe check (`Fault`); `lost`; `Dropped(channel)`; `ClockOffset`; `_alive` keepalive |
| `Sprig/SchemaValidator.cs` | validation for the spec's JSON Schema subset |
| `Sprig/Recorder.cs` | the recording layout |
| `Sprig.ZeroMQ/ZmqServerTransport.cs`, `ZmqClientTransport.cs` | ROUTER + XPUB, DEALER + SUB over NetMQ |
| `Bonsai.Sprig/Transports.cs` | `Transports.ForServer` / `ForClient`: Create-node addresses (`zmq://...`) to transports, missing ports from the spec |
| `Bonsai.Sprig/Operators.cs` | `SubscribeBuilder`, `Reply`, `RequestBuilder`, `PublishBuilder`, `Raise`, `RaiseFromError`, `Record`, `MessageNameConverter` |

JSON is read with date parsing off; `byte[]` is base64.

## Bonsai specifics

- Bonsai connects a node with several outputs only after all subscribe; two-input operators subscribe to both at once.
- `ResourceSubject` is an AsyncSubject: sources emit the endpoint and complete; the subject disposes it.
- Bonsai copies nested operators with `Activator.CreateInstance(type, workflow)`, so `Reply` has no settings.
- An error raised on the NetMQ poller thread disposes the endpoint on that thread; `Dispose` finishes on another thread.
- Pollers run on background threads; `.NET Framework`'s XmlSerializer cannot read `TimeSpan`, so sources serialize it as text.
- Extensions compile as C# 5 against the packages in `Extensions.csproj`.

## Interop host

`dotnet/tests/Sprig.Interop` builds the example workflows from code and runs them as the editor does (`ToInspectableGraph().BuildObservable()`). Modes: `serve [addresses [record dir]]` (addresses as on a Create node, e.g. `zmq://*:6555?events=6556`), `call-behavior [address]`, `watch-behavior <s> [address]`, `export <dir>`.
