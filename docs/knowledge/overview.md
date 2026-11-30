---
type: System Overview
title: comrx overview
description: What comrx is; how one protocol.yml yields Python and Bonsai code (static and runtime), the shared wire, and the behaviors both runtimes give without user code.
resource: README.md
tags: [overview, rpc, pubsub, bonsai, yaml]
timestamp: 2026-11-30T00:00:00Z
---

comrx defines request/reply operations and pub/sub channels once, in a YAML spec (`protocol.yml`), for rigs whose parts are written in Python and Bonsai (C#). Everything else is generated from the spec.

## Dataflow

```text
protocol.yml ── load + check + normalize ──► Spec
    ├─ Python template ──► <protocol>.py           static module: pydantic models + protocol class (comrx generate)
    ├─ same template, exec'd in memory ──► module   runtime: comrx.load(spec | manifest | recording)
    ├─ C# template ──► <P>Protocol.Operators.Generated.cs   Bonsai operators, endpoint classes, protocol table
    └─ bonsai.sgen ──► <P>Protocol.Types.Generated.cs       C# payload classes
Python runtime (comrx)  ◄── one wire: ZeroMQ ROUTER/DEALER + XPUB/SUB, one message header ──►  C# runtime (ComRx, Bonsai.ComRx)
```

## Vocabulary

- **Spec**: `protocol.yml`, the only hand-written definition. See [spec](concepts/spec.md).
- **Operation**: a request/reply pair with declared errors. **Channel**: a pub/sub topic with a direction.
- **Manifest**: the normalized spec a server returns from `describe`; loadable as a spec.
- **Message**: the JSON shape shared by all transports. See [messages](concepts/envelopes.md).

## Done for the user, on both sides

Lifecycle and heartbeat ([base protocol](concepts/base-protocol.md)); `expired`, `server_stopped`, no stale sends; schema checks on receive; protocol/version check on connect; replies as values with `raise_from_error`; receive timestamps and clock offset; internal client liveness; recording ([recording](concepts/recording.md)).

## Where to go next

- [generation](codegen/generation.md): the two pipelines and the CLI.
- [server](concepts/server.md), [client](concepts/client.md), [Bonsai operators](codegen/bonsai-operators.md).
- [packaging](workflows/packaging.md), [testing](workflows/testing.md), [build and run](workflows/build-and-run.md).
