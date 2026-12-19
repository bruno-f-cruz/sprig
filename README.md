<p align="center">
  <img src="https://raw.githubusercontent.com/bruno-f-cruz/sprig/main/docs/assets/logo.svg" alt="sprig" width="120">
</p>

<h1 align="center">sprig</h1>

<p align="center">
  <em>Typed request/reply and pub/sub protocols for Python and Bonsai, from one YAML spec.</em>
</p>

<p align="center">
  <a href="https://github.com/bruno-f-cruz/sprig/actions/workflows/ci.yml"><img src="https://github.com/bruno-f-cruz/sprig/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://pypi.org/project/sprigpy/"><img src="https://img.shields.io/pypi/v/sprigpy?color=d81e2c" alt="PyPI"></a>
  <a href="https://www.nuget.org/packages/BFC.Bonsai.Sprig/"><img src="https://img.shields.io/nuget/v/BFC.Bonsai.Sprig?color=d81e2c" alt="NuGet"></a>
  <a href="https://github.com/bruno-f-cruz/sprig/blob/main/LICENSE"><img src="https://img.shields.io/badge/license-MIT-lightgrey" alt="MIT license"></a>
</p>

<p align="center">
  <a href="https://bruno-f-cruz.github.io/sprig/"><b>Documentation</b></a> ·
  <a href="https://bruno-f-cruz.github.io/sprig/getting-started/">Getting started</a> ·
  <a href="https://github.com/bruno-f-cruz/sprig/blob/main/spec.md">Specification</a>
</p>

---

sprig lets the programs on an experimental rig talk to each other through a contract you
write once. A spec lists the operations a device answers and the channels it streams on;
`sprig generate` turns it into a typed Python module and Bonsai operators, and both
runtimes handle the parts every rig needs: one answer per request, heartbeats, lifecycle,
schema checks, timeouts and recording.

Write the spec:

```yaml
sprig: 1
protocol: Fip
version: 0.3.0

operations:
  Start: {request: StartRequest, reply: StartReply, errors: [AlreadyRunning]}
  Stop: {request: Empty, reply: StopReply}

channels:
  Frames: {payload: FrameStats}
  LedPower: {payload: LedPower, direction: client_to_server}

types:
  StartRequest:
    properties:
      FrameRateHz: {type: number, default: 20.0, exclusiveMinimum: 0, maximum: 100}
  # ...
```

Serve it from Python:

```python
from sprig import Request, RpcFault, Server
from sprig.transports import ZmqServerTransport

server = Server(FipProtocol)


@server.handle(FipProtocol.start)
async def start(request: Request[StartRequest]) -> StartReply:
    if camera.running:
        raise RpcFault(AlreadyRunning(session_id=camera.session))
    camera.start(request.payload.frame_rate_hz)
    return StartReply(session_id=camera.session)


await server.start(ZmqServerTransport())
await server.publish(FipProtocol.frames, FrameStats(fps=29.9, frames_acquired=1204))
```

Call it from Python:

```python
from sprig import connect

async with await connect("zmq://rig-3", FipProtocol) as fip:
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    session = reply.raise_from_error().session_id  # errors are values until you ask

    async for event in fip.listen(FipProtocol.frames):
        print(event.seq, event.payload.fps)
```

HTTP works in both runtimes: add `HttpServerTransport()` to `server.start(...)` in Python,
or put `http://localhost:6557` next to the `zmq://` address in a Bonsai server's `Addresses`.
Connect with `connect("http://rig-3:6557", FipProtocol)`.

Or from Bonsai, with the generated operators:

```text
CreateFipProtocolClient -> ResourceSubject (Fip)
StartRequest -> Request -> RaiseFromError -> ...        (the client is the last input)
SubscribeSubject (Fip) -> Subscribe (Type = Frames) -> ...
```

## Installation

```sh
pip install sprigpy            # or: uv add sprigpy; add [http] for the HTTP transport
```

For Bonsai, install **BFC.Bonsai.Sprig** from the package manager; it brings the runtime,
ZeroMQ and HTTP transports. Add **BFC.Bonsai.Sprig.Design** to see protocol traffic in an
ImGui panel. Generating Bonsai code needs the .NET 8 SDK; sprig installs its pinned
[bonsai.sgen](https://github.com/bonsai-rx/sgen) privately on first use.

| Package | Registry | For |
|---|---|---|
| `sprigpy` | PyPI | spec, generator, Python runtime, ZeroMQ (`[http]` adds HTTP) |
| `BFC.Sprig` | NuGet | C# runtime and transport interfaces |
| `BFC.Sprig.ZeroMQ` | NuGet | ZeroMQ transports |
| `BFC.Sprig.Http` | NuGet | HTTP server and client transports |
| `BFC.Bonsai.Sprig` | NuGet | Bonsai operators |
| `BFC.Bonsai.Sprig.Design` | NuGet | ImGui monitor (net472 only) |

## Contributing

```sh
uv sync --all-extras
uv run sprig generate && dotnet build dotnet/Sprig.slnx
uv run pytest && uv run pytest -m interop && dotnet test dotnet/Sprig.slnx
```

The protocol is specified in [spec.md](https://github.com/bruno-f-cruz/sprig/blob/main/spec.md);
working examples live in [examples/](https://github.com/bruno-f-cruz/sprig/tree/main/examples).

## License

MIT
