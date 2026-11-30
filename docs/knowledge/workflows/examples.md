---
type: Reference
title: Example protocols and workflows
description: FipProtocol (served by a Bonsai workflow) and BehaviorProtocol (served by Python), the Bonsai example folder, and the demos that use them in both directions.
resource: examples/
tags: [examples, fip, behavior, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

- `examples/fip_protocol.py`: `FipProtocol` - `start` (error `AlreadyRunning`), `stop` (error `NotRunning`), retained `state`, `frames`, client-to-server `led_power`.
- `examples/behavior_protocol.py`: `BehaviorProtocol` - `start`, `stop` (error `TaskNotRunning`), retained `state`, `trial`. Served by Python (`scripts/servers.py`, `scripts/behavior_server.py`).

## examples/bonsai

Laid out like Aind.Behavior.VrForaging: workflows next to an `Extensions` folder and `Extensions.csproj`, environment in `.bonsai/`.

| File | Contents |
|---|---|
| `fip_server.bonsai` | `CreateFipProtocolServer`; `Reply(Operation = Start)`; `Parse(Type = Stop)` -> `Reply`; `Parse(Type = LedPower)` -> `SetLed` -> `Publish(Heartbeat)`; timers publishing heartbeat, state, frames |
| `behavior_client.bonsai` | `CreateBehaviorProtocolClient`; `Parse` for trial and state; timed `Request(start)`, `Request(stop)`, and a second `stop` that raises `TaskNotRunning` |
| `Extensions/Rig.cs` | `SimulatedCamera`, `TryStart`/`TryStop` with accepted/rejected branches, heartbeat/state/frame makers, `Print` |

Both `.bonsai` files are written by `BonsaiHost export` from the graphs the demos run.

`scripts/demo_bridge.py` runs FIP and behavior for a session, reimplementing the heartbeat plus "Start"/"End" bridge in Aind.Experiment.DynamicForaging `apps/zeromq_app.py`.

See [build and run](build-and-run.md).
