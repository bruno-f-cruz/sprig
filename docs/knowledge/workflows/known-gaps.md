---
type: Reference
title: Known gaps
description: Open work in rough priority order - Bonsai editor integration, subscription readiness, shared base types, server-side schema checks, HTTP gateway, versioning, clabe.
resource: README.md
tags: [roadmap, gaps]
timestamp: 2026-11-29T00:00:00Z
---

1. Operators have not run inside the Bonsai editor: no `.bonsai` workflow or packaging; needs `ObserveOn` so a slow handler does not block the NetMQ poller thread.
2. [ZeroMQ](../transports/zmq.md) slow-joiner: `subscribe()` should wait for an ack from the XPUB side.
3. Heartbeat and LogEntry types are regenerated per protocol namespace; ship once and reference by name.
4. C# server skips JSON Schema constraints (option: NJsonSchema against the embedded manifest).
5. HTTP for Bonsai rigs (Python gateway).
6. Versioning beyond the typed client's major check; discriminated-union payloads (sgen `x-abstract`) unexercised.
7. clabe integration: a step/app holding clients to rig servers.
