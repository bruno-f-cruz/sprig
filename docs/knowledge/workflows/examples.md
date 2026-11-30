---
type: Reference
title: Example protocols and workflows
description: FipProtocol (served by a Bonsai workflow) and BehaviorProtocol (served by Python), the Bonsai example folder, and the demos that use them in both directions.
resource: examples/
tags: [examples, fip, behavior, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

- `examples/fip_protocol.py`: `FipProtocol` - `start` (error `AlreadyRunning`), `stop` (error `NotRunning`), `measure` (slow; shows concurrent replies), retained `state`, `frames`, client-to-server `led_power`.
- `examples/behavior_protocol.py`: `BehaviorProtocol` - `start`, `stop` (error `TaskNotRunning`), retained `state`, `trial`. Served by Python (`scripts/servers.py`, `scripts/behavior_server.py`).

## examples/bonsai

Laid out like Aind.Behavior.VrForaging: workflows next to an `Extensions` folder and `Extensions.csproj`, environment in `.bonsai/`.

| File | Contents |
|---|---|
| `fip_server.bonsai` | `CreateFipProtocolServer` -> `ResourceSubject(Fip)`; `Parse(Start)`, `Parse(Stop)`, `Parse(Measure)` each -> `Reply` (second input: `Fip`); `Parse(LedPower)` -> `SetLed` -> `Publish(Heartbeat)`; timers publishing state and frames (heartbeat and lifecycle come from the server) |
| `behavior_client.bonsai` | `CreateBehaviorProtocolClient` -> `ResourceSubject(Behavior)`; `Parse` for trial, state and lifecycle; timed `Request(start)`, `Request(stop)`, and a second `stop` that raises `TaskNotRunning` |
| `Extensions/Rig.cs` | `SimulatedCamera`, `TryStart`/`TryStop` with accepted/rejected branches, `Measure` (replies after `duration_s`), heartbeat/state/frame makers, `Print` |

`scripts/demo_bonsai.py` sends three overlapping `measure` requests and checks that they come back in completion order, in the time of the longest.

Both `.bonsai` files are written by `BonsaiHost export` from the graphs the demos run.

`scripts/demo_bridge.py` runs FIP and behavior for a session, reimplementing the heartbeat plus "Start"/"End" bridge in Aind.Experiment.DynamicForaging `apps/zeromq_app.py`.

See [build and run](build-and-run.md).
