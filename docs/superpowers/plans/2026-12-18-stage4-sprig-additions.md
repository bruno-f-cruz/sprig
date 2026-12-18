# Stage 4: sprig additions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** sprig 0.2.0. It adds a private pinned bonsai.sgen, an HTTP transport for .NET (`BFC.Sprig.Http`), a public `Tap` and `Monitor` operator plus an ImGui monitor (`BFC.Bonsai.Sprig.Design`), and an opt-in sequential `Reply`. It also clears the items parked in stages 1–2: pytest timeout, ruff-quiet generated Python, a public `sprig.generate`, stop-timing wording, and `server_stopped` for requests that arrive during the stop flush.

**Architecture:** Small independent fixes come first (Tasks 1–5), then the sequential `Reply` (Task 6), then S5 (Task 7), HTTP (Tasks 8–9), the monitor (Tasks 10–11) and the release (Task 12). HTTP plugs into the stage 1 `IServerTransport`/`IClientTransport` interfaces and the address parser in `Bonsai.Sprig/Transports.cs`. The monitor sits on the server and client `Tap` event that `Recorder` already uses.

**Tech Stack:** Python 3.11+ (uv, pytest, pytest-timeout, ruff), C# (net472 + net8.0; `HttpListener`, `HttpClient`, Bonsai.Core 2.9.1, NetMQ 4.0.1.12, MSTest), Bonsai.ImGui.Design 0.2.0 (net472), Jinja templates.

**Spec:** `docs/superpowers/specs/2026-12-18-sprig-rollout-design.md` (S5, S6–S7, S8–S9 under "sprig changes"; stage 4 under "Stages"). Protocol: `spec.md` (sections 8, 9, 10.2). Parked items: `.superpowers/sdd/2026-12-18-stage1-sprig-groundwork/progress.md`, `.superpowers/sdd/2026-12-18-stage2-workflow-servers/progress.md`.

**Branch:** execution uses a new branch `feat/stage4` off `main` (main is at 37394a8 or later). Do not build on `feat/rollout-groundwork`.

## Global Constraints

