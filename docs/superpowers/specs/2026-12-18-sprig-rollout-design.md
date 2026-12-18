# sprig rollout: first real protocols in VrForaging and FIP

Date: 2026-12-18. Status: draft for review.

## Intent

The hand-written "message protocol" in aind-behavior-services and Bonsai.AllenNeuralDynamics was meant to give
experiment repos a base for their own protocols. It turned out hard to scale and to document, and no experiment
repo uses it. sprig replaces it: each repo writes a YAML spec and generates typed Python and Bonsai code from it.

This rollout puts sprig into real use for the first time, with the smallest useful protocol: **Start** and **Stop**
for the VrForaging behaviour workflow and the FIP photometry workflow, called from the experiment launcher in
Aind.Experiment.VrForaging. Along the way it fixes what that real use needs from sprig and retires the old protocol.

## Goals

- VrForaging and FIP each serve a sprig protocol with `Start` and `Stop`, generated from a spec in their own repo.
- The experiment launcher can start both workflows from Python, behind an operator prompt, and learns whether each
  one actually started.
- Protocol messages are recorded to the session folder with one operator, readable later from Python.
- sprig works from any Python event loop on Windows, including the one clabe creates, without user code.
- sprig's .NET side offers ZeroMQ and HTTP, selectable per server or client by address.
- A read-only ImGui monitor shows protocol traffic in Bonsai.
- The old message protocol is removed from aind-behavior-services and Bonsai.AllenNeuralDynamics.

## Non-goals

- Any operation beyond Start and Stop in this round.
- Spec imports or a shared base spec. Repos only share the naming convention.
- A protocol "log" message type. A workflow that needs one declares it in its own spec.
- A Python counterpart of the monitor.
- Aind.Behavior.JustFrames. It imports the old protocol's classes; it is left alone and will break if it upgrades
  aind-behavior-services past the release that removes them.
- An operator-facing "stop the session" prompt in the launcher (see Launcher behaviour).

## Anti-goals

- Start reporting success when the workflow did not start.
- Changing how the rig is operated by hand: the UI buttons keep working exactly as today.
- Workflows built against sprig's current Create-node properties and then edited again after the transport change.
- Logic in the launcher that every sprig user would need: event-loop handling belongs in sprig.

## Constraints

- Rigs are Windows. The experiment repo is Python 3.13; sprig supports Python 3.11+.
- clabe runs each workflow run on its own event loop, created with `asyncio.new_event_loop()` on a separate thread
  (`clabe/workflow/_run.py`), so sprig cannot choose the loop.
- Measured: pyzmq 27.3.0 raises on Windows' default (Proactor) loop unless tornado>=6.1 is installed; with tornado
  it works on 3.13 and 3.14, both directly and on a separate thread (about 470 µs per round trip, against about
  226 µs on a selector loop). pyzmq 26.0.0 does not build from source here.
- Generated C# must compile as C# 5. VrForaging targets net480 with Bonsai.Core 2.9.3; FIP targets net472 with
  Bonsai.Core 2.9.1. `BFC.Bonsai.Sprig` targets net472 and net8.0 with Bonsai.Core 2.9.1 and NetMQ 4.0.1.12.
