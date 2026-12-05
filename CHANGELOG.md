# Changelog

Versions follow the release tag (`vX.Y.Z`); `pysprig`, `BFC.Sprig` and `BFC.Sprig.Bonsai` always share a version.

## 0.1.0 (unreleased)

First release.

- Spec format `sprig: 1` ([spec.md](https://github.com/bruno-f-cruz/sprig/blob/main/spec.md)): operations, channels, JSON Schema types, the `Heartbeat` and `Lifecycle` base channels, the recording format.
- Python (`pysprig`, `import sprig`): `Server`, `connect`, `sprig.load`, recording; ZeroMQ and HTTP/SSE transports; `sprig generate` / `sprig check`.
- C# (`BFC.Sprig`) runtime and Bonsai operators (`BFC.Sprig.Bonsai`) for ZeroMQ, on .NET Framework 4.7.2 and .NET 8.

Stability: the wire format is fixed by spec format 1. The Python and C# APIs may still change in 0.x minor releases.
