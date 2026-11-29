---
type: Component
title: JSON Schema generation
description: sgen-shaped JSON Schema from pydantic models - nullable and unions as oneOf, x-enumNames on numeric enums - plus pascal_case.
resource: src/comrx/jsonschema.py
tags: [jsonschema, sgen]
timestamp: 2026-11-29T00:00:00Z
---

Ported from `aind-behavior-services`; comrx does not depend on that package.

- Nullable and union types become `oneOf`.
- Numeric enums get `x-enumNames` so C# gets named members.
- `pascal_case` converts snake_case operation and channel names to C# names.

The client validates call values against these schemas before sending. The C# server does not (only Newtonsoft deserialization). See [known gaps](../workflows/known-gaps.md).
