# Stage 1: sprig groundwork Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make sprig usable from VrForaging, FIP and the clabe launcher: any event loop on Windows, a transport-neutral .NET core with address-based Create nodes, `Record` with a runtime folder, and a green test suite ready for a dev release.

**Architecture:** Python gets tornado as pyzmq's Proactor fallback and a `sprig.run()` helper. The .NET protocol logic moves behind `IServerTransport`/`IClientTransport` in `BFC.Sprig`; the NetMQ code moves to a new `BFC.Sprig.ZeroMQ` project. Generated Create nodes take addresses instead of raw `tcp://` endpoints.

**Tech Stack:** Python 3.11+ (uv, pytest, pyzmq, tornado), C# (net472 + net8.0, NetMQ 4.0.1.12, Bonsai.Core 2.9.1, MSTest), Jinja templates.

**Spec:** `docs/superpowers/specs/2026-12-18-sprig-rollout-design.md` (sections "sprig changes" S1–S4, S10).

## Global Constraints

- Python floor stays `>=3.11`; dependencies become `pyzmq>=27` and `tornado>=6.1`.
- Generated C# must compile as C# 5 (`LangVersion 5` in the example project). Hand-written library code may use the repo's current language version.
- Targets stay net472 and net8.0 for every package.
- No event-loop policy calls anywhere (`set_event_loop_policy` is deprecated in 3.14).
- Wire format, recording format and the Python public API do not change, except the additions named here.
- Commits: author is the repo's configured git user; no co-author or tool attribution trailers. One commit per task, message in the repo's style (imperative summary, no prefix tags).
- Code and docs read plainly: no speculative abstractions, no comments restating code.

## Review Focus

- A client on Windows' default loop created on a non-main thread (what clabe does) must work. Test in Task 1.
- An address with no port must fall back to the spec's `endpoints` ports, on both server and client, exactly like Python's `connect("zmq://host")`. Test in Task 4.
- An unknown address scheme (`tcp://`, `foo://`) must fail at construction with a message naming the accepted schemes. Test in Task 4.
- `Record` given a new folder while recording must close the first recording before opening the second; the same folder twice must not throw when `Append` is true. Test in Task 5.
- Stopping a server while a request is in flight must still answer it with `server_stopped` after the transport split. Existing interop test covers this; it must stay green in Task 3.

---

### Task 1: Python works on any event loop

