---
type: Component
title: HTTP transport
description: FastAPI endpoints for describe, RPC and channels, with SSE for server-to-client events. Python servers only.
resource: src/comrx/transports/http.py
tags: [http, sse, transport]
timestamp: 2026-11-29T00:00:00Z
---

| Endpoint | Purpose |
|---|---|
| `GET /describe` | manifest |
| `POST /rpc/{operation}` | request/reply |
| `GET /events/{channel}` | SSE stream |
| `POST /events/{channel}` | client→server notification |

Bonsai servers do not speak HTTP. For Bonsai rigs the plan is a Python gateway.
