# Change Log

## 2026-12-19
* **0.2.0** (all six packages: sprigpy on PyPI; BFC.Sprig, BFC.Sprig.ZeroMQ, BFC.Sprig.Http, BFC.Bonsai.Sprig and BFC.Bonsai.Sprig.Design on NuGet). The new IDs `BFC.Sprig.Http` and `BFC.Bonsai.Sprig.Design` publish under the existing nuget.org trusted-publishing prefixes ([packaging](workflows/packaging.md)). Check the release with `release.yml` run by hand (`workflow_dispatch`, tag `v0.2.0`): it builds and checks everything and publishes nothing.
* **Breaking**: no default ports. An address without a port and a spec without one for that transport is an error (`ValueError` in Python, `ArgumentException` in .NET); the library defaults 5555, 5556 and 8080 are gone. Declare `endpoints` in the spec or put the port in the address ([spec](concepts/spec.md), [guide](../guide.md#addresses-and-several-instances)).
* **Breaking for custom implementations**: interfaces gained members that implementers outside the packages must add: `IRpcCall.IsOpen` (`bool IsOpen { get; }`), `IClientTransport.OnLost()` (called when the server's heartbeat goes silent), `IEndpoint.Tap` (`event Action<string, JObject> Tap`) and `IClientHost.EventChannels` (`IReadOnlyCollection<string>`).
* **Breaking (wire)**: `HeartbeatCode` is a string enum: `Code` is sent as `"ok"`, `"warning"`, `"error"` or `"critical"`, not 0..3. Python `HeartbeatCode` is a `StrEnum` (`HeartbeatCode.OK`...), C# keeps `HeartbeatCode.Ok`... and serializes it as a string. 0.1.0 peers cannot read 0.2.0 heartbeats, nor the reverse, so upgrade servers and clients together. The spec format stays `sprig: 1`: sprig is pre-1.0, so this counts as a fix, not a new format. Integer enums declared in a spec are still supported ([base protocol](concepts/base-protocol.md)).
* **Breaking (Python)**: `sprig.spec` lost `Endpoints.zmq_rpc`, `Endpoints.zmq_events` and `Endpoints.http_port` and the constants `DEFAULT_ZMQ_RPC`, `DEFAULT_ZMQ_EVENTS` and `DEFAULT_HTTP_PORT`; read `endpoints.zmq.rpc`, `endpoints.zmq.events` and `endpoints.http.port`, which are `None` when the spec gives no port. `Subscription` no longer drops an event with a lower `seq`; it drops only a re-sent retained value (spec section 7).
* **Python HTTP client**: a request that gets no answer in time, or cannot reach the server, returns a `Reply` with error `timeout` at the deadline, as over ZeroMQ and in the C# client, instead of raising `httpx` exceptions; `connect` raises `TimeoutError` when `describe` gets no answer ([client](concepts/client.md)).
* **Breaking behavior**: a non-sequential Bonsai `Reply` now cancels the workflow of a request that timed out; before, it ran on and its reply was dropped. Python handlers that time out are cancelled as well.
* **Spec (section 7)**: a client drops only a re-sent retained value, an event with the same `seq` and `timestamp` as the last delivered, not every repeated `seq`; a lower `seq` or a new `timestamp` is a new event (a restarted server). Retained values are re-sent unchanged. The stop flush and linger, and the client's connection replacement on `lost`, are specified too ([spec](concepts/spec.md), [envelopes](concepts/envelopes.md)).
* **Private sgen**: `sprig generate` installs the pinned bonsai.sgen 0.9.0 privately and recovers from broken installs; nothing else is needed but the .NET 8 SDK ([generation](codegen/generation.md)).
* **HTTP for .NET**: `BFC.Sprig.Http` serves and calls HTTP; `http://` addresses on Bonsai `Addresses` and `Address`, mixed with `zmq://` in one server; event streams reconnect in .NET and Python, and a client replaces its connections on `lost` while requests in flight finish. Binding beyond loopback on Windows needs administrator rights or `netsh http add urlacl` ([HTTP](transports/http.md), [guide](../guide.md#http-on-windows)).
* **Stop**: requests that arrive during the stop flush get `server_stopped`; stop is server-wide and transports stop together; `RpcServer` delivers messages one at a time across transports ([server](concepts/server.md), [runtime](codegen/csharp-runtime.md)).
* **Sequential replies**: `Reply.Sequential` and `server.handle(op, sequential=True)` ([operators](codegen/bonsai-operators.md)).
* **Monitor and Tap**: `Tap` is public on every server and client; the `Monitor` operator emits one entry per message; `Recorder` starts without a gap; `BFC.Bonsai.Sprig.Design` (net472) adds `MonitorVisualizer`: a table with a Payload column, a detail pane, search and bounded history ([operators](codegen/bonsai-operators.md)).
* **Python**: `sprig.generate(config, check=)` is public; generated Python starts with `# ruff: noqa` and `# fmt: off` ([generation](codegen/generation.md)).
* **Tests**: a 120 s timeout per pytest test; HTTP interop for both runtimes; Design tests ([testing](workflows/testing.md)).
* **Icon**: the Bonsai node icon is smaller so it clears the node edge.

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
