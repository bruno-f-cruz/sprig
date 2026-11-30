---
type: Component
title: Manifest
description: The protocol.yml model - operations (with handled flag), channels with direction and retention, one shared $defs - and build_manifest().
resource: src/comrx/manifest.py
tags: [manifest, protocol.yml]
timestamp: 2026-11-30T00:00:00Z
---

`Manifest` is a pydantic model; `build_manifest(ProtocolClass)` produces it. Types live in one shared `$defs` (see [jsonschema](jsonschema.md)).

Consumers:

1. [Bonsai codegen](../codegen/bonsai-operators.md) embeds it and emits the operator tables.
2. Servers return it for `describe`, with `endpoints` and each operation's `handled` filled in; the [client](client.md) builds itself from it.
3. The typed client checks its major version against the Python protocol class.

Operation entries carry request/reply type names, declared errors and `handled`. Channel entries carry payload type name, direction and `retain_last`.
