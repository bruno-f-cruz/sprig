---
type: Component
title: HTTP transport
description: FastAPI endpoints for describe, requests and channels, with SSE for events. Bodies carry the payload; the header comes from x-comrx-* headers. Python servers only.
resource: src/comrx/transports/http.py
tags: [http, sse, transport]
timestamp: 2026-11-30T00:00:00Z
---

| Endpoint | Body | Response |
|---|---|---|
| `GET /describe` | | manifest |
| `POST /rpc/{operation}` | payload | reply or error message (status 404/422/500/504/409 for errors) |
| `GET /events/{channel}` | | SSE; `id:` is `seq`, `data:` the event message |
| `POST /events/{channel}` | payload | 202 |

Headers `x-comrx-id`, `x-comrx-source`, `x-comrx-seq` fill in the message header; the server stamps the timestamp on receipt.

Bonsai servers do not speak HTTP. For Bonsai rigs the plan is a Python gateway.
