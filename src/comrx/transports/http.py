"""HTTP binding.

- ``GET  /describe``           the manifest
- ``POST /rpc/{operation}``    body = params, response = reply envelope
- ``GET  /events/{channel}``   server-sent events; ``id:`` is the event's seq
- ``POST /events/{channel}``   client-to-server channel message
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

from ..envelope import ErrorCode

if t.TYPE_CHECKING:
    from ..server import Server

_STATUS = {ErrorCode.METHOD_NOT_FOUND: 404, ErrorCode.INVALID_PARAMS: 422, ErrorCode.INTERNAL_ERROR: 500}


def _sse(event: dict[str, t.Any]) -> str:
    return f"id: {event['seq']}\nevent: {event['channel']}\ndata: {json.dumps(event)}\n\n"


class HttpServerTransport:
    def __init__(self, host: str = "127.0.0.1", port: int = 8080) -> None:
        self.host, self.port = host, port
        self._queues: dict[str, set[asyncio.Queue[dict[str, t.Any]]]] = defaultdict(set)

    def endpoints(self) -> dict[str, str]:
        return {"http": f"http://{self.host}:{self.port}"}

    def _app(self, server: Server) -> FastAPI:
        app = FastAPI(title=server.protocol.__protocol_name__)

        @app.get("/describe")
        async def describe() -> dict[str, t.Any]:
            return server.manifest().model_dump(mode="json")

        @app.post("/rpc/{operation}")
        async def call(operation: str, request: Request) -> JSONResponse:
            body = await request.body()
            reply = await server.dispatch(
                {
                    "id": request.headers.get("x-request-id", "http"),
                    "method": operation,
                    "params": json.loads(body or b"{}"),
                }
            )
            error = reply.get("error")
            status = 200 if error is None else _STATUS.get(error["code"], 409)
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
            await server.on_notification({"notify": channel, "payload": await request.json()})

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
        for q in self._queues.get(event["channel"], ()):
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
        if envelope["method"] == "describe":
            r = await self._http.get("/describe", timeout=timeout)
            return {"id": envelope["id"], "result": r.json()}
        r = await self._http.post(
            f"/rpc/{envelope['method']}",
            json=envelope["params"],
            headers={"x-request-id": envelope["id"]},
            timeout=timeout,
        )
        return r.json()

    async def notify(self, channel: str, payload: dict[str, t.Any]) -> None:
        (await self._http.post(f"/events/{channel}", json=payload)).raise_for_status()

    async def events(self, channel: str) -> t.AsyncIterator[dict[str, t.Any]]:
        async with self._http.stream("GET", f"/events/{channel}") as r:
            async for line in r.aiter_lines():
                if line.startswith("data: "):
                    yield json.loads(line[6:])
