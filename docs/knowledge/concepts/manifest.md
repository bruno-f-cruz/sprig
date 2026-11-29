---
type: Component
title: Manifest
description: The protocol.yml model - operations, channels with direction and retention, one shared $defs - and build_manifest().
resource: src/comrx/manifest.py
tags: [manifest, protocol.yml]
timestamp: 2026-11-29T00:00:00Z
---

`Manifest` is a pydantic model; `build_manifest(ProtocolClass)` produces it. Types live in one shared `$defs` (see [jsonschema](jsonschema.md)).

Consumers:

1. [Bonsai codegen](../codegen/bonsai-operators.md) reads it to emit operators.
2. The server returns it for `describe`; the [client](client.md) builds itself from it.
3. The typed client checks its major version against the Python protocol class.

Operation entries carry request/reply type refs and declared errors. Channel entries carry payload ref, direction, and `retain_last`.
