# Core concepts

Transport-independent parts of sprig, under `src/sprig/`.

## Contents
- [spec.md](spec.md) — `protocol.yml`: keys, schema subset, checks, normalization, manifest.
- [base-protocol.md](base-protocol.md) — heartbeat and lifecycle channels, managed by servers and clients.
- [envelopes.md](envelopes.md) — the message header, receive timestamps, replies as values, error codes.
- [server.md](server.md) — the Python Server.
- [client.md](client.md) — `connect()` and the Python client.
- [recording.md](recording.md) — the recording layout, recorders and the reader.
