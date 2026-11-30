---
type: Reference
title: Example protocols and workflows
description: The FIP spec (served by a Bonsai workflow) and the behavior spec (served by Python), the generated modules, the Bonsai example folder, and the demos that use them in both directions.
resource: examples/
tags: [examples, fip, behavior, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

| Spec | Generated | Contents |
|---|---|---|
| `examples/fip/protocol.yml` (ports 6555/6556) | `examples/fip/fip.py`, `examples/bonsai/Extensions/FipProtocol.*.Generated.cs` | `start` (error `AlreadyRunning`), `stop` (`NotRunning`), `measure` (slow; concurrent replies), retained `state`, `frames`, client-to-server `led_power`; `Led` enum |
| `examples/behavior/protocol.yml` (7555/7556) | `examples/behavior/behavior.py`, `BehaviorProtocol.*.Generated.cs` | `start`, `stop` (`TaskNotRunning`), retained `state`, `trial`; served by `examples/behavior/task.py` |

## examples/bonsai

Laid out like Aind.Behavior.VrForaging: workflows next to `Extensions` and `Extensions.csproj` (Bonsai.Core, ComRx, Bonsai.ComRx), environment in `.bonsai/`.

| File | Contents |
|---|---|
| `fip_server.bonsai` | `CreateFipProtocolServer` -> `ResourceSubject(Fip)`; `Parse(Start/Stop/Measure)` -> `Reply` (server last); `Parse(LedPower)` -> `SetLed` -> `Publish(Heartbeat)`; timers publishing state and frames (heartbeat and lifecycle come from the server) |
| `behavior_client.bonsai` | `CreateBehaviorProtocolClient` -> `ResourceSubject(Behavior)`; `Parse` for trial, state and lifecycle; `Request(start)` -> `RaiseFromError`; `Request(stop)` -> `RaiseFromError`; a second `stop` printed as an error value, then raised |
| `Extensions/Rig.cs` | `SimulatedCamera`, `TryStart`/`TryStop` with accepted/rejected branches, `Measure`, state/frame makers, `Print` |

Both `.bonsai` files are written by `ComRx.Interop export` from the graphs the tests run.

`scripts/demo_bridge.py` runs FIP and behavior for a session, reimplementing the heartbeat plus "Start"/"End" bridge in Aind.Experiment.DynamicForaging `apps/zeromq_app.py`. See [build and run](build-and-run.md).
