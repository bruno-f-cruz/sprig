# Core concepts

Transport-independent parts of comrx, all under `src/comrx/`.

## Contents
- [protocol.md](protocol.md) — declaring protocols and definition-time checks.
- [base-protocol.md](base-protocol.md) — heartbeat and lifecycle channels every protocol carries, managed by servers and clients.
- [manifest.md](manifest.md) — `protocol.yml` model and builder.
- [jsonschema.md](jsonschema.md) — sgen-shaped JSON Schema generation.
- [envelopes.md](envelopes.md) — request, reply, event, notification shapes and error codes.
- [server.md](server.md) — transport-independent Server.
- [client.md](client.md) — `connect()` and the runtime-built client.
