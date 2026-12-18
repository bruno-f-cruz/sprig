# Stage 2: Start/Stop servers in VrForaging and FIP Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Each Bonsai workflow serves a sprig protocol with `Start` and `Stop` that act exactly like its UI buttons, replies only once the experiment is actually running, and records its protocol traffic in the session folder. FIP's old ZeroMQ hook is removed.

**Architecture:** One `protocol.yml` + `sprig.toml` per repo; `sprig generate` (called from each repo's existing `regenerate.py`) writes `protocol.py` into the Python package and two `*.Generated.cs` files into `src/Extensions`. The workflow creates the server, answers with `Parse` + `Reply`, and publishes into the same subjects the buttons use.

**Tech Stack:** Bonsai 2.9 workflows (.bonsai XML), C# Extensions (net480 / net472), sprig 0.1.0-dev2 (`sprigpy`, `BFC.Bonsai.Sprig`), uv.

**Spec:** `docs/superpowers/specs/2026-12-18-sprig-rollout-design.md` (sections "The protocols", "Server behaviour", "Recording", "FIP's old ZeroMQ hook").

**Repos (fresh clones, upstream main):**
- VrForaging: `C:\Users\bruno.cruz\orca\workspaces\Aind.Behavior.VrForaging\repo` (v1.4.2, 8295f76)
- FIP: `C:\Users\bruno.cruz\orca\workspaces\Aind.Physiology.Fip\repo` (3591371)
Branch in each: `feat/sprig-start-stop`.

## Global Constraints

- sprig version: `sprigpy>=0.1.0.dev2` (core dependency of the package that holds `protocol.py`); NuGet `BFC.Bonsai.Sprig` 0.1.0-dev2 (pulls `BFC.Sprig`, `BFC.Sprig.ZeroMQ`, NetMQ 4.0.1.12).
- Naming: operations are verbs; types `<Operation>Request` / `<Operation>Reply`; named empty request/reply types, not `Empty`.
- Errors: `Start` declares `AlreadyRunning` and `StartTimedOut`; `Stop` declares `NotRunning`.
- Ports: VrForaging `zmq: {rpc: 5600, events: 5601}`, `http: {port: 5602}`; FIP `zmq: {rpc: 5610, events: 5611}`, `http: {port: 5612}`.
- Timing: VrForaging start wait 60 s, server `Timeout` 90 s; FIP start wait 30 s, server `Timeout` 45 s. The start wait is a property on the workflow group so it can be changed without editing the graph.
- The buttons keep working unchanged.
- Generated C# compiles as C# 5; generated files are committed and checked by CI's existing regenerate + `git diff --exit-code` step.
- Commits: author is the configured git user; no co-author or tool attribution trailers; plain imperative messages.
- Workflows must stay readable in the Bonsai editor: named groups, no unexplained node soup. Copy node and XML namespace patterns from sprig's `examples/bonsai/fip_server.bonsai`, which is known to load.

## Review Focus

- Start while already running (button pressed first) → `AlreadyRunning`, and no second start sequence. Test by inspection plus the manual run in Task 6.
- Start when the workflow silently refuses (FIP: cameras not ready or ROIs invalid) → `StartTimedOut` after the wait, not a hang and not a bare server `timeout`.
- Stop before Start → `NotRunning`.
- Two Start requests in quick succession → one start, one `AlreadyRunning`.
- `Record` gets the folder at run time and Bonsai resolves the tuple overload when the server node and folder string are zipped.

---

### Task 1: VrForaging protocol, generation and dependencies

**Files:**
- Create: `protocol.yml`, `sprig.toml` (repo root)
- Modify: `src/packages/aind_behavior_vr_foraging/src/aind_behavior_vr_foraging/regenerate.py` (run sprig generation after `convert_pydantic_to_bonsai`)
- Create (generated): `src/packages/aind_behavior_vr_foraging/src/aind_behavior_vr_foraging/protocol.py`, `src/Extensions/VrForagingProtocol.Operators.Generated.cs`, `src/Extensions/VrForagingProtocol.Types.Generated.cs`
- Modify: `src/packages/aind_behavior_vr_foraging/pyproject.toml`, `uv.lock`, `src/Extensions.csproj` (`BFC.Bonsai.Sprig` 0.1.0-dev2), `.bonsai/Bonsai.config` (package and assembly entries for BFC.Bonsai.Sprig, BFC.Sprig, BFC.Sprig.ZeroMQ, NetMQ, AsyncIO and any other transitive packages), `pyproject.toml` (codespell / ruff excludes for the generated module if needed)
- Test: `src/packages/aind_behavior_vr_foraging/tests/test_protocol.py`

**Interfaces:**
- Produces: protocol `VrForaging` (namespace `AindVrForagingProtocol`), Python `aind_behavior_vr_foraging.protocol.VrForagingProtocol` with `.start` / `.stop`; Bonsai nodes `CreateVrForagingProtocolServer`, `Parse`, `Reply`, `Raise` for these types.

- [ ] **Step 1: Write `test_protocol.py`**: `test_protocol_matches_spec` loads `protocol.yml` with `sprig.load_spec` (or the API sprig exposes) and asserts operations `{"Start", "Stop"}`, Start errors `{"AlreadyRunning", "StartTimedOut"}`, Stop errors `{"NotRunning"}`, endpoints 5600/5601/5602; `test_generated_module_imports` imports `aind_behavior_vr_foraging.protocol` and checks `VrForagingProtocol.start` exists.
- [ ] **Step 2: Run it.** `uv run pytest src/packages/aind_behavior_vr_foraging/tests/test_protocol.py -v`. Expected: FAIL (no spec / module).
- [ ] **Step 3: Write `protocol.yml`** with the values in Global Constraints, `StartTimedOut` carrying `WaitedS` (number, seconds); `sprig.toml` with one `[[protocol]]` (spec, python, bonsai = `src/Extensions`, namespace). Add `sprigpy>=0.1.0.dev2` and `uv lock`. Call sprig generation from `regenerate.py` (prefer sprig's Python entry point if one exists; else run the `sprig` command with the repo root as working directory). Run `uv run vr-foraging regenerate` (or `uv run scripts/regenerate.py`).
- [ ] **Step 4: Add the NuGet reference and Bonsai.config entries.** Get the exact transitive package and assembly lines by restoring once (`.bonsai/setup.ps1` or the Bonsai package manager), not by hand-guessing.
- [ ] **Step 5: Verify.** `uv run pytest -q` passes; `dotnet build src/Extensions.csproj` (or the solution CI builds) succeeds with the generated files; re-running regenerate leaves `git diff` empty.
- [ ] **Step 6: Commit** "Add a sprig protocol with Start and Stop, generated from protocol.yml".

### Task 2: VrForaging server and recording in main.bonsai

**Files:**
- Modify: `src/main.bonsai` (new top-level group `ProtocolServer`; `Record` with the loggers)

**Interfaces:**
- Consumes: Task 1's generated nodes; subjects in `main.bonsai`: `ExperimentCommand` (BehaviorSubject of the `ExperimentCommand` enum: `NotStarted, WaitingToStart, StartCommand, StartLoggers, StartTask, EndCommand, StopLoggers, End`), `ExperimentUiButtonCommands` (button commands; `CreateButtonCommand(StartExperiment | StopExperiment)`), `LoggingRootPath`.

Behaviour (from the spec, exact):
- `Start`: if `ExperimentCommand`'s current value is not `NotStarted`, `Raise` `AlreadyRunning`. Otherwise subscribe to `ExperimentCommand` filtered for `StartTask`, then publish two `StartExperiment` button commands on `ExperimentUiButtonCommands` (the double press: the second press goes straight to `StartCommand` without waiting for `WaitToStartDuration`). Reply `StartReply` when `StartTask` arrives; if it doesn't within the group's `StartTimeout` (default 60 s), `Raise` `StartTimedOut` with `WaitedS`.
- `Stop`: if `ExperimentCommand` is `NotStarted` or `WaitingToStart`, or already `EndCommand` or later, `Raise` `NotRunning`. Otherwise publish one `StopExperiment` button command and reply `StopReply` immediately.
- Server node: `Addresses` left at its default (`zmq://*`), `Timeout` 90 s.
- `Record`: zip the server with `{LoggingRootPath}/<modality folder>` and feed the tuple form of `Record`, inside the same `StartLoggers`/`StopLoggers` gate as the other loggers. Use the modality folder name the existing behaviour logs use (find it in `Extensions/Logging.bonsai` / `AppendModalitySuffix`); `Append` true.

- [ ] **Step 1: Trace the current start and stop paths** in `main.bonsai` (ExperimentCommandLogic, the `ElementIndex` split of first/second press, `WaitToStartDuration`, the StopExperiment filter) and confirm two back-to-back `StartExperiment` commands reach `StartCommand` without the wait. Write what you found in the report.
- [ ] **Step 2: Add the `ProtocolServer` group and the `Record` chain**, copying node XML patterns from sprig's `examples/bonsai/fip_server.bonsai`.
- [ ] **Step 3: Verify the workflow loads and builds.** Run the repo's Bonsai-based test (`src/packages/aind_behavior_vr_foraging/tests/test_bonsai.py`, which needs `.bonsai/Bonsai.exe`; run `.bonsai/setup.ps1` first if missing) and open-and-build `main.bonsai` headlessly if Bonsai offers a way (e.g. a small test that deserializes and builds the workflow through `Bonsai.Expressions`); if no headless build is possible, say so in the report.
- [ ] **Step 4: Commit** "Serve Start and Stop from the workflow and record protocol messages".

### Task 3: Remove FIP's old ZeroMQ hook

**Files:**
- Modify: `src/Extensions/Hardware.bonsai` (delete the "ZeroMQ" group and the `zmq`/unused NetMQ xmlns), `src/Extensions/OperationLogic.bonsai` (delete the "ZeroMQ" group and its edges, the `zmq` xmlns), `src/packages/aind_physiology_fip/src/aind_physiology_fip/rig.py` (delete `ZmqConnection`, `Networking`, the `networking` field), `examples/example.py`, `.bonsai/Bonsai.config` (drop `Bonsai.ZeroMQ`; keep NetMQ and AsyncIO)
- Regenerate: `schema/aind_physiology_fip.json`, `src/Extensions/AindPhysiologyFip.Generated.cs`, `examples/AindPhysioFipRig.json`

- [ ] **Step 1: Delete the groups, classes, field and package entries listed above.** `StartExperimentShortcut` and `EndExperiment` stay (the UI and main.bonsai still use them).
- [ ] **Step 2: Regenerate** (`uv run fip regenerate`, then `uv run ./examples/example.py --path-seed "./examples/{schema}.json"` or the command CI uses).
- [ ] **Step 3: Verify.** `uv run pytest -q` passes; `grep -ri "zmq\|networking\|5556\|5557\|SocketRequest\|SocketResponse" src examples schema` finds nothing; `dotnet build src/Extensions.csproj` succeeds.
- [ ] **Step 4: Commit** "Remove the unused ZeroMQ start/end hook and its rig settings".

### Task 4: FIP protocol, generation and dependencies

Same as Task 1, with: protocol `Fip`, namespace `AindPhysiologyFip.Protocol`, ports 5610/5611/5612, package `aind_physiology_fip` (generated `aind_physiology_fip/protocol.py`, test `src/packages/aind_physiology_fip/tests/test_protocol.py`, regenerate hook in `aind_physiology_fip/regenerate.py`), Extensions target net472.

- [ ] **Steps 1–6 as in Task 1.** Commit "Add a sprig protocol with Start and Stop, generated from protocol.yml".

### Task 5: FIP server and recording

**Files:**
- Create: `src/Extensions/Protocol.bonsai`; Modify: `src/main.bonsai` (include it after `OperationLogic.bonsai`, and the `Record` chain with the loggers)

**Interfaces:**
- Consumes: Task 4's generated nodes; subjects `StartExperimentShortcut` (what the Start button publishes), `StartExperiment` (published by `OperationLogic.bonsai` once acquisition has really started), `EndExperiment`, `ExperimentState` or the equivalent "running" state, `StartLogging`, `LoggingRootPath`.

Behaviour (from the spec, exact):
- `Start`: if already running, `Raise` `AlreadyRunning`. Otherwise subscribe to `StartExperiment` (take one), then publish `StartExperimentShortcut`. Reply `StartReply` when `StartExperiment` arrives; if it doesn't within the group's `StartTimeout` (default 30 s) — cameras not ready or ROIs invalid make `OperationLogic` drop the shortcut silently — `Raise` `StartTimedOut` with `WaitedS`.
- `Stop`: if not running, `Raise` `NotRunning`. Otherwise publish `EndExperiment` and reply `StopReply` immediately.
- Server node: `Addresses` default, `Timeout` 45 s.
- `Record`: tuple form with `{LoggingRootPath}/fib` (confirm the modality folder FIP's loggers use), inside the `StartLogging` gate, `Append` true.

- [ ] **Step 1: Confirm how "running" is known** (ExperimentState values or StartExperiment/EndExperiment) and write it in the report.
- [ ] **Step 2: Build `Protocol.bonsai`** and the `Record` chain, patterns from sprig's `examples/bonsai/fip_server.bonsai`.
- [ ] **Step 3: Verify** as in Task 2 Step 3 (FIP's `tests/test_bonsai.py`).
- [ ] **Step 4: Commit** "Serve Start and Stop from the workflow and record protocol messages".

### Task 6: Manual check script (both repos)

**Files:**
- Create: `scripts/protocol_check.py` in each repo

- [ ] **Step 1: Write a short script** that connects to `zmq://localhost` with the repo's generated protocol (`sprig.run`), prints the Describe result, asks before sending `Start`, prints the reply or declared error, then asks before sending `Stop`. This is the stage 2 review point: the owner runs it against the real workflow on a rig.
- [ ] **Step 2: Run it against no server** and confirm it fails with a clear connection timeout rather than hanging.
- [ ] **Step 3: Commit** "Add a script to start and stop the workflow over its protocol".
