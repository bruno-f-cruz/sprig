---
type: Component
title: C# runtime
description: BFC.Sprig (messages, RpcServer, RpcClient, transport interfaces, SchemaValidator, Recorder, Tap), BFC.Sprig.ZeroMQ (NetMQ transports), BFC.Sprig.Http (HttpListener server, HttpClient client), Bonsai.Sprig (operators, Monitor, address factory) and Bonsai.Sprig.Design (ImGui monitor), their behaviors, and the Bonsai specifics behind them.
resource: dotnet/src/
tags: [csharp, netmq, bonsai, nuget]
timestamp: 2026-12-19T00:00:00Z
---

`dotnet/src/Sprig` (package BFC.Sprig), `dotnet/src/Sprig.ZeroMQ` (BFC.Sprig.ZeroMQ), `dotnet/src/Sprig.Http` (BFC.Sprig.Http) and `dotnet/src/Bonsai.Sprig` (BFC.Bonsai.Sprig) target net472 and net8.0; `dotnet/src/Bonsai.Sprig.Design` (BFC.Bonsai.Sprig.Design) targets net472 only. Sprig uses Newtonsoft.Json and the Rx Bonsai.Core 2.9 uses (Rx-Linq 2.2.5 on net472, System.Reactive 6.0.1 on net8.0); it knows no socket library. Sprig.ZeroMQ adds NetMQ 4.0.1.12; Sprig.Http uses `HttpListener` and `HttpClient`. Bonsai.Sprig depends on all three; Bonsai.Sprig.Design on Bonsai.Sprig and Bonsai.ImGui.Design.

| File | Contents |
|---|---|
| `Sprig/Messages.cs` | `IEndpoint` (with the public `Tap` event), `IMessage`, `RawMessage`, `Message<T>`, `Event<T>`, `RpcCall<TReq, TRep>`, `Reply<T>`, `ErrorInfo`, `Exchange`, `RpcFault`, `RpcException`, `Empty`, `Heartbeat`, `Lifecycle`, `ClientInfo`, `ManagedChannels` |
| `Sprig/Protocol.cs` | `ProtocolInfo` (manifest JSON, spec YAML, endpoint types, operation/channel table) |
| `Sprig/Transport.cs` | `IServerTransport`, `IServerHost`, `IClientTransport`, `IClientHost`: the server and client own the protocol, transports move strings |
| `Sprig/RpcServer.cs` | over one or more server transports; delivers messages one at a time, whichever transport they came in on; replies and Describe go back on the transport the request came in on; `Claim`, pending table, schema checks, expiry, lifecycle, heartbeat status, `Clients`, farewell on dispose (`server_stopped`, stopping, flush; requests arriving during the flush get `server_stopped`; all transports stop together) |
| `Sprig/RpcClient.cs` | over one client transport; `Send` (exactly one `Exchange`, errors as values), `Request`, `Publish`, `Events`; backlog that never sends a request whose caller gave up; describe check (`Fault`); `lost`; on `lost` the transport replaces its connections while in-flight requests finish; drops re-sent retained events by `seq` plus `timestamp`; `Dropped(channel)`; `ClockOffset`; `_alive` keepalive |
| `Sprig/SchemaValidator.cs` | validation for the spec's JSON Schema subset |
| `Sprig/Recorder.cs` | the recording layout; built on `Tap`; it starts without a gap |
| `Sprig.ZeroMQ/ZmqServerTransport.cs`, `ZmqClientTransport.cs` | ROUTER + XPUB, DEALER + SUB over NetMQ |
| `Sprig.Http/HttpServerTransport.cs`, `HttpClientTransport.cs` | HttpListener server (prefixes and `netsh http add urlacl`: see [HTTP](../transports/http.md)); HttpClient client with SSE event streams that reopen |
| `Bonsai.Sprig/Transports.cs` | `Transports.ForServer` / `ForClient`: Create-node addresses (`zmq://...`, `http://...`) to transports, missing ports from the spec (none anywhere: `ArgumentException`) |
| `Bonsai.Sprig/Operators.cs` | `SubscribeBuilder`, `Reply`, `RequestBuilder`, `PublishBuilder`, `Raise`, `RaiseFromError`, `Record`, `MessageNameConverter` |
| `Bonsai.Sprig/Monitor.cs` | `Monitor`, `MonitorEntry`, `MessageDirection` |
| `Bonsai.Sprig.Design/` | `MonitorLog`, `MonitorLogView`, `MonitorVisualizer` ([operators](bonsai-operators.md)) |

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
