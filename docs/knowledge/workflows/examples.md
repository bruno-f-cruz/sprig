---
type: Reference
title: Example protocols
description: FipProtocol (served by a Bonsai workflow) and BehaviorProtocol (served by Python), and the demos that use them in both directions.
resource: examples/
tags: [examples, fip, behavior]
timestamp: 2026-11-30T00:00:00Z
---

- `examples/fip_protocol.py`: `FipProtocol` - `start` (error `AlreadyRunning`), `stop` (error `NotRunning`), retained `state`, `frames`, client-to-server `led_power`. Served by the BonsaiHost `serve` workflow.
- `examples/behavior_protocol.py`: `BehaviorProtocol` - `start`, `stop` (error `TaskNotRunning`), retained `state`, `trial`. Served by Python (`scripts/servers.py`); driven from Bonsai by the BonsaiHost `call-behavior` workflow.
- `scripts/demo_bridge.py` runs both for a session, reimplementing the heartbeat plus "Start"/"End" bridge in Aind.Experiment.DynamicForaging `apps/zeromq_app.py`.

See [build and run](build-and-run.md).
