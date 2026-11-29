---
type: Component
title: Bonsai code generation
description: What scripts/build.py emits - protocol.yml, JSON Schema, bonsai.sgen C# types, and the operator set per operation and channel.
resource: src/comrx/codegen/bonsai.py
tags: [bonsai, sgen, codegen]
timestamp: 2026-11-29T00:00:00Z
---

`codegen/bonsai.py` writes the [manifest](../concepts/manifest.md) as `protocol.yml`, the schema, then runs bonsai.sgen (0.9.0, local dotnet tool from `.config/dotnet-tools.json`; wrapper in `codegen/sgen.py`) for types, and renders operators from a template.

# Schema

| Operator | Generated for |
|---|---|
| `Create<P>Server` | the protocol; registers the server by name |
| `On<Op>` | each operation; emits the request |
| `Reply<Op>` | each operation; sends the result |
| `Fail<Op><Error>` | each declared error |
| `Publish<Ch>` | each server→client channel |
| `Receive<Ch>` | each client→server channel |

Operators find their server by name through `RpcServerRegistry` ([runtime](csharp-runtime.md)).
