# Change Log

## 2026-12-18
* **Sequential replies**: `Reply.Sequential` and `server.handle(op, sequential=True)` run an operation's requests one at a time in arrival order; the timeout counts from arrival, a timed-out request is cancelled so the next can start, and requests answered while queued are skipped ([operators](codegen/bonsai-operators.md), [server](concepts/server.md)).
* **Bonsai Reply cancels abandoned requests**: a request the server answers itself (timeout, server_stopped) now has its inner workflow cancelled, with or without `Sequential`; before, the workflow ran on and its reply was dropped ([operators](codegen/bonsai-operators.md)).
* **Breaking for custom implementations**: `IRpcCall` gained `bool IsOpen { get; }` (true while the request awaits its one response). Only the generated `RpcCall<,>` implements it in this repo; anyone implementing `IRpcCall` outside the package must add it.
* **Bonsai operators**: the `Parse` node is now `Subscribe` (`SubscribeBuilder`); it never decoded anything, it starts emitting what arrives on a server or client ([operators](codegen/bonsai-operators.md)).

## 2026-11-30
* **Names**: every spec name is PascalCase and goes on the wire as written; Python uses snake_case members and fields through `sprig.Model` aliases. Removed `received_at`, the clock offset and `expired` ([spec](concepts/spec.md), [messages](concepts/envelopes.md)).
* **Name**: comrx is now sprig: PyPI `pysprig` (`import sprig`), NuGet `BFC.Sprig` and `BFC.Sprig.Bonsai`, spec key `sprig: 1`, `sprig.toml`; releases from `vX.Y.Z` / `vX.Y.Z-devW` tags with trusted publishing on both registries ([packaging](workflows/packaging.md)).
* **bonsai.sgen**: installed privately per version on first use (`<cache>/bonsai.sgen/0.9.0`), manifest and global installs ignored; when unavailable, `sprig generate` warns and still writes Python (`--check` fails) ([generation](codegen/generation.md)).
* **YAML specs**: `protocol.yml` is the source; `sprig generate` and `sprig.load` share one template; default ports in the spec ([spec](concepts/spec.md), [generation](codegen/generation.md)).
* **Packages**: `sprig` (PyPI), `Sprig` and `Bonsai.Sprig` (NuGet); CI and release workflows ([packaging](workflows/packaging.md)).
* **Tests**: golden files, MSTest with Roslyn C# 5 compiles, pytest-driven Python<->Bonsai interop on net472 and net8.0 ([testing](workflows/testing.md)).
* **Replies as values**: `reply.error` / `raise_from_error()`, `Reply<T>` / `RaiseFromError` ([messages](concepts/envelopes.md)).
* **Parity**: Bonsai schema checks and version check; Python unhandled operations; HTTP `server_stopped`; `received_at`, clock offset, internal client table ([server](concepts/server.md), [client](concepts/client.md)).
* **Recording**: one layout for Python and Bonsai, read back typed from the recording's spec ([recording](concepts/recording.md)).
* **Lifecycle and heartbeat**: `lifecycle` base channel; servers announce started/stopping, re-send heartbeats, expire old requests, answer running requests with `server_stopped`; clients never queue for an absent server and report `lost` ([base protocol](concepts/base-protocol.md)).
* **Bonsai operators**: endpoints as objects (`Create` -> `ResourceSubject`); `Parse` subscribes to a server or client; `Reply` is a runtime operator with no properties; `Request`/`Publish` take the endpoint as a second input; concurrent replies and requests; `measure` example operation ([operators](codegen/bonsai-operators.md), [runtime](codegen/csharp-runtime.md)).
* **Scripts**: `scripts/demo.ps1` (Bonsai FIP server + interactive Python client) and `scripts/regenerate.ps1` ([build and run](workflows/build-and-run.md)).
* **Messages**: One header for every message; Python `Message[P]` family and C# `IMessage` family ([envelopes](concepts/envelopes.md)).
* **Typed Python API**: `Rpc`/`Channel` members are objects; `server.handle`, `client.invoke/listen/send` ([server](concepts/server.md), [client](concepts/client.md)).
* **Bonsai operators**: `Parse`, nested `Reply`, `Raise`, `Request`, `Publish`, client source; guarantees table ([operators](codegen/bonsai-operators.md)).
* **Base protocol**: heartbeat only (code + message), shipped once in the C# runtime ([base](concepts/base-protocol.md)).
* **Bytes**: `sprig.Bytes` for binary fields ([spec](concepts/spec.md)).
* **Host**: `BonsaiHost` replaces `FipServer` ([runtime](codegen/csharp-runtime.md)).
* **Bonsai example**: `.bonsai/` environment and `examples/bonsai/` workflows with `Extensions`; Sprig packed as a NuGet package; generated code is C# 5 ([examples](workflows/examples.md), [build and run](workflows/build-and-run.md)).

## 2026-11-29
* **Initialization**: Created the bundle covering protocol, wire format, transports, codegen, and workflows.
