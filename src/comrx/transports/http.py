"""HTTP binding.

- ``GET  /describe``           the manifest
- ``POST /rpc/{operation}``    body = payload; response = reply or error message
- ``GET  /events/{channel}``   server-sent events; ``id:`` is the event's seq, ``data:`` the event message
- ``POST /events/{channel}``   body = payload of a client-to-server message

Request bodies carry only the payload. The header comes from ``x-comrx-id``,
``x-comrx-source`` and ``x-comrx-seq``; the server stamps the timestamp on receipt.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import typing as t
from collections import defaultdict

import httpx
import uvicorn
from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse, StreamingResponse

from ..envelope import ErrorCode, Notification, Reply, dump, new_id
from ..envelope import Request as RequestMessage

if t.TYPE_CHECKING:
    from ..server import Server

_STATUS = {
    ErrorCode.METHOD_NOT_FOUND: 404,
    ErrorCode.INVALID_PARAMS: 422,
    ErrorCode.INTERNAL_ERROR: 500,
    ErrorCode.NO_REPLY: 500,
    ErrorCode.TIMEOUT: 504,
}


def _sse(event: dict[str, t.Any]) -> str:
    return f"id: {event['seq']}\nevent: {event['name']}\ndata: {json.dumps(event)}\n\n"


class HttpServerTransport:
    def __init__(self, host: str = "127.0.0.1", port: int = 8080) -> None:
        self.host, self.port = host, port
        self._queues: dict[str, set[asyncio.Queue[dict[str, t.Any]]]] = defaultdict(set)

    def endpoints(self) -> dict[str, str]:
        return {"http": f"http://{self.host}:{self.port}"}

    def _app(self, server: Server) -> FastAPI:
        app = FastAPI(title=server.protocol.__protocol_name__ or server.name)

        @app.get("/describe")
        async def describe() -> dict[str, t.Any]:
            return server.manifest().model_dump(mode="json")

        @app.post("/rpc/{operation}")
        async def call(operation: str, request: Request) -> JSONResponse:
            body = await request.body()
            message = RequestMessage[t.Any](
                name=operation,
                id=request.headers.get("x-comrx-id") or new_id(),
                source=request.headers.get("x-comrx-source", "http"),
                payload=json.loads(body or b"{}"),
            )
            reply = await server.dispatch(dump(message))
            status = 200 if reply["kind"] == "reply" else _STATUS.get(reply["payload"]["code"], 409)
            return JSONResponse(reply, status_code=status)

        @app.get("/events/{channel}")
        async def events(channel: str) -> StreamingResponse:
            queue: asyncio.Queue[dict[str, t.Any]] = asyncio.Queue()
            self._queues[channel].add(queue)
            retained = server.retained(channel)

            async def stream() -> t.AsyncIterator[str]:
                try:
                    if retained is not None:
                        yield _sse(retained)
                    while True:
                        yield _sse(await queue.get())
                finally:
                    self._queues[channel].discard(queue)

            return StreamingResponse(stream(), media_type="text/event-stream")

        @app.post("/events/{channel}", status_code=202)
        async def inbound(channel: str, request: Request) -> None:
            message = Notification[t.Any](
                name=channel,
                seq=int(request.headers.get("x-comrx-seq", "0")),
                source=request.headers.get("x-comrx-source", "http"),
                payload=await request.json(),
            )
            await server.on_notification(dump(message))

        return app

    async def start(self, server: Server) -> None:
        config = uvicorn.Config(self._app(server), host=self.host, port=self.port, log_level="warning", lifespan="off")
        self._uvicorn = uvicorn.Server(config)
        self._task = asyncio.create_task(self._uvicorn.serve())
        while not self._uvicorn.started:
            await asyncio.sleep(0.02)

    async def stop(self) -> None:
        self._uvicorn.should_exit = True
        self._uvicorn.force_exit = True  # open SSE streams would otherwise hold shutdown
        with contextlib.suppress(asyncio.CancelledError):
            await self._task

    async def send_event(self, event: dict[str, t.Any]) -> None:
        for q in self._queues.get(event["name"], ()):
            q.put_nowait(event)


class HttpClientTransport:
    def __init__(self, url: str) -> None:
        self._base = url.rstrip("/")

    async def open(self) -> None:
        self._http = httpx.AsyncClient(base_url=self._base, timeout=None)

    def bind_endpoints(self, endpoints: dict[str, str]) -> None:
        pass

    async def close(self) -> None:
        await self._http.aclose()

    async def request(self, envelope: dict[str, t.Any], timeout: float) -> dict[str, t.Any]:
        if envelope["name"] == "describe":
            r = await self._http.get("/describe", timeout=timeout)
            return dump(Reply[t.Any](name="describe", id=envelope["id"], source="http", payload=r.json()))
        r = await self._http.post(
            f"/rpc/{envelope['name']}",
            json=envelope["payload"],
            headers={"x-comrx-id": envelope["id"], "x-comrx-source": envelope["source"]},
            timeout=timeout,
        )
        return t.cast(dict[str, t.Any], r.json())

    async def notify(self, envelope: dict[str, t.Any]) -> None:
        r = await self._http.post(
            f"/events/{envelope['name']}",
            json=envelope["payload"],
            headers={"x-comrx-source": envelope["source"], "x-comrx-seq": str(envelope["seq"])},
        )
        r.raise_for_status()

    async def events(self, channel: str) -> t.AsyncIterator[dict[str, t.Any]]:
        async with self._http.stream("GET", f"/events/{channel}") as r:
            async for line in r.aiter_lines():
                if line.startswith("data: "):
                    yield json.loads(line[6:])
