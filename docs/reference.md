# Reference

The exact keys, commands and APIs. For explanations, see the [Guide](guide.md).

## Spec format

A spec is one YAML file. `protocol` (a PascalCase name) and `version` (semantic,
`MAJOR.MINOR.PATCH`) are required. `sprig` is the spec format and defaults to 1.
`description` is free text. `endpoints` optionally sets default ports as
`zmq: {rpc, events}` and `http: {port}`; the rpc and events ports must differ.

Each entry under `operations` has a `request` and a `reply` type name (use `Empty` for
none), an optional `errors` list of type names, and an optional `description`. Each entry
under `channels` has a `payload` type name, a `direction` of `server_to_client` (the
default) or `client_to_server`, `retain_last` (default false), and an optional
`description`. Each entry under `types` is a schema.

Every name is PascalCase with acronyms as words (`HttpPort`, not `HTTPPort`), and is used
on the wire as written. Python uses snake_case for fields and protocol members; C# keeps
the names. Names that cannot be converted back, or that would be keywords, are refused.
`Describe`, `Heartbeat` and `Lifecycle` are reserved, names starting with `_` are internal,
and the types `Empty`, `Heartbeat`, `HeartbeatCode`, `Lifecycle` and `LifecycleState` are
built in.

Types are a subset of JSON Schema 2020-12. `properties` implies `type: object`, `{}` is an
empty object, and `$ref: Name` points at another type. Every object must be a named type.
The supported keywords are `type` (including `[T, "null"]`), `properties`, `required`,
`items`, `additionalProperties`, `enum` (with `x-enumNames` for integer enums), `$ref`,
`oneOf`, `format`, `default`, `description`, `title`, `minimum`, `maximum`,
`exclusiveMinimum`, `exclusiveMaximum`, `minLength`, `maxLength`, `pattern`, `minItems`
and `maxItems`.

| Schema | Python | C# |
| --- | --- | --- |
| `string` | `str` | `string` |
| `string`, `format: byte` | `sprig.Bytes` | `byte[]` |
| `string`, `format: date-time` | `datetime` | `DateTimeOffset` |
| `integer` / `number` / `boolean` | `int` / `float` / `bool` | `int` or `long` / `double` / `bool` |
| `array` with `items` | `list[T]` | `List<T>` |
| object type / `enum` | pydantic model / `Enum` | class / `enum` |
| `[T, "null"]` | `T \| None` | nullable |

??? example "A complete spec: examples/fip/protocol.yml"

    ```yaml
    --8<-- "examples/fip/protocol.yml"
    ```

## Command line

`sprig generate` writes every target listed in `sprig.toml` (or the file given with
`--config`). With `--check` it writes nothing and exits with status 1 and a diff when a
generated file is stale. Each `[[protocol]]` entry in `sprig.toml` has a `spec`, and
optionally a `python` module path and a `bonsai` folder, which requires a `namespace`.
Paths are relative to `sprig.toml`. Bonsai targets need the .NET 8 SDK: sprig installs its
pinned bonsai.sgen 0.9.0 privately on first use and ignores any other install. Without the
SDK the Python files are still written (`--check` fails).

### Generating from Python

`sprig.generate(config="sprig.toml", *, check=False)` does what `sprig generate` does and
returns its exit status: 0 when the files were written or are up to date, 1 when `check`
finds a stale file. It raises `SpecError` for an invalid spec. A relative `config` is
relative to the current directory; the targets are relative to the config's folder.

```python
import sprig

raise SystemExit(sprig.generate("sprig.toml"))
```

`sprig check SPEC...` validates specs and prints a summary or `file:line: key: problem`.
`sprig manifest SPEC` prints the normalized spec, which is what `Describe` returns.

## Python

`Server(protocol, name=None, timeout=10.0, heartbeat_period=1.0)` creates a server.
Register handlers with the `@server.handle(P.operation)` decorator; a handler takes a
`Request[TReq]` and returns the reply, sync or async, and raises `RpcFault(error)` for a
declared error. Requests run concurrently; `@server.handle(P.operation, sequential=True)`
runs that operation's requests one at a time in arrival order, with the timeout counting
from arrival; a request that timed out is cancelled so the next can start (one that times
out while queued never runs). `await server.start(*transports)` and `await server.stop()` control it.
`await server.publish(P.channel, payload)` sends an event (publishing on `P.heartbeat`
sets the heartbeat status), `server.receive(P.channel)` iterates over notifications,
`server.retained(name)` returns a retained value, and `server.clients` lists the clients
seen with `last_seen` and `alive`.

`await connect(url, protocol=None, timeout=10.0, name=None)` connects to
`zmq://host[:port]` or `http://host[:port]` and returns a `Client`; use it with
`async with`. `await client.invoke(P.operation, request)` returns a `Reply`.
`client.listen(P.channel)` returns a `Subscription`: iterate over it with `async for`,
wait for one event with `await sub.first(predicate, timeout)`, read `sub.dropped` for
missed events, and close it with `await sub.aclose()`. `await client.send(P.channel,
payload)` sends a notification. `client.alive`, `client.lifecycle`, `client.manifest` and
`client.module` describe the server.