- Both experiment repos pin bonsai.sgen 0.9.0, the version sprig is tested with.
- sprig's server timeout is one value per server (default 10 s); the client timeout is one value per client.
- Ports in use on rigs: 8090 (clabe UI), 4317 (OpenTelemetry), 5556/5557 (FIP's old ZeroMQ hook, being removed).
- Aind.Experiment.VrForaging pins VrForaging and FIP as submodules; the launcher work branches from
  `feat-add-open-ephys`, which rewrote the `acquire` step.

## Approaches considered

**Who calls Start and Stop.**
(a) The Python launcher, alongside how it already starts and stops Open Ephys. (b) The VrForaging workflow calling
FIP from Bonsai. (c) A separate UI. Chosen: (a). It already owns ordering and failure handling; (b) would hide the
dependency from the launcher and bypass its error handling.

**Windows event loop.**
(a) Add tornado as a sprig dependency, which is pyzmq's own supported fallback, plus an optional `sprig.run()` that
uses the faster selector loop for plain scripts. (b) Write sprig's own selector thread. (c) Set the event-loop
policy when sprig is imported. Chosen: (a). (b) duplicates tested code; (c) has no effect under clabe and the
policy API is deprecated in Python 3.14.

**Transports in .NET.**
(a) Bonsai.Sprig references both transports; the address on the Create node (`zmq://…` or `http://…`) picks one,
and a server can take several. (b) One Bonsai package per transport, each providing a transport node. Chosen: (a),
by the owner. Non-Bonsai .NET users still get the split packages (`BFC.Sprig`, `BFC.Sprig.ZeroMQ`,
`BFC.Sprig.Http`) and take only what they need.

**When Start replies.**
(a) As soon as the button press is published. (b) Once the workflow is actually running, with a timeout and a
declared error. Chosen: (b), by the owner: with (a) the caller cannot tell a start that was silently ignored
(FIP drops a start when cameras or ROIs are not ready) from one that worked.

**What Start does in VrForaging.**
One UI press only arms the start (`WaitingToStart`); a second press, or `WaitToStartDuration` running out, starts
it. Chosen by the owner: Start behaves like a double press and goes straight to starting.

**Monitor technology.** WinForms or ImGui. Chosen: ImGui, following the owner's current
AllenNeuralDynamics.Core.Design pattern (a combinator drawn on the Bonsai.ImGui frame tick).

## Design

### The protocols

One spec per repo, following the convention: operations are verbs, types are `<Operation>Request` and
`<Operation>Reply`.

| | VrForaging | FIP |
| --- | --- | --- |
| Protocol name | `VrForaging` | `Fip` |
| C# namespace | builder's choice, distinct from `AindVrForagingDataSchema` | `AindPhysiologyFip.Protocol` |
| Spec and `sprig.toml` | repo root | repo root |
| Generated Python | inside the repo's Python package, importable as `<package>.protocol` | same |
| Generated C# | `src/Extensions` | `src/Extensions` |
| Default ports | distinct from FIP and from 8090, 4317, 5556, 5557 | distinct from VrForaging and the same list |

Operations in both:

- `Start`: request `StartRequest` (no fields yet), reply `StartReply` (no fields yet).
  Errors `AlreadyRunning` and `StartTimedOut`.
- `Stop`: request `StopRequest`, reply `StopReply` (no fields yet). Error `NotRunning`.

Named empty types, not `Empty`, so fields can be added later as a minor version.

### Server behaviour

Each workflow creates its server, publishes it as a resource subject, and answers `Start` and `Stop` with
`Parse` and `Reply`. The buttons stay and keep working.

**VrForaging Start.** If the experiment is already past `NotStarted`, raise `AlreadyRunning`. Otherwise publish
what a double press of the start button produces, so the workflow goes straight to `StartCommand` without waiting
for `WaitToStartDuration`. Then wait for `StartTask` on `ExperimentCommand` (after textures and cameras are ready,
`StartLoggers`, and the 3 s logging delay) and reply. If `StartTask` does not arrive within a wait time exposed as
a workflow property, raise `StartTimedOut`.

**FIP Start.** If the experiment is already running, raise `AlreadyRunning`. Otherwise subscribe to
`StartExperiment`, then publish `StartExperimentShortcut` (what the button publishes). Reply when
`StartExperiment` arrives. If it does not arrive within the wait time (cameras not ready, invalid ROIs), raise
`StartTimedOut`.

**Stop, both.** If not running, raise `NotRunning`. Otherwise publish what the stop button produces
(`StopExperiment` button command in VrForaging; `EndExperiment` in FIP) and reply right away. Do not wait for
shutdown: stopping ends the workflow, and the server answers anything still waiting with `server_stopped`.

**Timeouts.** The workflow's start wait must be shorter than the server timeout set on the Create node, and the
server timeout shorter than the launcher's client timeout, so the caller always receives the declared error and
not a bare timeout. The defaults (10 s) are too short for VrForaging's start chain.

### Recording

Each workflow records its protocol with sprig's `Record` into the session folder: `{LoggingRootPath}/behavior` in
VrForaging and `{LoggingRootPath}/fib` in FIP, inside each repo's existing logging gate (VrForaging:
`StartLoggers` to `StopLoggers`; FIP: `StartLogging`). Recording begins after the Start message; the owner accepted
that. The folder comes from a new form of `Record` that takes it as an input (sprig change S2), not from a property
set at design time.

