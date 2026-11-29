---
type: Reference
title: Example protocols
description: FipProtocol (served by C#) and BehaviorProtocol (served by Python), and the bridge demo that replaces a hand-written PUB/SUB script.
resource: examples/
tags: [examples, fip, behavior]
timestamp: 2026-11-29T00:00:00Z
---

- `examples/fip_protocol.py`: `FipProtocol` with `start` (error `AlreadyRunning`), `stop`, `frames`, and client→server `led_power`. Served by C#.
- `examples/behavior_protocol.py`: `BehaviorProtocol`, served by Python.
- `scripts/demo_bridge.py` runs both, reimplementing the heartbeat plus "Start"/"End" bridge in Aind.Experiment.DynamicForaging `apps/zeromq_app.py`.

See [build and run](build-and-run.md).
