# sprig

[![ci](https://github.com/bruno-f-cruz/sprig/actions/workflows/ci.yml/badge.svg)](https://github.com/bruno-f-cruz/sprig/actions/workflows/ci.yml) [![PyPI](https://img.shields.io/pypi/v/pysprig)](https://pypi.org/project/pysprig/) [![NuGet](https://img.shields.io/nuget/v/BFC.Sprig)](https://www.nuget.org/packages/BFC.Sprig/)

Request/reply operations and pub/sub channels written once, as a YAML spec, with generated servers and clients for Python and Bonsai (C#).

```text
protocol.yml ──► sprig generate ──► Python module (pydantic models + protocol class)
             │                  └─► Bonsai operators + C# payload types (bonsai.sgen)
             └─► sprig.load ─────► the same Python module, built at run time (from a file, a server, or a recording)
```

Transports: ZeroMQ (Python and Bonsai) and HTTP with server-sent events (Python). Both runtimes handle lifecycle, heartbeats, timeouts, schema checks, timestamps and recording for you.

| Package | Install |
|---|---|
| `pysprig` (Python; `import sprig`) | `pip install pysprig` (`pysprig[http]` for HTTP) |
| `BFC.Sprig` (C# runtime) and `BFC.Sprig.Bonsai` (operators) | NuGet, or the Bonsai package manager |

## Write a spec

```yaml
# protocol.yml
sprig: 1
protocol: Fip
version: 0.3.0
endpoints:
  zmq: {rpc: 6555, events: 6556}       # default ports for servers and clients

operations:
  Start: {request: StartRequest, reply: StartReply, errors: [AlreadyRunning]}
  Stop: {request: Empty, reply: StopReply, errors: [NotRunning]}

channels:
  Frames: {payload: FrameStats}
  LedPower: {payload: LedPower, direction: client_to_server}

types:                                  # JSON Schema; `type: object` is implied; every name is PascalCase
  StartRequest:
    properties:
      FrameRateHz: {type: number, default: 20.0, exclusiveMinimum: 0, maximum: 100}
  StartReply:
    properties: {SessionId: {type: string}}
    required: [SessionId]
  # ...
```

`Heartbeat` and `Lifecycle` channels are added to every protocol. Binary fields are `{type: string, format: byte}`. The loader checks names, references, defaults and ports, and reports `file:line: key: problem`. Full example: [examples/fip/protocol.yml](https://github.com/bruno-f-cruz/sprig/blob/main/examples/fip/protocol.yml).

## Generate

```toml
# sprig.toml
[[protocol]]
spec = "examples/fip/protocol.yml"
python = "examples/fip/fip.py"
bonsai = "examples/bonsai/Extensions"
namespace = "Examples.Fip"
```

```sh
sprig generate            # write every target
sprig generate --check    # CI: fail if generated files are stale
sprig check protocol.yml  # validate a spec
```

Bonsai targets also need [bonsai.sgen](https://github.com/bonsai-rx/sgen) for the C# payload classes; `sprig generate` says how to install it when it is missing, and still writes the Python:

```sh
# .NET 8 SDK or newer, then in your repository:
dotnet new tool-manifest
dotnet tool install bonsai.sgen --version 0.9.0
```

Without a build step: `fip = sprig.load("protocol.yml")` gives the same module in memory.

## Python

```python
from sprig import Server, RpcFault, connect
from sprig.transports import ZmqServerTransport
from examples.fip.fip import AlreadyRunning, FipProtocol, StartReply, StartRequest

server = Server(FipProtocol)

@server.handle(FipProtocol.start)
async def start(request) -> StartReply:
    if running:
        raise RpcFault(AlreadyRunning(session_id=current))
    return StartReply(session_id="s1")

await server.start(ZmqServerTransport())                # ports from the spec

async with await connect("zmq://rig", FipProtocol) as fip:
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    if reply.error:                                      # errors are values, like HTTP
        print(reply.error.code)
    session = reply.raise_from_error().session_id        # or raise RemoteError
    async for event in fip.listen(FipProtocol.frames):
        print(event.seq, event.timestamp, event.payload.fps)
```

Handlers, payloads and replies are typed for mypy/pyright. Python names are snake_case (`frame_rate_hz`, `FipProtocol.led_power`); the wire carries the spec's PascalCase names (`FrameRateHz`, `LedPower`). A client without the generated code uses `client.module`, built from the server's manifest.

## Bonsai

```text
CreateFipProtocolServer -> ResourceSubject (Fip)
SubscribeSubject (Fip) -> Parse (Type = Start) -> Reply { ... -> StartReply }      <- Fip (last input)
SubscribeSubject (Fip) -> Parse (Type = LedPower) -> SetLed -> Publish (Heartbeat) <- Fip
CreateBehaviorProtocolClient -> ResourceSubject (Behavior)
Timer -> MakeEmpty -> Request (Start) -> RaiseFromError -> ...                    <- Behavior
SubscribeSubject (Fip) -> Record (Path = D:\sessions)
```

`Parse` subscribes to a server or client; `Reply` (nested) answers parsed requests concurrently; `Request` emits replies with `Error`, and `RaiseFromError` turns an error into an exception; `Publish` sends on a channel; `Record` writes a recording. Wrong types and wiring fail at build time. See [Bonsai operators](https://github.com/bruno-f-cruz/sprig/blob/main/docs/knowledge/codegen/bonsai-operators.md).

## Built in, on both sides

- `Lifecycle` started/stopping from servers, `lost` from clients after 3 missed heartbeats; heartbeat status re-sent every period.
- Every request gets exactly one response; `server_stopped` when a server stops first; clients never queue for an absent server.
- Servers check requests against the spec's schemas; clients check the server's protocol and major version.
- An internal table of live clients.
- Recordings: `protocol.yml`, `session.json`, `rpc.jsonl`, one JSONL file per channel; `sprig.open_recording(path)` reads them typed from their own spec, from Python or Bonsai.

## Repository

| Path | Contents |
|---|---|
| `src/sprig/` | spec loader, generator and CLI, runtime, transports, recording |
| `dotnet/src/` | `Sprig` and `Bonsai.Sprig` (net472, net8.0) |
| `dotnet/tests/` | MSTest suite; `Sprig.Interop`, the host the Python interop tests drive |
| `examples/` | FIP and behavior specs, generated modules, `examples/bonsai/` workflows and `Extensions` |
| `tests/` | pytest: spec, golden files, runtime, recording, Python <-> Bonsai |
| `scripts/` | `demo.ps1` (Bonsai FIP server + keyboard client), `regenerate.ps1` |
| `spec.md` | the protocol specification |
| `.bonsai/` | Bonsai 2.9.1 environment for the examples |
| `docs/knowledge/` | architecture notes |

```sh
uv sync --all-extras && dotnet tool restore
uv run sprig generate && dotnet build dotnet/Sprig.slnx
uv run pytest && uv run pytest -m interop && dotnet test dotnet/Sprig.slnx
.bonsai/setup.cmd && scripts/demo.ps1        # the example in the Bonsai editor with a keyboard-driven Python client
```

See [build and run](https://github.com/bruno-f-cruz/sprig/blob/main/docs/knowledge/workflows/build-and-run.md), [testing](https://github.com/bruno-f-cruz/sprig/blob/main/docs/knowledge/workflows/testing.md), [packaging](https://github.com/bruno-f-cruz/sprig/blob/main/docs/knowledge/workflows/packaging.md). License: MIT.