**Files:**
- Modify: `pyproject.toml` (dependencies), `uv.lock`
- Modify: `src/sprig/transports/zmq.py` (suppress pyzmq's Proactor warning)
- Create: `src/sprig/_run.py`; Modify: `src/sprig/__init__.py` (export `run`)
- Modify: `tests/conftest.py` (remove the event-loop policy lines)
- Modify: `examples/behavior/task.py`, `examples/reward/client.py`, `examples/reward/record.py`, `examples/reward/server.py`, `scripts/fip_interactive.py` (drop policy lines, use `sprig.run`)
- Test: `tests/test_runtime.py`

**Interfaces:**
- Produces: `sprig.run(main: Coroutine[Any, Any, T]) -> T`. On win32 it runs `main` on a `SelectorEventLoop` via `asyncio.Runner(loop_factory=asyncio.SelectorEventLoop)`; elsewhere `asyncio.run(main)`.

- [ ] **Step 1: Write the failing test** `test_round_trip_on_proactor_loop_in_thread` in `tests/test_runtime.py`, skipped unless `sys.platform == "win32"`: a `threading.Thread` creates `asyncio.ProactorEventLoop()`, starts a `Server` for the reward example protocol on free ports, `connect`s, invokes one operation, asserts the reply payload, closes everything; the test asserts the thread finished without exception and no `RuntimeWarning` mentioning "Proactor" was emitted (`warnings.catch_warnings(record=True)` inside the thread).
- [ ] **Step 2: Run it after removing the policy line from `tests/conftest.py`.** Run: `uv run pytest tests/test_runtime.py -k proactor -v`. Expected: FAIL with `RuntimeError: Proactor event loop does not implement add_reader`.
- [ ] **Step 3: Add `tornado>=6.1`, change `pyzmq>=26` to `pyzmq>=27`, run `uv lock`.** In `transports/zmq.py`, at module level, `warnings.filterwarnings("ignore", message="Proactor event loop does not implement add_reader", category=RuntimeWarning)`. Add `_run.py` and export `run` from `sprig/__init__.py` and its `__all__`.
- [ ] **Step 4: Run the test and the full suite.** Run: `uv run pytest -q`. Expected: all pass (interop tests skipped or passing as before).
- [ ] **Step 5: Update the five examples and the script** to `sprig.run(main())` without policy lines or now-unused imports; `uv run ruff check . && uv run ruff format --check .` passes.
- [ ] **Step 6: Commit** "Work on any asyncio loop on Windows: tornado fallback for pyzmq, sprig.run helper".

### Task 2: Deterministic server-stopped test

**Files:**
- Modify: `tests/test_runtime.py` (`test_server_stopped_answers_a_request_not_yet_read`, about line 207)

- [ ] **Step 1: Read the test and the failing CI log** (`gh run view 47603712872 --log-failed`). The test cancels transport tasks, sleeps 0.3 s, then stops the server; on CI the request is sometimes not yet queued.
- [ ] **Step 2: Replace the sleep with a condition**: wait (bounded, 5 s) until the server reports the request as received but unanswered, using whatever state the server already exposes; if none exists, poll the router socket's pending count through the transport rather than adding production API. Then call `stop()` and assert the reply code is `server_stopped`.
- [ ] **Step 3: Run it 50 times.** Run: `uv run pytest tests/test_runtime.py -k server_stopped_answers --count 50` if `pytest-repeat` is available, else a shell loop. Expected: 50 passes.
- [ ] **Step 4: Commit** "Make the server-stopped test wait for the request instead of sleeping".

### Task 3: Transport-neutral .NET core and BFC.Sprig.ZeroMQ

**Files:**
- Create: `dotnet/src/Sprig/Transport.cs` (interfaces)
- Modify: `dotnet/src/Sprig/RpcServer.cs`, `dotnet/src/Sprig/RpcClient.cs`, `dotnet/src/Sprig/Recorder.cs`, `dotnet/src/Sprig/Sprig.csproj` (drop NetMQ; `InternalsVisibleTo` the transport assemblies if needed)
- Create: `dotnet/src/Sprig.ZeroMQ/Sprig.ZeroMQ.csproj` (PackageId `BFC.Sprig.ZeroMQ`, references NetMQ 4.0.1.12 and Sprig), `ZmqServerTransport.cs`, `ZmqClientTransport.cs`
- Modify: `dotnet/Sprig.slnx`, `dotnet/src/Bonsai.Sprig/Bonsai.Sprig.csproj` (reference Sprig.ZeroMQ), `.github/workflows/release.yml` (pack list and pack check include `BFC.Sprig.ZeroMQ`)
- Test: existing `dotnet/tests/*`, `tests/test_interop.py`

**Interfaces:**
- Produces (in `BFC.Sprig`, namespace `Sprig`):

```csharp
public interface IServerTransport : IDisposable
{
    void Start(IServerHost host);                    // bind; throw InvalidOperationException on failure
    void SendReply(object peer, string json);        // peer: opaque token passed to host.OnRequest
    void SendEvent(string channel, string json);
    void Close(TimeSpan flush, Action farewell);     // run farewell on the transport's I/O thread, flush, close
    IReadOnlyDictionary<string, string> Bound { get; } // manifest "bound" entries, e.g. "zmq.rpc", "zmq.events"
}
public interface IServerHost
{
    void OnRequest(object peer, string json);        // requests, notifications, _Alive, Describe
    string Retained(string channel);                 // latest retained event JSON or null
}
public interface IClientTransport : IDisposable
{
    void Start(IClientHost host);
    void Send(string json, string requestId);        // requestId null for notifications
    void OnDescribed(IReadOnlyDictionary<string, string> bound); // ZeroMQ connects its SUB socket here
}
public interface IClientHost
{
    bool IsPending(string requestId);                // lets a transport drop stale queued requests
    void OnReply(string json);
    void OnEvent(string json);
}
```

- `RpcServer` and `RpcClient` keep their public members except constructors, which become `protected RpcServer(ProtocolInfo protocol, string name, IEnumerable<IServerTransport> transports, TimeSpan timeout, TimeSpan heartbeatPeriod)` and `protected RpcClient(ProtocolInfo protocol, string name, IClientTransport transport, TimeSpan timeout)`. A server with several transports sends every event and retained value through all of them and replies through the one a request came in on.
- `Sprig.ZeroMQ`: `public sealed class ZmqServerTransport : IServerTransport { public ZmqServerTransport(string rpcAddress, string eventsAddress) }` and `public sealed class ZmqClientTransport : IClientTransport { public ZmqClientTransport(string rpcAddress) }`, taking `tcp://` endpoints. They own the NetMQ poller thread, queues, drain, farewell-on-poller and the `CanExecuteTaskInline` guard exactly as today.

- [ ] **Step 1: Run the full .NET and interop suites on the unchanged branch and record the counts.** Run: `uv run sprig generate && dotnet build dotnet/Sprig.slnx && dotnet test dotnet/Sprig.slnx && uv run pytest -m interop -q`. Expected: all pass; note the numbers.
- [ ] **Step 2: Add `Transport.cs` and move the NetMQ code** from `RpcServer`/`RpcClient` into `Sprig.ZeroMQ`, leaving validation, pending requests and their timers, claimed ids, client liveness, sequence numbers, retained values (now strings), heartbeat, lifecycle, Describe and the `Tap` hook in the core. Generated code and tests construct `ZmqServerTransport`/`ZmqClientTransport` explicitly for now (Task 4 replaces this with addresses).
- [ ] **Step 3: Build with zero warnings introduced and run Step 1's suites.** Expected: same counts, all pass. `dotnet list dotnet/src/Sprig package` shows no NetMQ.
- [ ] **Step 4: Update `Sprig.slnx`, `Bonsai.Sprig.csproj` and `release.yml`** (pack loop and pack check list `BFC.Sprig`, `BFC.Sprig.ZeroMQ`, `BFC.Bonsai.Sprig`). Run `dotnet pack dotnet/Sprig.slnx -o artifacts` and check three `.nupkg` files, each with net472 and net8.0.
- [ ] **Step 5: Commit** "Move the .NET protocol logic behind transport interfaces; NetMQ code becomes BFC.Sprig.ZeroMQ".

### Task 4: Address-based Create nodes

**Files:**
- Create: `dotnet/src/Bonsai.Sprig/Transports.cs` (address parsing and transport factory)
- Modify: `src/sprig/codegen/templates/bonsai/operators.cs.j2` (Create nodes, constructors), `src/sprig/codegen/render.py` (docstrings that say "over ZeroMQ"), regenerated `examples/bonsai/Extensions/*.Generated.cs`, `examples/bonsai/*.bonsai` that set the old properties, `tests/golden/*`
- Modify: `dotnet/tests/*`, `dotnet/tests/Sprig.Interop/Program.cs`, `tests/test_interop.py` (addresses)
- Test: `dotnet/tests/Sprig.Tests/TransportsTests.cs`

**Interfaces:**
- Consumes: Task 3's transports and constructors.
- Produces: `public static class Transports` in `Bonsai.Sprig` with `IServerTransport[] ForServer(string addresses, EndpointDefaults defaults)` and `IClientTransport ForClient(string address, EndpointDefaults defaults)`, where `EndpointDefaults` carries the spec's `ZmqRpc`, `ZmqEvents`, `HttpPort` (nullable ints; HTTP unused until stage 4).
- Address rules (mirror Python):
  - Server, comma-separated list: `zmq://<bind>[:<rpc>][?events=<port>]`. Missing rpc port → spec `zmq.rpc`; missing events → spec `zmq.events`. `*` and `0.0.0.0` bind all interfaces. Maps to `tcp://<bind>:<rpc>` and `tcp://<bind>:<events>`.
  - Client: `zmq://<host>[:<rpc>]`; missing port → spec `zmq.rpc`; events port comes from the server's Describe (`bound["zmq.events"]`, `*` replaced by the host), as Python does.
  - Any other scheme → `ArgumentException("Unsupported address 'x'. Use zmq://host:port.")`. A missing port with no spec default → `ArgumentException` naming the address.
- Generated Create nodes: server property `Addresses` (string, default `zmq://*`), client property `Address` (string, default `zmq://localhost`); `RpcAddress`/`EventsAddress` are removed. `Timeout` and `HeartbeatPeriod` stay.

- [ ] **Step 1: Write failing tests** in `TransportsTests.cs`: `ServerDefaultsToSpecPorts` (`"zmq://*"` with defaults 6555/6556 → endpoints `tcp://*:6555`, `tcp://*:6556`), `ServerExplicitPorts` (`"zmq://*:7000?events=7001"`), `ServerSeveralAddresses` (`"zmq://*:7000, zmq://127.0.0.1:7100"` → two transports), `ClientDefaultsToSpecPort` (`"zmq://rig-3"` → `tcp://rig-3:6555`), `UnknownSchemeFails` (`"tcp://*:5555"` throws `ArgumentException` whose message contains `zmq://`), `MissingPortWithoutDefaultFails`.
- [ ] **Step 2: Run them.** Run: `dotnet test dotnet/Sprig.slnx --filter TransportsTests`. Expected: FAIL (type missing).
- [ ] **Step 3: Implement `Transports`, change the template**, run `uv run sprig generate`, update examples, golden files and tests to the new properties.
- [ ] **Step 4: Run everything.** Run: `uv run sprig generate --check && dotnet build dotnet/Sprig.slnx && dotnet test dotnet/Sprig.slnx && uv run pytest -q && uv run pytest -m interop -q`. Expected: all pass, counts as in Task 3 plus the new tests.
- [ ] **Step 5: Commit** "Create nodes take addresses (zmq://host:port) instead of tcp endpoints".

### Task 5: Record with a runtime folder

**Files:**
- Modify: `dotnet/src/Bonsai.Sprig/Operators.cs` (`Record`, about line 254)
- Test: `dotnet/tests/Sprig.Tests/OperatorTests.cs`

**Interfaces:**
- Produces: a second overload on `Record`: `IObservable<Tuple<IEndpoint, string>> Process(IObservable<Tuple<IEndpoint, string>> source)`. Item2 is the root folder (`Path` is ignored on this form); `Folder` and `Append` apply as today. Each new tuple disposes the previous recorder before starting the next (`Select` + `Switch` over `Observable.Using`).

- [ ] **Step 1: Write failing tests**: `RecordTakesFolderFromInput` (server, tuple with a temp folder, one request → `<temp>/<Protocol>/rpc.jsonl` has the request and reply lines), `RecordSwitchesFolder` (two tuples with different folders → both folders hold `session.json`; the first recorder is closed so its file is no longer written after the switch), `RecordSameFolderWithAppend` (same folder twice with `Append = true` → no exception, `session.json` has two runs).
- [ ] **Step 2: Run them.** Run: `dotnet test dotnet/Sprig.slnx --filter Record`. Expected: FAIL (no overload).
- [ ] **Step 3: Implement the overload.**
- [ ] **Step 4: Run the full .NET suite.** Expected: all pass.
- [ ] **Step 5: Commit** "Record can take its folder as an input alongside the endpoint".

### Task 6: Docs for stage 1

**Files:**
- Modify: `docs/getting-started.md` (remove the event-loop policy note; one sentence on `sprig.run`; install line for packages), `docs/guide.md` (new short "Naming" section: operations are verbs, types `<Operation>Request`/`<Operation>Reply`; Create node `Addresses`/`Address` with the rules from Task 4; recording with a runtime folder and where to place `Record` relative to a logging gate), `docs/reference.md` (package list: `BFC.Sprig`, `BFC.Sprig.ZeroMQ`, `BFC.Bonsai.Sprig`), `README.md` (Bonsai snippet still accurate)

- [ ] **Step 1: Edit the pages**, keeping the existing tone: short, concrete, no marketing.
- [ ] **Step 2: Build the docs.** Run: `uv run zensical build` (or the command in `.github/workflows` for docs). Expected: no warnings about missing pages or broken links introduced.
- [ ] **Step 3: Commit** "Docs: any event loop, addresses on Create nodes, naming, Record with a runtime folder".