Every message has `kind`, `name`, `source`, `timestamp` and `payload`. Requests and replies
add `id`; events and notifications add `seq`. A `Reply` also has `error` (an `ErrorInfo`
with `code`, `message`, `data` and `as_(Model)`), `ok`, and `raise_from_error()`, which
raises `RemoteError`. `ParamsError` is raised before sending a request that breaks the
schema.

`sprig.load(source)` builds a protocol module from a path, YAML text, a manifest or a
`Spec`. `Recorder(root, folder=None, append=False)` records: `async with Recorder(root) as
rec: rec.attach(client)`. `open_recording(path)` returns a `Recording` with
`channel(name)`, `rpc()`, `files`, `session`, `runs()` and `module`.

The transports are in `sprig.transports`: `ZmqServerTransport(rpc=None, events=None)` takes
addresses like `tcp://*:6555`, and `HttpServerTransport(host="127.0.0.1", port=None)` needs
`sprigpy[http]`. A missing port is the spec's; with none there, `ValueError` (sprig has no
default ports). `await server.stop()` stops every transport together.

## Bonsai

For a protocol `Fip`, `sprig generate` writes `CreateFipProtocolServer` (with
`Addresses`, `Name`, `Timeout`, `HeartbeatPeriod`) and
`CreateFipProtocolClient` (with `Address` and without `HeartbeatPeriod`). Each emits one endpoint;
keep it in a `ResourceSubject`. It also writes `Subscribe`, whose `Type` picks an operation
(on a server, emitting the calls) or a channel (emitting `Event<T>`); `Request`, which
emits `Reply<T>` with `Error` set on failure; `Publish`, with a `Channel`; and one operator
per payload type. The package adds:

- `Reply`, a nested workflow run once per call whose first output is the reply. Calls run
  concurrently, or one at a time in arrival order with `Sequential`. A call that timed out
  has its workflow cancelled so the next can start, and one that timed out while queued is
  skipped.
- `Raise`, which answers with a declared error inside a `Reply`.
- `RaiseFromError`.
- `Record`, a sink with `Path`, `Folder` and `Append`.
- `Monitor`, which turns a server or client into one `MonitorEntry` per message
  (`Direction`, `Kind`, `Name`, `Id`, `Seq`, `ArrivedAt`, `Json`), for your own logging.

To watch traffic, use `MonitorVisualizer` from `BFC.Bonsai.Sprig.Design` (see
[Watching traffic](guide.md#watching-traffic-in-bonsai)). It takes the server or client
directly and runs its own `Monitor`, so do not add a `Monitor` node in front of it. Its
`Capacity` is the number of messages kept (1000 by default).

For the operators above, the server or client is always the last input. Mismatched types
and wiring are build errors.

`Record` also takes a (server or client, root folder) tuple, for example from `Zip`; see
[Recording](guide.md#recording).

The .NET packages are `BFC.Sprig` (the runtime, no ZeroMQ dependency), `BFC.Sprig.ZeroMQ`
(`ZmqServerTransport` and `ZmqClientTransport`, namespace `Sprig.ZeroMQ`), `BFC.Sprig.Http`
(namespace `Sprig.Http`), `BFC.Bonsai.Sprig` (the operators; it references the three above)
and `BFC.Bonsai.Sprig.Design`. Without Bonsai, use the generated
`FipProtocolServer` and `FipProtocolClient` classes with `BFC.Sprig` and a transport package.

`BFC.Sprig.Http` has `HttpServerTransport(host, port)` (HttpListener) and
`HttpClientTransport(baseUrl)`, selected by `http://` addresses; `BFC.Bonsai.Sprig` references
it. `BFC.Bonsai.Sprig.Design` (net472 only) adds `MonitorVisualizer`, which needs an ImGui frame
tick from `ImGuiPanel` (AllenNeuralDynamics.Core.Design) or, with only Bonsai.ImGui, from
`ImGuiVisualizer` or `ImPlotVisualizer` (Bonsai.ImGui.Visualizers.Design).

Every server and client exposes `Tap`, an event raised with the direction (`"in"` or `"out"`)
and the wire message of everything it sends or receives, except `_alive`. Handlers run on
transport threads and must return quickly. `Recorder` is built on it. `IRpcCall.IsOpen` is
true while a request awaits its one response.

## Wire and recordings

Every message is a JSON object with `kind` (`request`, `reply`, `error`, `event` or
`notification`), `name`, `source`, `timestamp`, `id` or `seq`, and `payload`. An error's
payload is `{code, message, data}`. On ZeroMQ, requests, replies and notifications travel
between a client DEALER and a server ROUTER as one frame, and events from a server XPUB to
client SUB sockets as two frames, the channel name and the message. Over HTTP the server
maps error codes to statuses: 404 `method_not_found`, 422 `invalid_params`, 409 a declared
error, 504 `timeout`, 503 `server_stopped`, and 500 otherwise.

A recording is a folder with `protocol.yml`, `session.json` (protocol, version, recorder,
side, name, endpoints, and the start and stop of each run), `rpc.jsonl`, and one
`<Channel>.jsonl` per channel. Each line is `{"direction": "in" | "out", "message": ...}`.
