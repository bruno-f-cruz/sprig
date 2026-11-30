# comrx

Request/reply operations and pub/sub channels defined as pydantic classes, for Python and Bonsai (C#).

One protocol class produces:

- `protocol.yml`: the manifest (operations, channels with direction, shared JSON Schema `$defs`)
- C# payload types, from bonsai.sgen
- Bonsai operators: `Create<P>Server`, `Create<P>Client`, `Parse`, `Reply`, `Request`, `Publish`
- a Python client, built at runtime from the server's `describe` reply

Transports: ZeroMQ (Python and C#) and HTTP with server-sent events (Python).

## Define a protocol

```python
from pydantic import BaseModel, Field
from comrx import Bytes, Channel, Direction, Empty, Rpc, channel, rpc
from comrx.base import BaseProtocol  # heartbeat and lifecycle channels, managed for you


class StartRequest(BaseModel):
    frame_rate_hz: float = Field(default=20.0, gt=0, le=100)


class StartReply(BaseModel):
    session_id: str


class AlreadyRunning(BaseModel):
    session_id: str


class FipProtocol(BaseProtocol, name="fip", version="0.2.0"):
    start: Rpc[StartRequest, StartReply] = rpc(errors=[AlreadyRunning])
    stop: Rpc[Empty, StopReply]
    frames: Channel[FrameStats]
    led_power: Channel[LedPower] = channel(direction=Direction.CLIENT_TO_SERVER)
```

`FipProtocol.start` is the operation itself, typed `Rpc[StartRequest, StartReply]`. Binary fields use `comrx.Bytes` (base64 on the wire, `byte[]` in C#).

## Messages

Every message has the same header:

```json
{"kind": "request", "name": "start", "id": "a41f", "source": "clabe-1",
 "timestamp": "2026-11-29T10:02:12.031Z", "payload": {"frame_rate_hz": 30}}
```

| Field | On | Meaning |
|---|---|---|
| `kind` | all | `request`, `reply`, `error`, `event`, `notification` |
| `name` | all | operation or channel; the payload type follows from it |
| `timestamp` | all | sender's UTC clock |
| `source` | all | server or client name |
| `id` | request, reply, error | correlation id |
| `seq` | event, notification | per-channel counter |
| `payload` | all | the model; for `error`: `{code, message, data}` |

Error codes: `method_not_found`, `invalid_params`, `internal_error`, `timeout`, `no_reply`, `expired`, `server_stopped`, or a declared error's type name.

Python: `Message[P]` with `Request[P]`, `Reply[P]`, `ErrorReply`, `Event[P]`, `Notification[P]`. C#: `IMessage`, `Message<T>`, `Event<T>`, one `<Operation>Call` per operation.

## Python

```python
from comrx import Empty, connect

async with await connect("zmq://rig:6555", FipProtocol, name="clabe-1") as fip:   # or http://rig:8080
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))  # Reply[StartReply]
    async for event in fip.listen(FipProtocol.frames):                           # Event[FrameStats]
        print(event.seq, event.timestamp, event.payload.fps)
    await fip.send(FipProtocol.led_power, LedPower(led="green", power_percent=40))
```

Without the protocol class, `connect(url)` builds a dynamic client from `describe`: `fip.call.start(frame_rate_hz=30)`, `fip.subscribe.frames()`, `fip.publish.led_power(...)`, returning payloads as `Record`s. Declared errors raise `RemoteError`; with the protocol class, `e.error` is the error model. Values are checked against the schema before sending.

Serving:

```python
server = Server(FipProtocol)

@server.handle(FipProtocol.start)
async def start(request: Request[StartRequest]) -> StartReply:
    if running:
        raise RpcFault(AlreadyRunning(session_id=current))
    ...

await server.start(ZmqServerTransport("tcp://*:6555", "tcp://*:6556"), HttpServerTransport(port=8080))
await server.publish(FipProtocol.frames, FrameStats(fps=30, frames_acquired=1))
```

Handlers, payloads and replies are checked by mypy/pyright against the protocol.

## Bonsai

```text
CreateFipProtocolServer -> ResourceSubject (Fip)
SubscribeSubject (Fip) -> Parse (Type = Start) -> Reply { ... -> StartReply }
SubscribeSubject (Fip) ---------------------------^
SubscribeSubject (Fip) -> Parse (Type = LedPower) -> SetLed -> Publish (Channel = Heartbeat)
SubscribeSubject (Fip) ---------------------------------------^
```

| Operator | Does |
|---|---|
| `Create<P>Server` | Serves the protocol. Emits the server (`<P>Server`) once and completes; keep it in a `ResourceSubject`, which disposes it when the workflow stops. Request timeout (10 s default). |
| `Create<P>Client` | Connects to a server. Emits the client (`<P>Client`) once, same pattern. |
| `Parse` (`Type`) | Takes a server or client and subscribes. `Type` empty: every message, as `IMessage`. An operation (server only): claims it and emits its requests as `StartCall`. A channel: emits `Event<LedPower>`. |
| `Reply` | Nested, no properties. Two inputs: requests from `Parse`, then the server they came from. The operation comes from the request type. Runs the inside once per request; the first value it outputs is the reply. A request from a different server is an error. |
| `Raise` | Inside a `Reply`: sends the input value back as a declared error. |
| `Request` (`Operation`) | Two inputs: the requests, then the client. Emits `Message<TReply>`. `Operation` is needed only when several operations take the input type. Error replies raise `RpcException`. |
| `Publish` (`Channel`) | Two inputs: the values, then the server or client. Sends each value on the channel. |

Guarantees:

- Wrong types do not build: the inside of a `Reply` must output the operation's reply type; `Publish` values must be the channel's payload; `Parse` and `Publish` refuse a channel in the wrong direction.
- One `Parse` per operation per server. A second one fails when the workflow starts.
- The server or client is always the last input. `Parse`, `Reply`, `Request` and `Publish` bind to the first server or client they receive; a different one later is an error. A disposed server or client throws `ObjectDisposedException`.
- Every request gets exactly one response: the reply, an error (exceptions become `internal_error`, `Raise` sends the declared error), `no_reply`, `timeout`, `method_not_found` when nothing parses it, `expired` when it is older than the timeout, or `server_stopped` when the workflow stops first.
- The server announces `lifecycle` started/stopping and re-sends the heartbeat every `HeartbeatPeriod`; clients report `lost` after 3 missed heartbeats. See [base protocol](docs/knowledge/concepts/base-protocol.md).
- Requests run concurrently: `Reply` starts the inside for each request as it arrives, off the socket thread, and replies as each finishes. `Request` sends without waiting for earlier replies. Errors go to the caller and do not stop the `Reply`.

### Bonsai example

`.bonsai/` is a self-contained Bonsai 2.9.1 environment; `examples/bonsai/` holds the workflows and their `Extensions` folder.

| File | Contents |
|---|---|
| `examples/bonsai/fip_server.bonsai` | serves FIP on `tcp://*:6555` / `6556` with a simulated camera |
| `examples/bonsai/behavior_client.bonsai` | drives the behavior server on `tcp://localhost:7555` / `7556` |
| `examples/bonsai/Extensions/*.Generated.cs` | generated types and operators (written by `scripts/build.py`) |
| `examples/bonsai/Extensions/Rig.cs` | the example's own operators |
| `examples/bonsai/Extensions.csproj` | package references Bonsai compiles `Extensions` against |

Bonsai compiles `Extensions` as C# 5; generated code is C# 5, and `Extensions.csproj` builds with `LangVersion 5` to catch anything newer. The ComRx runtime comes from a local NuGet feed (`dotnet/artifacts`), packed by `.bonsai/setup.ps1`.

```powershell
.bonsai/setup.cmd          # pack ComRx, download Bonsai, install packages
scripts/demo.ps1           # opens fip_server.bonsai started, plus a keyboard-driven Python client
```

The client menu: `1` start (asks for a frame rate), `2` stop, `3` led_power (asks for LED and power), `4` describe, `5` measure (asks for LED and duration), `q` quit. Requests run in the background, so several measures overlap. State, frames, heartbeat and lifecycle changes streamed by the workflow print as they arrive (stop or kill Bonsai to see `stopping` or `lost`). Closing the client stops Bonsai. `-Headless` runs Bonsai without the editor.

```sh
.bonsai/Bonsai.exe examples/bonsai/fip_server.bonsai   # press Start, then a scripted client:
uv run python scripts/fip_client.py

uv run python scripts/behavior_server.py            # then open and start behavior_client.bonsai
```

After changing a protocol or the runtime, run `scripts/regenerate.ps1`.

`dotnet/BonsaiHost` builds the same workflows from code and runs them with Bonsai's compiler, without the editor; `BonsaiHost export examples/bonsai` rewrites the `.bonsai` files from it.

## Layout

| Path | Contents |
|---|---|
| `src/comrx/` | protocol declaration, messages, manifest, server, client, transports |
| `src/comrx/codegen/` | Bonsai operator generator and bonsai.sgen runner |
| `examples/` | `FipProtocol`, `BehaviorProtocol` |
| `examples/bonsai/` | Bonsai workflows and `Extensions` |
| `.bonsai/` | Bonsai environment |
| `dotnet/ComRx/` | C# runtime and operator bases (net472, net8.0), packed as `ComRx` |
| `dotnet/BonsaiHost/` | runs and exports the example workflows; error checks |
| `generated/` | manifests, schemas, demo transcripts |
| `scripts/` | build, demos, demo client and server |
| `docs/knowledge/` | architecture notes |

## Build and run

Requires uv and the .NET 8 SDK.

`scripts/regenerate.ps1` regenerates everything. It runs, in order:

- `uv sync`
- `build.py` (manifests, schemas, sgen types, operators)
- the .NET build
- a ComRx repack, after clearing every cached copy
- a C# 5 compile of `Extensions`
- `BonsaiHost export`
- a Bonsai package reinstall, if Bonsai is installed

```sh
uv sync
uv run python scripts/build.py              # manifest, schema, sgen types, operators
dotnet build dotnet/ComRx.slnx
uv run python scripts/demo_bonsai.py        # Python <-> Bonsai, both directions
uv run python scripts/demo_python.py        # Python server, dynamic and typed clients, ZeroMQ and HTTP
uv run python scripts/demo_bridge.py        # FIP (Bonsai) + behavior (Python) session
uv run python scripts/demo_checks.py        # protocol definition errors
dotnet/BonsaiHost/bin/Debug/net8.0/BonsaiHost checks   # Bonsai workflow errors
```
