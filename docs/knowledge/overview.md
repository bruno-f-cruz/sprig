---
type: System Overview
title: comrx overview
description: What comrx is, how one pydantic protocol class yields a manifest, C# types, Bonsai operators and a runtime-built Python client.
resource: README.md
tags: [overview, rpc, pubsub, bonsai]
timestamp: 2026-11-29T00:00:00Z
---

comrx defines request/reply operations and pub/sub channels once, as a pydantic class, for AIND rigs. Main languages are Python and Bonsai (C#). Python clients are meant to be imported into clabe workflows to drive rigs.

## Dataflow

```
Protocol class (pydantic) ──► Manifest (protocol.yml + shared $defs)
                                 ├─► bonsai.sgen ─► C# types
                                 ├─► template ────► Bonsai operators
                                 └─► served via `describe` ─► Python client (no import of the rig's package)
```

## Vocabulary

- **Protocol**: class with `Rpc[Req, Reply]` and `Channel[Payload]` annotations. See [protocol](concepts/protocol.md).
- **Operation**: a request/reply pair, optionally with declared errors.
- **Channel**: pub/sub topic with a direction (server→client or client→server).
- **Manifest**: the serialized protocol. See [manifest](concepts/manifest.md).
- **Envelope**: JSON message shape shared by all transports. See [envelopes](concepts/envelopes.md).

## Source of truth

The pydantic class is the only hand-written definition. The manifest follows AsyncAPI 3.0's model (operations, channels with direction, request/reply with correlation id) in a small own format.

## Where to go next

- [server](concepts/server.md) and [client](concepts/client.md) for runtime behavior.
- [transports](transports/index.md) for ZeroMQ and HTTP.
- [codegen](codegen/index.md) for the Bonsai side.
