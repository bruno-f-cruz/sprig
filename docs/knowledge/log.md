# Change Log

## 2026-11-30
* **Lifecycle and heartbeat**: `lifecycle` base channel; servers announce started/stopping, re-send heartbeats, expire old requests, answer running requests with `server_stopped`; clients never queue for an absent server and report `lost` ([base protocol](concepts/base-protocol.md)).
* **Bonsai operators**: endpoints as objects (`Create` -> `ResourceSubject`); `Parse` subscribes to a server or client; `Reply` is a runtime operator with no properties; `Request`/`Publish` take the endpoint as a second input; concurrent replies and requests; `measure` example operation ([operators](codegen/bonsai-operators.md), [runtime](codegen/csharp-runtime.md)).
* **Scripts**: `scripts/demo.ps1` (Bonsai FIP server + interactive Python client) and `scripts/regenerate.ps1` ([build and run](workflows/build-and-run.md)).
* **Messages**: One header for every message; Python `Message[P]` family and C# `IMessage` family ([envelopes](concepts/envelopes.md)).
* **Typed Python API**: `Rpc`/`Channel` members are objects; `server.handle`, `client.invoke/listen/send` ([server](concepts/server.md), [client](concepts/client.md)).
* **Bonsai operators**: `Parse`, nested `Reply`, `Raise`, `Request`, `Publish`, client source; guarantees table ([operators](codegen/bonsai-operators.md)).
* **Base protocol**: heartbeat only (code + message), shipped once in the C# runtime ([base](concepts/base-protocol.md)).
* **Bytes**: `comrx.Bytes` for binary fields ([protocol](concepts/protocol.md)).
* **Host**: `BonsaiHost` replaces `FipServer` ([runtime](codegen/csharp-runtime.md)).
* **Bonsai example**: `.bonsai/` environment and `examples/bonsai/` workflows with `Extensions`; ComRx packed as a NuGet package; generated code is C# 5 ([examples](workflows/examples.md), [build and run](workflows/build-and-run.md)).

## 2026-11-29
* **Initialization**: Created the bundle covering protocol, wire format, transports, codegen, and workflows.
