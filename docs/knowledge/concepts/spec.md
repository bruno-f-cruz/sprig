---
type: Reference
title: The spec (protocol.yml)
description: The authoring format - keys, defaults, the JSON Schema subset for types, the checks the loader runs (with file, line and key), normalization, and how the manifest relates.
resource: src/sprig/spec.py
tags: [spec, yaml, schema, manifest]
timestamp: 2026-11-30T00:00:00Z
---

# Schema

| Key | Required | Meaning |
|---|---|---|
| `sprig` | no (1) | spec format version; others are refused |
| `protocol` | yes | name: default server name, recording folder, C# prefix (`Fip` -> `FipProtocol`) |
| `version` | yes | semver; clients refuse another major version |
| `description` | no | docstrings, Bonsai descriptions |
| `endpoints.zmq.rpc` / `.events` | no | default ports for servers and clients; without one, an address must carry its port |
| `endpoints.http.port` | no | default HTTP port (Python); without one, the address must carry its port |
| `operations.<name>` | | `request`, `reply`, `errors` (type names), `description` |
| `channels.<name>` | | `payload`, `direction` (`server_to_client` default or `client_to_server`), `retain_last`, `description` |
| `types.<Name>` | | JSON Schema; `$ref: Name` = `#/$defs/Name`; `properties` implies `type: object`; `{}` = no fields |

Supported schema keywords: `type` (incl. `[x, "null"]`), `properties`, `required`, `items`, `additionalProperties`, `enum` (+ `x-enumNames` for integers), `$ref`, `oneOf`, `format` (`byte` = binary/base64, `date-time`), `default`, `description`, `title`, min/max, exclusive min/max, lengths, `pattern`, item counts. Inline objects are refused: name the type and `$ref` it.

Built in: `Empty`, `Heartbeat`, `HeartbeatCode`, `Lifecycle`, `LifecycleState`, and the `Heartbeat` and `Lifecycle` channels ([base protocol](base-protocol.md)).

## Checks

Every name (protocol, operations, channels, fields, types) is PascalCase with acronyms as words (`HttpPort`), and that is the name on the wire; Python converts members and fields to snake_case (`FrameRateHz` <-> `frame_rate_hz`, through `sprig.Model` aliases), C# uses them as written. A field whose snake_case is a Python keyword is refused. `Describe`, `Heartbeat`, `Lifecycle` reserved; every referenced type exists; payloads are object types; defaults match their schemas; ports valid and distinct. Errors read `file:line: key.path: message`, e.g. `protocol.yml:28: channels.Frames.about 2 Hz: unknown key 'about 2 Hz' (in {...} flow style, quote values that contain commas)`.

## Normalization and the manifest

`load_spec` fills defaults, expands refs, adds the built-ins. A normalized spec loads back unchanged; `Spec.digest()` hashes it without runtime fields. A server's `Describe` returns it plus `handled` per operation and `bound` addresses. Base types in a received manifest are replaced by the local runtime's.

# Examples
```yaml
sprig: 1
protocol: Fip
version: 0.3.0
endpoints:
  zmq: {rpc: 6555, events: 6556}
operations:
  Start: {request: StartRequest, reply: StartReply, errors: [AlreadyRunning]}
channels:
  Frames: {payload: FrameStats}
types:
  StartRequest:
    properties:
      FrameRateHz: {type: number, default: 20.0, exclusiveMinimum: 0, maximum: 100}
```
Full examples: `examples/fip/protocol.yml`, `examples/behavior/protocol.yml`, `tests/specs/kitchen_sink.yml`.
