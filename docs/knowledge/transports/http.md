---
type: Component
title: HTTP transport
description: FastAPI endpoints for describe, requests and channels, with SSE for events; payload bodies with x-sprig-* headers; server_stopped on stop. Python only, behind the http extra.
resource: src/sprig/transports/http.py
tags: [http, sse, transport]
timestamp: 2026-11-30T00:00:00Z
---

| Endpoint | Body | Response |
|---|---|---|
| `GET /describe` | | manifest |
| `POST /rpc/{operation}` | payload | reply or error message (404 method_not_found, 422 invalid_params, 500 internal/no_reply, 504 timeout, 503 server_stopped, 409 declared) |
| `GET /events/{channel}` | | SSE; `id:` is `seq`, `data:` the event message |
| `POST /events/{channel}` | payload | 202 |

Headers `x-sprig-id`, `x-sprig-source`, `x-sprig-seq` fill in the message header; the server stamps the timestamp on receipt. Port defaults to the spec's `endpoints.http.port`; with neither, start raises `ValueError`. Stopping answers running requests with `server_stopped` and ends event streams. Install with `pip install sprigpy[http]`. Bonsai does not speak HTTP.
