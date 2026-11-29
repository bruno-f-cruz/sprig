# aind-rpc

Request/reply operations and pub/sub channels defined as pydantic classes, for Python and Bonsai (C#).

One protocol class produces:

- `protocol.yml`: the manifest (operations, channels with direction, shared JSON Schema `$defs`)
- C# types, from bonsai.sgen
- Bonsai operators, from a template
- a Python client, built at runtime from the server's `describe` reply

Transports: ZeroMQ (Python and C#) and HTTP with server-sent events (Python).

## Define a protocol

```python
from pydantic import BaseModel, Field
from aind_rpc import Channel, Direction, Empty, Rpc, channel, rpc
from aind_rpc.base import BaseProtocol  # heartbeat (retained) and log channels


class StartRequest(BaseModel):
    frame_rate_hz: float = Field(default=20.0, gt=0, le=100)


class StartReply(BaseModel):
    session_id: str


class AlreadyRunning(BaseModel):
    session_id: str


class FipProtocol(BaseProtocol, name="aind-physiology-fip", version="0.1.0"):
    start: Rpc[StartRequest, StartReply] = rpc(errors=[AlreadyRunning])
    stop: Rpc[Empty, StopReply]
    frames: Channel[FrameStats]
    led_power: Channel[LedPower] = channel(direction=Direction.CLIENT_TO_SERVER)
```

## Use it from Python

```python
from aind_rpc import connect

async with await connect("zmq://rig:5555") as fip:  # or http://rig:8080
    await fip.call.start(frame_rate_hz=30)
    await fip.subscribe.heartbeat().first(lambda h: h.running)
    async for stats in fip.subscribe.frames():
        ...
    await fip.publish.led_power(led="green", power_percent=40)
```

`connect(url, FipProtocol)` returns pydantic models instead of `Record`s, and turns declared errors into their models.

## Serve it

- Python: `Server(FipProtocol)` with a handler per operation, plus `ZmqServerTransport` and/or `HttpServerTransport`. See `scripts/servers.py`.
- Bonsai: the generated operators (`CreateFipProtocolServer`, `OnStart`, `ReplyStart`, `FailStartAlreadyRunning`, `PublishFrames`, `ReceiveLedPower`, …) on top of `dotnet/Aind.Rpc` (NetMQ). See `dotnet/FipServer/Program.cs`.

## Wire format

| Pattern | Envelope | ZeroMQ | HTTP |
|---|---|---|---|
| request/reply | `{id, method, params}` → `{id, result}` or `{id, error: {code, message, data}}` | DEALER → ROUTER | `POST /rpc/{operation}` |
| describe | `method: "describe"` → manifest | DEALER → ROUTER | `GET /describe` |
| server → client | `{channel, seq, timestamp, payload}` | XPUB → SUB, frames `[channel, json]` | `GET /events/{channel}` (SSE) |
| client → server | `{notify: channel, payload}` | DEALER → ROUTER | `POST /events/{channel}` |

## Layout

| Path | Contents |
|---|---|
| `src/aind_rpc/` | protocol declaration, manifest, envelopes, server, client, transports |
| `src/aind_rpc/codegen/` | Bonsai operator template and bonsai.sgen runner |
| `examples/` | `FipProtocol`, `BehaviorProtocol` |
| `dotnet/Aind.Rpc/` | C# runtime (net472, net8.0) |
| `dotnet/FipServer/` | .NET 8 host that wires the generated FIP operators like a Bonsai workflow |
| `generated/` | build output, demo transcripts, `demo.html` |
| `scripts/` | build, demos, page renderer |

## Build and run

Requires uv and the .NET 8 SDK.

```sh
uv sync
uv run python scripts/build.py              # manifest, schema, sgen types, operators
dotnet build dotnet/AindRpcPoc.sln
uv run python scripts/demo_checks.py        # definition-time errors
uv run python scripts/demo_python.py        # Python server over ZeroMQ and HTTP
uv run python scripts/demo_csharp.py        # Python client <-> generated C# server
uv run python scripts/demo_bridge.py        # FIP (C#) + behavior (Python) session
uv run python scripts/render_page.py        # generated/demo.html
```
