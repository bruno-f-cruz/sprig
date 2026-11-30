# Change Log

## 2026-11-30
* **Messages**: One header for every message; Python `Message[P]` family and C# `IMessage` family ([envelopes](concepts/envelopes.md)).
* **Typed Python API**: `Rpc`/`Channel` members are objects; `server.handle`, `client.invoke/listen/send` ([server](concepts/server.md), [client](concepts/client.md)).
* **Bonsai operators**: `Parse`, nested `Reply`, `Raise`, `Request`, `Publish`, client source; guarantees table ([operators](codegen/bonsai-operators.md)).
* **Base protocol**: heartbeat only (code + message), shipped once in the C# runtime ([base](concepts/base-protocol.md)).
* **Bytes**: `comrx.Bytes` for binary fields ([protocol](concepts/protocol.md)).
* **Host**: `BonsaiHost` replaces `FipServer` ([runtime](codegen/csharp-runtime.md)).

## 2026-11-29
* **Initialization**: Created the bundle covering protocol, wire format, transports, codegen, and workflows.