- Python floor stays `>=3.11`. Python's public API and the wire and recording formats are unchanged except for the additions named here.
- Generated C# compiles as C# 5. Hand-written library code may use the repo's language version.
- Every package targets net472 and net8.0. Exception: `BFC.Bonsai.Sprig.Design` is net472 only, because Bonsai.ImGui.Design 0.2.0 ships net472 only.
- `BFC.Sprig.Http` has no third-party dependencies: `HttpListener` server, `HttpClient` client (net472 uses the framework `System.Net.Http` reference).
- HTTP routes, headers and status codes follow `spec.md` 10.2 exactly: `GET /describe`, `POST /rpc/{operation}`, `GET /events/{channel}` (SSE, `id:` = seq, `data:` = event message), `POST /events/{channel}` → 202. Headers are `x-sprig-id`, `x-sprig-source` and `x-sprig-seq`. Statuses: 404 `method_not_found`, 422 `invalid_params`, 409 declared, 504 `timeout`, 503 `server_stopped`, 500 `internal_error`/`no_reply`. The server sets `timestamp` on receipt. The SSE frame is byte-compatible with Python's `_sse`: `id: {seq}\nevent: {name}\ndata: {json}\n\n`.
- Do not use `HttpListener` with a workaround. A non-localhost bind without admin rights or a URL reservation fails with an error naming `netsh http add urlacl url=http://+:<port>/ user=<DOMAIN\user>`, and the docs state the requirement.
- The monitor package depends on `Bonsai.ImGui.Design` (and Bonsai.Sprig) only, so it picks up the AIND theme inside an `ImGuiPanel`.
- The sgen version stays `0.9.0` (`SGEN_VERSION`).
- Missing port: when an address has no port and the spec declares none, both runtimes throw (owner's decision). `spec.md` 10.1 is changed to say so, dropping the library defaults 5555/5556/8080.
- Stop timing: farewell, then a 500 ms flush during which the server stays connected, then close with up to 500 ms linger.
- Commits: author is the configured git user, with no co-author or tool trailers. One commit per task, with an imperative summary and no prefix tags.
- Code and docs read plainly: no speculative abstractions, no comments that restate code.
- New NuGet IDs (`BFC.Sprig.Http`, `BFC.Bonsai.Sprig.Design`) must be added to nuget.org trusted publishing before the release. Stage 2 hit a 403 on a new ID. This is a manual step for the owner, noted in Task 12.

## Review Focus

- A client calls the C# HTTP server at `http://127.0.0.1:<port>` while the server bound `http://localhost:<port>`. HTTP.sys answers 400 for the unregistered Host. Expected: it works, or fails with an error that says to use `localhost`. Decision: loopback addresses (`localhost`, `127.0.0.1`) register `http://localhost:<port>/` and also try `http://127.0.0.1:<port>/`. If HTTP.sys refuses the IP prefix with access denied (no admin rights), the listener restarts with `localhost` only and traces a warning that names `localhost`. Test in Task 8.
- A net472 `HttpClient` holding one SSE stream per channel (at least `Heartbeat` and `Lifecycle`) plus concurrent RPCs. The default 2-connections-per-host limit would make requests hang. Expected: requests keep flowing. Test in Task 9 (interop runs on net472).
- An HTTP server stops and restarts while a C# client is connected. Expected: the client reports `stopping` (not `lost`), keeps retrying quietly once per second, and sees the new `Instance` and retained values when the server returns. Test in Task 9.
- A sequential `Reply` or handler whose queued request already timed out. Expected: the handler for that request never runs (a stale Start must not execute later). Test in Task 6.
- A request that arrives in the stop flush window, on ZeroMQ and on HTTP, in Python and C#. Expected: `server_stopped` (503 on HTTP), not silence. Tests in Tasks 5 and 8.

---

### Task 1: Per-test pytest timeout

**Files:**
- Modify: `pyproject.toml` (dev group: `pytest-timeout>=2.3`; `[tool.pytest.ini_options]`: `timeout = 120`), `uv.lock`, `.github/workflows/ci.yml` (`timeout-minutes: 30` on both jobs)

- [ ] **Step 1: Add the dependency and settings.** `timeout = 120` covers the slowest interop test (client timeout 30 s plus host start). Leave `timeout_method` unset: pytest-timeout picks `thread` on Windows, which dumps stacks and ends the run instead of hanging.
- [ ] **Step 2: Verify.** Run `uv run pytest -q`. Expected: all pass. Then run a scratch test with `time.sleep(130)` (do not commit it). Expected: `Timeout (0:02:00)!` with stack dumps.
- [ ] **Step 3: Commit** "Fail a test that runs over 120 s instead of hanging CI".

### Task 2: Generated Python is skipped by linters and formatters

**Decision (one line):** emit file-level `# ruff: noqa` and `# fmt: off` rather than chasing ruff-clean output, because downstream rule sets and line lengths differ, and only suppression is clean under all of them. Checked: with both lines, a generated file passes `ruff check --select ALL` (except PGH004, which flags the blanket noqa itself) and `ruff format --check` at any line length.

**Files:**
- Modify: `src/sprig/codegen/templates/python/protocol.py.j2` (lines 2–3 become `# ruff: noqa` and `# fmt: off`, after the existing "Generated by sprig" line; drop the per-import `# noqa: F401` comments), `pyproject.toml` (remove the generated files from `extend-exclude`), regenerated `examples/*/*.py` and `tests/golden/*.py`
- Test: `tests/test_codegen.py`

- [ ] **Step 1: Write failing tests.** `test_generated_python_is_marked_generated`: the first three lines of `render_python(...)` for `tests/specs/kitchen_sink.yml` are the "Generated by sprig" line, `# ruff: noqa` and `# fmt: off`. `test_generated_python_passes_any_ruff_config`: write the kitchen-sink output to `tmp_path`, then run `ruff check --isolated --select ALL --ignore PGH004` and `ruff format --isolated --check --line-length 60` via `subprocess` (`sys.executable -m ruff`). Both must exit 0.
- [ ] **Step 2: Run them.** Run: `uv run pytest tests/test_codegen.py -k "marked_generated or any_ruff" -v`. Expected: FAIL.
- [ ] **Step 3: Change the template, run `uv run sprig generate` and `uv run pytest --update-golden`**, and drop the excludes.
- [ ] **Step 4: Verify.** Run `uv run pytest -q && uv run ruff check src scripts tests examples && uv run ruff format --check src scripts tests examples && uv run sprig generate --check`. Expected: all pass.
- [ ] **Step 5: Commit** "Mark generated Python so ruff skips it under any config".

### Task 3: Public `sprig.generate`

**Files:**
- Modify: `src/sprig/__init__.py` (export `generate`), `src/sprig/codegen/cli.py` (the CLI calls the same function), `docs/guide.md` and `docs/reference.md` ("Generating from Python" next to the `sprig generate` section), `docs/knowledge/codegen/generation.md`
- Test: `tests/test_codegen.py`

**Interfaces:**
- Produces: `sprig.generate(config: str | os.PathLike[str] = "sprig.toml", *, check: bool = False) -> int`. It takes the same options as `sprig generate [--config] [--check]` and returns the CLI's exit status (0 = written or up to date; 1 = stale, or sgen unavailable with `check`). It raises `SpecError` for a bad spec. A relative `config` resolves against the current directory, and targets resolve against the config's folder (as today). It is defined in `sprig/__init__.py` as a thin wrapper that imports `sprig.codegen.cli` lazily, so `import sprig` does not load the generator.

- [ ] **Step 1: Write failing tests.** `test_public_generate_writes_and_checks`: copy `examples/reward` and a one-target `sprig.toml` (python only) to `tmp_path`. `sprig.generate(tmp_path / "sprig.toml")` returns 0 and writes the file. `check=True` returns 0. After editing the output, `check=True` returns 1. `test_public_generate_raises_on_bad_spec`: raises `sprig.SpecError`.
- [ ] **Step 2: Run them.** Expected: FAIL (`AttributeError: generate`).
- [ ] **Step 3: Implement the wrapper and add it to `__all__`.** In the docs, replace any `sprig.codegen.cli.generate` mention with `sprig.generate` and show a three-line `regenerate.py` example.
- [ ] **Step 4: Verify.** Run `uv run pytest -q && uv run mypy src/sprig`. Expected: pass.
- [ ] **Step 5: Commit** "Add sprig.generate, the CLI's generate step as a public function".

### Task 4: Spec wording for stop timing

**Files:**
- Modify: `spec.md` section 8 "Server stop", section 9 "Stop flush" row, section 10.1 last bullet; `docs/knowledge/concepts/base-protocol.md` if it repeats the timing

- [ ] **Step 1: Rewrite the three places so they agree.** Section 8: "Answer every running request with `server_stopped`, publish `Lifecycle: stopping`, then stay connected for the stop flush (500 ms) so clients read the farewell, then close with a linger of up to 500 ms. A stop therefore takes up to about 1 s per transport." Section 9 row: `Stop flush | 500 ms, then up to 500 ms linger | fixed | delivering server_stopped and stopping`. Section 10.1: "Servers run with zero linger, and on stop close with a 500 ms linger after the flush (section 8)."
- [ ] **Step 1b: Missing port (owner's decision).** In section 10.1, replace the library-default fallback (5555/5556/8080) with: "An address without a port uses the spec's `endpoints`; if the spec declares none, the address is an error." Make Python match (raise a `ValueError` naming the address), with a test `test_address_without_port_or_spec_default_fails` in `tests/test_runtime.py`, and update the docs that mention the old defaults.
- [ ] **Step 2: Check.** Run `grep -n "500 ms" spec.md docs -r`. Every hit matches the new wording.
- [ ] **Step 3: Commit** "Spec: stop timing, and no default ports".

### Task 5: Requests that arrive during the stop flush get `server_stopped`

**Files:**
- Modify: `src/sprig/transports/zmq.py` (`ZmqServerTransport.stop`), `src/sprig/transports/http.py` (`call`: answer at once when `self._stopping`), `dotnet/src/Sprig/RpcServer.cs` (`OnMessage`), `dotnet/src/Sprig.ZeroMQ/ZmqServerTransport.cs` (`CloseNow`), `spec.md` section 8 (add "Requests that arrive during the flush also get `server_stopped`.")
- Test: `tests/test_runtime.py`, `dotnet/tests/Sprig.Tests/RuntimeTests.cs`

Behaviour:
- Python ZeroMQ: after draining the unread requests, replace `await asyncio.sleep(FLUSH_MS / 1000)` with a loop that runs for `FLUSH_MS`, polls the router and answers every `request` with `server.stopped_error(id, name)`. It ignores notifications.
- Python HTTP: `call()` checks `self._stopping` before dispatching and returns 503 with `stopped_error`.
- C#: `RpcServer.OnMessage` answers a `Request` (including `Describe`) with `server_stopped` once `disposed == 1`, through `transport.SendReply`. It drops notifications. `ZmqServerTransport.CloseNow` keeps the poller running through `Thread.Sleep(flush)` so it still reads and drains. Order: farewell → flush with poller running → `MarkClosed` → `poller.Stop()` → linger → dispose. Keep the `sendGate` and dispose-race guarantees from 65ba8ca.

- [ ] **Step 1: Write failing tests.**
  - Python: `test_request_during_stop_flush_gets_server_stopped`. Start a server on free ports, start `server.stop()` as a task, wait until a raw DEALER has seen `Lifecycle: stopping` (or 100 ms), send a raw `request`, and assert a reply with `payload.code == "server_stopped"` within 2 s.
  - Python HTTP: `test_http_request_during_stop_gets_503`. Same timing: POST `/rpc/<op>` during stop and assert 503 with code `server_stopped`.
  - C#: `RuntimeTests.RequestDuringStopFlushGetsServerStopped`. Call `server.Dispose()` on a background task, send a raw NetMQ DEALER request 100 ms later, and assert `server_stopped`.
- [ ] **Step 2: Run them.** Run `uv run pytest tests/test_runtime.py -k "stop_flush or during_stop" -v` and `dotnet test dotnet/Sprig.slnx --filter RequestDuringStopFlush`. Expected: FAIL (no reply; timeout).
- [ ] **Step 3: Implement** as described above.
- [ ] **Step 4: Run the new tests 20 times on both stacks**, then the full suites. Run `uv run pytest tests/test_runtime.py -k "stop" --count 20` (or a loop) and `dotnet test dotnet/Sprig.slnx -f net8.0` / `-f net472`, then `uv run pytest -m interop -q`. Expected: all pass, and `test_server_stopped_answers_a_request_not_yet_read` stays green.
- [ ] **Step 5: Commit** "Answer requests that arrive during the stop flush with server_stopped".

### Task 6: Sequential `Reply` (design approved by the owner)

**Proposal:** `Reply` gets `public bool Sequential { get; set; }`, default `false`, described as "Run one request at a time: the next request's workflow starts only after the previous one replied." Requests queue in arrival order. The server timeout still counts from arrival. A queued request that the server already answered (timeout, server_stopped) is skipped, never run. Python gets the matching per-operation option, `server.handle(op, sequential=True)`, because it is about ten lines (an `asyncio.Lock` per operation). It keeps the two runtimes symmetric: one Bonsai `Reply` serves one operation, and so does one Python handler.

**Why:** concurrent handlers both read state before either acts, so a "refuse if already starting" guard cannot work. Seen in FIP (two `StartReply`). VrForaging avoided it only by hopping presses to the render thread.

**Files:**
- Modify: `dotnet/src/Bonsai.Sprig/Operators.cs` (`Reply.Sequential`; `Reply.Build` passes it; `ReplyOps.Process(..., bool sequential)`; `EndpointOps.WithEndpoint` gains a `bool sequential` parameter that uses `Select(...).Concat()` instead of `SelectMany`; update the `Reply` copy-constructor remark), `dotnet/src/Sprig/Messages.cs` (`IRpcCall.IsOpen`), `dotnet/src/Sprig/RpcServer.cs` (backs `IsOpen` with `pending`), `src/sprig/server.py` (`handle(..., *, sequential: bool = False)`, a lock per operation, and the timeout covering lock wait plus handler)
- Test: `dotnet/tests/Sprig.Tests/OperatorTests.cs`, `tests/test_runtime.py`

**Interfaces:**
- Produces: `bool IRpcCall.IsOpen { get; }`, which is true while the request awaits its one response. `Reply.Sequential`. `Server.handle(operation, *, sequential: bool = False)`.

- [x] **Step 0: Owner sign-off:** approved as proposed, including the Python option, the timeout counting from arrival, and skipping stale queued requests.
- [ ] **Step 1: Write failing tests.**
  - C# `ReplySequentialRunsOneAtATime`: three concurrent requests; the handler records start and end and delays 200 ms. Assert no overlap and all three replied.
  - C# `ReplySequentialSkipsTimedOutRequests`: server `Timeout` 300 ms, handler 400 ms, two requests. Both get `timeout`, and the handler ran once.
  - C# `ReplyIsConcurrentByDefault`: overlap observed.
  - C# `ReplySequentialSurvivesSaveAndLoad`: serialize a workflow with `Sequential = true` through `ElementStore`/the Interop exporter and reload it; the property is true.
  - Python `test_sequential_handler_runs_one_at_a_time` and `test_sequential_queue_wait_counts_toward_timeout` (`timeout=0.3`, handler sleeps 0.4, two calls → both `timeout`, call count 1).
- [ ] **Step 2: Run them.** Expected: FAIL (no property or parameter).
- [ ] **Step 3: Implement.** Before running a queued call, if `!call.IsOpen`, complete without running the handler. `Handle` already completes after its first reply (`Take(1)`), so `Concat` starts the next one only after a reply or error went out.
- [ ] **Step 4: Run the full .NET and Python suites and interop.** Expected: all pass.
- [ ] **Step 5: Commit** "Reply and server.handle can run one request at a time".

### Task 7: S5, private pinned bonsai.sgen

**Files:**
- Create: `src/sprig/codegen/sgen.py` (move `SGEN_VERSION`, `Sgen`, `run_sgen` out of `cli.py`; add the install logic)
- Modify: `src/sprig/codegen/cli.py` (use `sgen.ensure()`; drop `find_sgen`, `_listed_sgen_version`, the manifest and global lookup, and the version-mismatch warning; `SGEN_SETUP` becomes the .NET 8 SDK install hint only), delete `.config/dotnet-tools.json`, `.github/workflows/ci.yml` and `release.yml` (drop `dotnet tool restore`), `docs/getting-started.md`, `docs/knowledge/codegen/generation.md`
- Test: `tests/test_codegen.py` (or a new `tests/test_sgen.py`)

**Interfaces:**
- Produces:
  - `sgen.cache_root() -> Path`: `$SPRIG_CACHE_DIR` if set, else `%LOCALAPPDATA%\sprig` on Windows, else `${XDG_CACHE_HOME:-~/.cache}/sprig`.
  - `sgen.tool_dir() -> Path` = `cache_root() / "bonsai.sgen" / SGEN_VERSION`.
  - `sgen.ensure() -> Sgen | str`: returns the private install, installing on first use, or a reason string when `dotnet` is missing or the install failed (with dotnet's output).
- Install: `dotnet tool install bonsai.sgen --version 0.9.0 --tool-path <tool_dir>.tmp-<pid>`, then `os.replace` it to `tool_dir()`. If another process won the race, delete the temp folder and use theirs. The executable is `bonsai.sgen.exe` on Windows and `bonsai.sgen` elsewhere. The repo's tool manifest and any global install are never consulted.

- [ ] **Step 1: Write failing tests** (monkeypatch `subprocess.run` and `shutil.which`, with `SPRIG_CACHE_DIR=tmp_path`):
  - `test_sgen_installs_into_private_versioned_folder`: the recorded command is the install line above, and the result's command is `[tool_dir/"bonsai.sgen(.exe)"]`.
  - `test_sgen_reuses_existing_install`: with the executable present, no install call.
  - `test_sgen_ignores_repo_tool_manifest`: with a `.config/dotnet-tools.json` pinning 0.8.0 in the repo root, there is no `dotnet tool restore` or `tool list` call, and the private path is used.
  - `test_sgen_missing_dotnet_reason`: the reason names the .NET 8 SDK.
  - `test_generate_check_fails_when_sgen_unavailable`: keeps today's exit code 1.
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement**, delete the manifest, and edit CI and docs.
- [ ] **Step 4: Verify for real.** Run `SPRIG_CACHE_DIR=$(mktemp -d) uv run sprig generate --check`. Expected: it installs once, prints nothing stale, and exits 0. A second run does not install. Then run `uv run pytest -q`.
- [ ] **Step 5: Commit** "Install the pinned bonsai.sgen privately on first use and always use it".

### Task 8: S6, `BFC.Sprig.Http` server transport and `http://` server addresses

**Files:**
- Create: `dotnet/src/Sprig.Http/Sprig.Http.csproj` (PackageId `BFC.Sprig.Http`, net472 + net8.0, references Sprig; net472 `<Reference Include="System.Net.Http" />`), `dotnet/src/Sprig.Http/HttpServerTransport.cs`
- Modify: `dotnet/Sprig.slnx`, `dotnet/src/Bonsai.Sprig/Bonsai.Sprig.csproj` (reference Sprig.Http), `dotnet/src/Bonsai.Sprig/Transports.cs` (`http://` in `ForServer`; unsupported-scheme message), `src/sprig/codegen/templates/bonsai/operators.cs.j2` and `render.py` (the `Addresses`/`Address` descriptions name both schemes), regenerated `examples/bonsai/Extensions/*.Generated.cs` and `tests/golden/*`, `.github/workflows/release.yml` (pack check list adds `BFC.Sprig.Http`), `tests/conftest.py` and `tests/test_interop.py` (transport parameter), `dotnet/tests/Sprig.Interop/Program.cs` if `serve` needs it
- Test: `dotnet/tests/Sprig.Tests/TransportsTests.cs`, `dotnet/tests/Sprig.Tests/HttpServerTests.cs`, `tests/test_interop.py`

**Interfaces:**
- Consumes: `IServerTransport`, `IServerHost` (stage 1), and Task 5's disposed-server behaviour.
- Produces: `public sealed class HttpServerTransport : IServerTransport { public HttpServerTransport(string host, int port) }`. `host` is `*` (prefix `http://+:<port>/`), `localhost` or `127.0.0.1` (loopback: `localhost`, plus `127.0.0.1` when permitted, see Review Focus), or a host name or IP (that prefix). `Bound` = `{"http": "http://<host>:<port>"}`.
- Address rules (in `Transports.ForServer`): `http://<bind>[:<port>]`. A missing port takes the spec's `http.port`. With no spec port, it throws the same `ArgumentException` as ZeroMQ. It may be mixed with `zmq://` entries in one comma-separated list. Unknown scheme: `ArgumentException("Unsupported address 'x'. Use zmq://host:port or http://host:port.")`.
- Mapping to host calls:
  - `POST /rpc/{op}`: build a request envelope (`kind`, `name` = op, `id` = `x-sprig-id` or a new id, `source` = `x-sprig-source` or `"http"`, `timestamp` = now, `payload` = body or `{}`) and call `host.OnRequest(context, json)`. `SendReply(context, json)` writes the envelope with the status from the payload code (200 for a reply). If the client already went away, drop it with a trace warning.
  - `GET /describe`: synthesize a `Describe` request; the response body is the reply's `payload` (the manifest) only, as Python's server does.
  - `POST /events/{ch}`: build a notification (`seq` from `x-sprig-seq`), call `host.OnRequest`, return 202. `_Alive` included.
  - `GET /events/{ch}`: open an SSE stream, write `host.Retained(ch)` first if non-null, then every `SendEvent(ch, json)`.
  - An unreadable body returns 400 with no sprig envelope.
- `Close(flush, farewell)`: run the farewell (pending → 503, `stopping` on every stream), keep serving for `flush` (new requests get `server_stopped` via Task 5), end every SSE stream, then `listener.Close()`.
- An `HttpListenerException` with `ErrorCode == 5` from `Start` becomes `InvalidOperationException("Cannot listen on <prefix>: run as administrator or reserve the URL once with: netsh http add urlacl url=<prefix> user=<DOMAIN\\user>")`.

- [ ] **Step 1: Write failing tests.**
  - `TransportsTests`: `HttpServerDefaultsToSpecPort` (`"http://*"`, spec 6557 → one `HttpServerTransport`, `Bound["http"] == "http://*:6557"`), `ServerZmqAndHttpTogether` (`"zmq://*:7000?events=7001, http://localhost:7002"` → two transports), `UnknownSchemeFails` (message contains both `zmq://` and `http://`), `HttpMissingPortWithoutDefaultFails`, `UrlAclHintNamesNetsh` (the message for `http://+:7002/` contains `netsh http add urlacl url=http://+:7002/`).
  - `HttpServerTests` (C# server, raw `HttpClient` in the test): `DescribeReturnsManifest`, `RpcReplyIs200`, `DeclaredErrorIs409`, `UnknownOperationIs404`, `InvalidParamsIs422`, `TimeoutIs504`, `EventsStreamStartsWithRetained` (first SSE frame `id: <seq>\nevent: Heartbeat\ndata: {...}`), `NotificationIs202AndReachesServer`, `LoopbackIpAndLocalhostBothServed`, `StopAnswersRunningAnd503DuringFlush`.
  - Interop: parametrize the `bonsai_fip` fixture over `transport in ["zmq", "http"]` (the Bonsai server serves `http://localhost:<port>` for http). The existing FIP interop tests then run for both. Add `test_one_bonsai_server_on_zmq_and_http_at_once`: serve `zmq://*:a?events=b, http://localhost:c`, connect a Python client on each, both get a reply and the same retained `State`, and an event published once reaches both.
- [ ] **Step 2: Run them.** Expected: FAIL (types missing).
- [ ] **Step 3: Implement.** Use `GetContextAsync` in a loop with one task per context. Writes to one SSE response are serialized per stream.
- [ ] **Step 4: Run everything.** Run `uv run sprig generate --check && dotnet build dotnet/Sprig.slnx -c Release && dotnet test ... -f net472 && ... -f net8.0 && uv run pytest -q && uv run pytest -m interop -q`. Expected: all pass, interop count roughly doubled.
- [ ] **Step 5: Commit** "BFC.Sprig.Http: an HttpListener server transport, selected by http:// addresses".

### Task 9: S7, HTTP client transport with event-stream reconnect

**Files:**
- Create: `dotnet/src/Sprig.Http/HttpClientTransport.cs`
- Modify: `dotnet/src/Sprig/Transport.cs` (`IClientHost.EventChannels`), `dotnet/src/Sprig/RpcClient.cs` (implements it from the manifest's server-to-client channels, including `Heartbeat` and `Lifecycle`), `dotnet/src/Bonsai.Sprig/Transports.cs` (`http://` in `ForClient`), `tests/test_interop.py`
- Test: `dotnet/tests/Sprig.Tests/HttpClientTests.cs`, `tests/test_interop.py`

**Interfaces:**
- Consumes: `IClientTransport`, `IClientHost` (stage 1, plus `TimeSpan Timeout` from the stage 1 ruling), Task 8's server for tests.
- Produces:
  - `IReadOnlyCollection<string> IClientHost.EventChannels { get; }`.
  - `public sealed class HttpClientTransport : IClientTransport { public HttpClientTransport(string baseUrl) }`.
  - `static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1)`.
- Behaviour:
  - `Send`: `Describe` → `GET /describe`, wrapped into a reply envelope (`kind: reply`, `name: Describe`, the request's `id`) for `host.OnReply`. Other requests → `POST /rpc/{name}` with the headers, and the response body goes to `host.OnReply`.
  - Notifications → `POST /events/{name}`.
  - Skip a request if `!host.IsPending(id)` at send time. A connection failure does not retry: the client produces `timeout` at its deadline, as with an absent ZeroMQ server.
  - `OnDescribed`: open one SSE stream per `host.EventChannels`. Pass each `data:` line to `host.OnEvent`. When a stream ends or fails, reopen it after `ReconnectDelay` until disposed, logging only the first failure in a row.
  - The `HttpClientHandler` must set `MaxConnectionsPerServer = int.MaxValue` (net472 defaults to 2) and use an infinite `HttpClient.Timeout`. Per-request cancellation comes from `host.Timeout`.
- Address: `http://<host>[:<port>]`. A missing port takes the spec's `http.port`, else it throws as for ZeroMQ.

- [ ] **Step 1: Write failing tests.**
  - `TransportsTests.HttpClientDefaultsToSpecPort`.
  - `HttpClientTests` (C# client against Task 8's C# server): `CallsAndReceivesReply`, `ReceivesRetainedThenLiveEvents`, `ManyChannelsAndConcurrentRequestsDoNotStall` (5 channels open plus 20 concurrent requests all answered within 5 s; run on net472), `ReconnectsAfterServerRestart` (dispose the server, start a new one on the same port, and expect a new `Instance` in `Lifecycle` within 5 s with no `lost` before `stopping`), `NoServerGivesLocalTimeout`.
  - Interop `test_bonsai_client_drives_a_python_server` parametrized over zmq and http (Python `HttpServerTransport` on `127.0.0.1`).
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run everything** as in Task 8 Step 4. Expected: all pass on net472 and net8.0.
- [ ] **Step 4b: Python HTTP client reconnect (owner's decision).** Give `src/sprig/transports` Python HTTP client the same behaviour: reopen a dropped event stream after 1 s until closed, logging only the first failure in a row. Test `test_http_client_reconnects_after_server_restart` in `tests/test_runtime.py`: restart a Python HTTP server on the same port, and a new `Instance` arrives within 5 s.
- [ ] **Step 5: Commit** "HTTP clients reconnect their event streams" (.NET transport plus Python reconnect).

### Task 10: S8, public `Tap` and the `Monitor` operator

**Files:**
- Modify: `dotnet/src/Sprig/RpcServer.cs` and `RpcClient.cs` (`Tap` becomes `public event Action<string, JObject> Tap`, documented: "direction `in`/`out`, the message as on the wire; raised on transport threads, so handlers must return quickly; `_Alive` is not tapped"), `dotnet/src/Sprig/Messages.cs` (`IEndpoint` gains `event Action<string, JObject> Tap`), `dotnet/src/Sprig/Recorder.cs` (use the interface member if simpler)
- Create: `dotnet/src/Bonsai.Sprig/Monitor.cs`
- Test: `dotnet/tests/Sprig.Tests/OperatorTests.cs`

**Interfaces:**
- Produces, in `Bonsai.Sprig`:

```csharp
public enum MessageDirection { In, Out }
public sealed class MonitorEntry
{
    public MessageDirection Direction { get; }
    public MessageKind Kind { get; }
    public string Name { get; }
    public string Id { get; }          // requests, replies, errors; else null
    public long? Seq { get; }          // events, notifications; else null
    public DateTimeOffset ArrivedAt { get; }  // local clock when tapped
    public string Json { get; }        // the message as on the wire
}
[Description("Emits one entry per message a server or client sends or receives.")]
public class Monitor : Combinator  // Process<TEndpoint>(IObservable<TEndpoint>) where TEndpoint : class, IEndpoint
```

- `Process<TEndpoint>` is generic, so Bonsai resolves it (stage 1 lesson from `Record`). It uses `EndpointOps.Once(source)`, then `Observable.FromEvent` on `Tap`, and unsubscribes on dispose.

- [ ] **Step 1: Write failing tests.** `MonitorEmitsRequestAndReply` (one call → `In Request` then `Out Reply`, same `Id`, `Json` parses to the wire message). `MonitorEmitsEventsWithSeq`. `MonitorOnClient` (directions reversed). `MonitorStopsOnDispose` (no entries after dispose). `MonitorSubscriberExceptionDoesNotBreakServer` (a throwing subscriber; the next request is still answered).
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the full .NET suite.** Expected: all pass.
- [ ] **Step 5: Commit** "Make Tap public and add a Monitor operator: one entry per message".

### Task 11: S9, `BFC.Bonsai.Sprig.Design` ImGui monitor

**Files:**
- Create: `dotnet/src/Bonsai.Sprig.Design/Bonsai.Sprig.Design.csproj` (PackageId `BFC.Bonsai.Sprig.Design`, net472 only, references Bonsai.Sprig and `Bonsai.ImGui.Design` 0.2.0 only; add `EnableWindowsTargeting` if the Linux pack in `release.yml` needs it), `MonitorLog.cs` (bounded buffer, filters, request–reply pairing, latency; no ImGui), `MonitorLogView.cs` (ImGui drawing), `MonitorVisualizer.cs` (combinator)
- Create: `dotnet/tests/Bonsai.Sprig.Design.Tests/` (net472, x64, MSTest; copy `HeadlessImGui.cs` from `Bonsai.AllenNeuralDynamics/tests/AllenNeuralDynamics.Core.Design.Tests/`)
- Modify: `dotnet/Sprig.slnx`, `.github/workflows/ci.yml` (the `-f net8.0` test step must skip the net472-only test project, e.g. a filter or a separate `dotnet test` for it), `release.yml` (pack check list adds `BFC.Bonsai.Sprig.Design`)

**Interfaces:**
- Consumes: Task 10's `MonitorEntry` and `Monitor`.
- Produces: `public class MonitorVisualizer` with `[Combinator]`, `Capacity` (int, default 1000, min 1) and `Visible` (bool, default true). Its method is `IObservable<Unit> Process<TTick, TEndpoint>(IObservable<TTick> frames, IObservable<TEndpoint> endpoints) where TEndpoint : class, IEndpoint`, modelled on `AllenNeuralDynamics.Core.Design.SoftwareEventVisualizer`: entries are recorded always and drawn on each frame tick. `MonitorLog` has `Add(MonitorEntry)` (thread-safe; Tap runs on transport threads), `Clear()`, `bool Paused`, `string TextFilter`, kind and name filter sets, `IReadOnlyList<Row> Visible()`, and `TimeSpan? Latency(Row)` (reply or error matched to its request by `Id`).
- View: a table (time, direction, kind, name, id/seq, latency), a text box plus kind and name filters, Live/Paused, Clear, Follow (auto-scroll), and a JSON detail pane for the selected row with Copy. Paused freezes the view and keeps recording. Colors come from the ImGui style only (no hard-coded theme).

- [ ] **Step 1: Write failing tests.** `MonitorLogTests`: `PairsReplyWithRequestAndMeasuresLatency`, `ErrorPairsLikeReply`, `FiltersByKindNameAndText`, `PausedFreezesViewButKeepsRecording`, `ClearEmptiesLog`, `CapacityDropsOldest`. `MonitorVisualizerTests` (headless ImGui): `DrawsOnEachTick` (3 ticks → 3 notifications, no ImGui errors), `NoIdConflicts` (`FindIdConflicts` empty with 50 entries and a selection).
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement.** Add an example workflow `examples/bonsai/monitor.bonsai` (FIP server plus `ImGuiPanel` with `MonitorVisualizer`) if the Interop exporter can produce it; otherwise describe it in docs only.
- [ ] **Step 4: Verify.** `dotnet build`, the Design tests (x64), the full .NET suite on both frameworks, and `dotnet pack` producing five `.nupkg` files (four on net472 + net8.0, Design on net472). Expected: all pass. Then load the monitor in the Bonsai editor once (`.bonsai/Bonsai.exe`) and note the result in the report.
- [ ] **Step 5: Commit** "BFC.Bonsai.Sprig.Design: an ImGui monitor for protocol traffic".

### Task 12: Docs and release 0.2.0

**Files:**
- Modify: `dotnet/Directory.Build.props` (default `Version` 0.2.0), `docs/knowledge/log.md` (a 0.2.0 entry dated on release day: private sgen, HTTP for .NET, Monitor/Tap, ImGui monitor, Sequential Reply, `sprig.generate`, generated-file markers, stop-flush replies, pytest timeout), `README.md` (packages list; HTTP address example), `docs/guide.md` (HTTP addresses and the `netsh http add urlacl` requirement; `localhost` vs loopback IP; `Sequential`; Monitor and the ImGui panel), `docs/reference.md` (packages `BFC.Sprig.Http` and `BFC.Bonsai.Sprig.Design`; `Reply.Sequential`; `Monitor`; `MonitorVisualizer`; `sprig.generate`), `docs/getting-started.md` (no sgen install step, only the .NET 8 SDK), knowledge pages `transports/http.md`, `codegen/bonsai-operators.md`, `codegen/csharp-runtime.md`, `codegen/generation.md`, `workflows/packaging.md` (five NuGet IDs; trusted-publishing note), `workflows/testing.md` (timeout; HTTP interop; Design tests), `.github/workflows/release.yml` header comment (six packages)

- [ ] **Step 1: Edit the pages** in the existing tone: short, concrete, no marketing.
- [ ] **Step 2: Build the docs** with the command in `.github/workflows/docs.yml` (`uv run zensical build`). Expected: no new warnings or broken links.
- [ ] **Step 3: Release dry run.** Run `release.yml` with `workflow_dispatch` and tag input `v0.2.0` (builds, publishes nothing). Expected: six packages at 0.2.0. Owner, before publishing: add `BFC.Sprig.Http` and `BFC.Bonsai.Sprig.Design` to nuget.org trusted publishing.
- [ ] **Step 4: Commit** "Docs and version for 0.2.0".