### Launcher behaviour

A helper in the experiment repo, used from `acquire` inside the existing Open Ephys recording block:

1. Launch the Bonsai apps as today.
2. Wait until each server answers (connect retry with Describe; overall deadline; fail fast if the Bonsai process
   exits first).
3. Ask the operator once whether to start both.
4. Send `Start` to FIP, wait for its reply, then send `Start` to VrForaging. A declared error stops the sequence
   and goes to the operator through clabe's existing failure handling.
5. The operator ends the session with the Bonsai buttons, as today. If the launcher fails or is cancelled while a
   workflow is still running, it sends `Stop` (VrForaging, then FIP), best-effort, without hiding the original
   error.

If the operator declines in step 3, nothing is sent and the buttons work as today.

**Which launcher workflows** (call made while writing; check): the helper works over whichever sprig-enabled apps
a workflow launches, so every variant of `acquire` uses it (`vr-foraging`, `vr-foraging-fip`, `vr-foraging-ephys`,
with or without Open Ephys) and so does the FIP-only `fip` workflow. `fip-photobleaching` and `calibration` run
other Bonsai workflows with no server and are unchanged. With a single app, the prompt and sequence cover that app
alone.

**Retrying** (call made while writing; check): on a retry, `AlreadyRunning` counts as success, so retrying after
fixing the cause (for example, drawing FIP's ROIs) never restarts a workflow that already started.

**Partial start** (owner: a launcher policy, can change later): if FIP started and VrForaging then fails to start,
FIP is left running and the failure goes to clabe's existing prompt (Retry, Continue without, Stop all). This lives
entirely in the experiment repo, so changing it later touches nothing else.

### sprig changes

- **S1 Event loop:** add `tornado>=6.1`, raise to `pyzmq>=27`, suppress pyzmq's Proactor warning inside the ZeroMQ
  transport, add `sprig.run()` (selector loop on Windows via `asyncio.Runner(loop_factory=…)`). Add a test that
  runs a round trip on a Proactor loop created on a separate thread. Remove the policy line from
  `tests/conftest.py`, the examples and the docs.
- **S2 Record folder input:** a form of `Record` that takes the endpoint and the folder together; a new folder
  replaces the running recording. Same layout as today.
- **S3 Transport split:** protocol logic in `BFC.Sprig` behind server and client transport interfaces; NetMQ code
  in `BFC.Sprig.ZeroMQ`. Generated Create nodes take addresses (`zmq://*:5555`); a server may take several.
  All existing tests pass before HTTP is added.
- **S4 Dev release:** make `test_server_stopped_answers_a_request_not_yet_read` deterministic (it failed the
  2026-12-06 release run), then publish `0.1.0-dev2` to PyPI and NuGet so downstream repos can install it.
- **S5 sgen:** sprig installs its pinned bonsai.sgen into a private per-version folder on first use and always uses
  it, ignoring the repo's tool manifest.
- **S6–S7 HTTP:** a plain, generic HTTP transport: `BFC.Sprig.Http` with an `HttpListener` server (routes and
  event streams exactly as in spec section 10.2) and an `HttpClient` client with event-stream reconnect; no
  third-party dependencies. The owner confirmed rigs can run with admin rights or register a URL reservation once,
  so `HttpListener` is used as is; a non-localhost address without either fails with an error that names the
  `netsh http add urlacl` command, and the docs state the requirement. Interop tests run on both transports, plus
  one server on both at once.
- **S8–S9 Monitor:** make the server and client `Tap` hook public; add a `Monitor` operator that emits one entry
  per message (direction, kind, name, id or sequence, arrival time, JSON). New `Bonsai.Sprig.Design` package with an
  ImGui monitor combinator (frame tick plus endpoint) modelled on `SoftwareEventVisualizer`: table, text and
  kind/name filters, Live/Paused, Clear, Follow, JSON detail pane with Copy, request–reply pairing with latency.
  Depends on `Bonsai.ImGui.Design` only, so it takes the AIND theme when placed in an `ImGuiPanel`. Headless test.
- **S10 Docs:** naming convention, placing `Record`, getting-started updated for the event-loop change.

### FIP's old ZeroMQ hook

Removed: the "ZeroMQ" groups in `Hardware.bonsai` and `OperationLogic.bonsai`, the `Networking` and
`ZmqConnection` rig classes and the `networking` field, the `Bonsai.ZeroMQ` package. Schema, generated C# and
example rig JSON regenerated. NetMQ and AsyncIO stay (sprig needs them). This breaks old rig JSON files that carry
`networking`; nothing in the experiment repo uses those fields.

### Removing the old protocol

- aind-behavior-services: delete `message_protocol.py`, `schema/message_protocol.json`,
  `tests/test_message_protocol.py`, `docs/api/message_protocol.md`; drop the generator entry
  (`src/_generators/json_schema.py`), the nav entry and the knowledge-doc mentions. Keep `SgenNamespace`.
  Minor release (breaking).
- Bonsai.AllenNeuralDynamics: delete the `AllenNeuralDynamics.AindBehaviorServices.MessageProtocol` project and its
  solution entry; update `AGENTS.md` and `docs/articles/releasing.md`. Unlisting or deprecating the NuGet package is
  a manual step for an org owner.

## Stages

Each stage ends in pull requests the owner reviews before the next stage starts.

| Stage | Contents | Review point |
| --- | --- | --- |
| 1. sprig groundwork | S1, S2, S3, S4, docs for these | sprig PR; `0.1.0-dev2` published |
| 2. Workflow servers | VrForaging spec, server, Record; FIP hook removal, spec, server, Record; on branches, not released | one PR per repo, plus a manual run where a Python script starts and stops each workflow |
| 3. Launcher and trial | experiment-repo helper, wiring into `acquire`, tests, `clabe check`; submodules on the stage 2 branches | experiment-repo PR, then a trial on a rig |
| 4. sprig additions | S5, S6–S7 (HTTP), S8–S9 (monitor), remaining docs | sprig PR(s) |
| 5. Release and cleanup | sprig 0.1.0; VrForaging 1.5.0; FIP 0.6.0; experiment repo pinned to those tags; old protocol removed from both shared repos | release PRs |

## Calls made while writing (check these)

- **Dependency:** `sprigpy` is a core dependency of both experiment packages, because the generated `protocol`
  module imports it. On the stage 2–3 branches they depend on `0.1.0.dev2` (a pre-release the experiment repo opts
  into); the stage 5 releases depend on sprig 0.1.0, which is released first.
- **Monitor and HTTP in the released workflows:** not in this rollout. The VrForaging and FIP releases in stage 5
  only move to sprig 0.1.0. Adding a monitor panel or switching to HTTP is a later change per workflow (a new
  package entry and a node, or an address).
- **Data contract:** protocol recordings are not added to the VrForaging or FIP data contracts, mappers or QC in this
  rollout. `sprig.open_recording` reads them; a contraqctor reader is a later step.
- The launcher workflows and retry behaviour under Launcher behaviour.

## Left to the builder

- The C# namespace for VrForaging, the exact ports, and the start wait and timeout values (within the ordering
  above).
- How the double press is produced in VrForaging (two button commands, or publishing `StartCommand` the way the
  second press does), as long as the result matches a double press.
- How "already running" is detected in each workflow.
- Whether `sprig generate` is called through sprig's Python API or as a command from each repo's regenerate step.
- Internal structure of the transport interfaces and the monitor, following the patterns named above.
