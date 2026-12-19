# Getting started

This page builds a small protocol for a water reward valve, serves it from Python, calls it
from Python and Bonsai, and records a session. The finished files are in
[`examples/reward/`](https://github.com/bruno-f-cruz/sprig/tree/main/examples/reward).

## Install

sprig needs Python 3.11 or newer. Install it with `pip install sprigpy` (or
`uv add sprigpy`); add the `[http]` extra if you want the HTTP transport. This gives you
`import sprig` and the `sprig` command. For Bonsai, install **BFC.Bonsai.Sprig** from the
Bonsai package manager; it brings **BFC.Sprig**, **BFC.Sprig.ZeroMQ** and **BFC.Sprig.Http** with it. To generate Bonsai code you
only need the .NET 8 SDK: sprig installs its pinned [bonsai.sgen](https://github.com/bonsai-rx/sgen) 0.9.0
privately on first use, so there is no separate tool to install.

Run your `main()` with `sprig.run(main())` instead of `asyncio.run`, as the examples do.
On Windows it uses the selector loop, which is faster; sprig also works on any other loop,
including one created on another thread, so no event-loop policy is needed.

## Write a spec

The valve answers two operations, `Deliver` and `Calibrate`, and streams two channels:
every lick it detects, and the total volume delivered so far.

```yaml title="protocol.yml"
--8<-- "examples/reward/protocol.yml"
```

`protocol` and `version` name the contract; clients refuse a server with another name or
major version. `endpoints` gives default ports, which any server or client can override.
Each operation names its request and reply types, and `Deliver` lists `ValveBusy` as an
error it may answer with instead. `Delivered` has `retain_last: true`, so the server keeps
its latest value and sends it to every new subscriber, which makes it a good place for
state. Types are JSON Schema written compactly: `type: object` is implied, `$ref: Side`
points at another type, and constraints like `maximum: 20` are enforced by the server.
Every name is PascalCase and travels on the wire exactly as written.

Run `sprig check protocol.yml` to validate it. It reports
`protocol.yml: Reward 0.1.0, 2 operations, 4 channels` (the extra two are `Heartbeat` and
`Lifecycle`, which every protocol carries), or the file, line and key of each mistake.

## Generate code

List the spec and its outputs in `sprig.toml` next to it, then run `sprig generate`:

```toml title="sprig.toml"
[[protocol]]
spec = "protocol.yml"
python = "reward.py"
```

`reward.py` holds one pydantic model per type and the protocol class, whose members carry
their types, so a type checker knows what each call takes and returns. Python names are
snake_case (`volume_ul`, `RewardProtocol.deliver`); the wire keeps the spec's names.
Commit generated files and let CI run `sprig generate --check`, which fails when a file no
longer matches its spec. If you would rather skip the build step,
`sprig.load("protocol.yml")` builds the same module in memory.

## Serve it from Python

A server owns the device: it answers operations and publishes on channels.

```python title="server.py"
--8<-- "examples/reward/server.py"
```

Handlers receive a `Request` (the payload plus its header) and return the reply. Raising
`RpcFault` with a declared error answers with that error; any other exception becomes
`internal_error`, and a handler slower than the server's timeout becomes `timeout`, so the
caller always gets exactly one answer. Requests that break the schema never reach your
handler. `server.start` binds the spec's ports unless you pass others, announces
`Lifecycle: started`, and starts heartbeats.

## Call it from Python

```python title="client.py"
--8<-- "examples/reward/client.py"
```

`connect` asks the server to describe itself and refuses a mismatched protocol. `invoke`
returns a reply whose `error` is set when the call failed, whether by a declared error, a
timeout or a stopped server; nothing is raised unless you call `raise_from_error()`. Here
the second of two simultaneous deliveries on the same side gets `ValveBusy`, read back as
a typed model with `error.as_(ValveBusy)`. `listen` subscribes to a channel; because
`Delivered` is retained, `first()` returns at once. Each event carries `seq`, which counts
per channel so gaps show missed events, and the sender's UTC `timestamp`.

Run `python -m examples.reward.server` in one terminal and `python -m
examples.reward.client` in another.

## Call it from Bonsai

Add `bonsai = "Extensions"` and `namespace = "Rig.Reward"` to the `sprig.toml` entry and
run `sprig generate` again. It writes `RewardProtocol.Operators.Generated.cs` and
`RewardProtocol.Types.Generated.cs` into the workflow's `Extensions` folder, and the
operators appear in the editor's toolbox.

Every Bonsai endpoint follows one shape: create it once, keep it in a subject, and give it
to each operator as the **last** input.

```text
CreateRewardProtocolClient -> ResourceSubject (Reward)

KeyDown -> DeliverRequest -> Request -> RaiseFromError -> ...
SubscribeSubject (Reward) --------^

SubscribeSubject (Reward) -> Subscribe (Type = Licks) -> ...
```

`Request` emits a `Reply<DeliverReply>` per request, with `Error` set on failure;
`RaiseFromError` turns errors into exceptions when you want the workflow to stop.
`Subscribe` emits each event of the chosen channel. A server workflow uses the same pieces the
other way round: `CreateRewardProtocolServer`, `Subscribe (Type = Deliver)` into a nested
`Reply` whose output is the reply, and `Publish` for channels. Wrong types or wiring fail
when the workflow is built, not halfway through a session. The repository's
[FIP server workflow](https://github.com/bruno-f-cruz/sprig/blob/main/examples/bonsai/fip_server.bonsai)
is a complete example.

## Record a session

```python title="record.py"
--8<-- "examples/reward/record.py"
```

A recorder attached to a client or server writes every message it sees into a folder,
together with the spec: `protocol.yml`, `session.json`, `rpc.jsonl` for calls, and one
JSON-lines file per channel. `open_recording` reads it back with types built from the
recorded spec, so old recordings stay readable after the protocol changes. In Bonsai, put a
`Record` sink after the server or client.

Next, the [Guide](guide.md) explains the model behind all this and how to arrange real
rigs.
