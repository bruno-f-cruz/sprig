---
type: Component
title: HTTP transport
description: Endpoints for describe, requests and channels, with SSE for events; payload bodies with x-sprig-* headers; server_stopped on stop. Python server (FastAPI, http extra), Python client (httpx) and .NET server and client (BFC.Sprig.Http, HttpListener); HTTP.sys URL reservations.
resource: src/sprig/transports/http.py
tags: [http, sse, transport, httpsys]
timestamp: 2026-12-19T00:00:00Z
---

| Endpoint | Body | Response |
|---|---|---|
| `GET /describe` | | manifest |
| `POST /rpc/{operation}` | payload | reply or error message (404 method_not_found, 422 invalid_params, 500 internal/no_reply, 504 timeout, 503 server_stopped, 409 declared) |
| `GET /events/{channel}` | | SSE; `id:` is `seq`, `data:` the event message |
| `POST /events/{channel}` | payload | 202 |

Headers `x-sprig-id`, `x-sprig-source`, `x-sprig-seq` fill in the message header; the server stamps the timestamp on receipt. Port defaults to the spec's `endpoints.http.port`; with neither, start raises `ValueError` (the .NET transports throw `ArgumentException`). Stopping answers running requests with `server_stopped` (also during the 500 ms flush) and ends event streams. Install the Python side with `pip install sprigpy[http]`.

## .NET

`BFC.Sprig.Http` has `HttpServerTransport(host, port)`, an `HttpListener` serving the same endpoints, and `HttpClientTransport(baseUrl)`. Both are chosen by `http://host[:port]` addresses in `Transports.ForServer` / `ForClient` (the Bonsai `Addresses` and `Address` properties), and a server may mix `zmq://` and `http://` entries in one list. `GET /describe` returns the manifest alone, as Python does; a body that cannot be read is a 400 with no sprig envelope.

The server's prefixes: `*` binds `http://+:<port>/`; `localhost` and `127.0.0.1` bind both `http://localhost:<port>/` and `http://127.0.0.1:<port>/` (if HTTP.sys refuses the pair, only `localhost`, with a trace warning, and `Bound` says so); any other host binds that host. Only loopback works without administrator rights. For the rest, an administrator reserves the URL once:

```text
netsh http add urlacl url=http://+:6557/ user=DOMAIN\user
```

A refused bind throws `InvalidOperationException` with this command and the prefix filled in. The guide's [HTTP on Windows](../../guide.md#http-on-windows) section is the user-facing version.

The client keeps one SSE stream per channel and reopens it after `ReconnectDelay` (1 s). Its `Describe` is retried while pending, so a client may start before its server. On `lost` it replaces its `HttpClient` and streams; requests in flight finish.
