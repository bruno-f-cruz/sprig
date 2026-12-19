"""HTTP binding.

- ``GET  /describe``           the manifest
- ``POST /rpc/{operation}``    body = payload; response = reply or error message
- ``GET  /events/{channel}``   server-sent events; ``id:`` is the event's seq, ``data:`` the event message
- ``POST /events/{channel}``   body = payload of a client-to-server message

Request bodies carry only the payload. The header comes from ``x-sprig-id``,
``x-sprig-source`` and ``x-sprig-seq``; the server stamps the timestamp on receipt.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import logging
import typing as t
from collections import defaultdict

import httpx
import uvicorn
from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse, StreamingResponse

from ..envelope import ErrorCode, Notification, Reply, dump, new_id
from ..envelope import Request as RequestMessage
from ..spec import DESCRIBE
from .zmq import FLUSH_MS

if t.TYPE_CHECKING:
    from ..server import Server

logger = logging.getLogger(__name__)

RECONNECT_DELAY = 1.0
"""Seconds before a client reopens an event stream that ended or failed."""

_STATUS = {
    ErrorCode.METHOD_NOT_FOUND: 404,
    ErrorCode.INVALID_PARAMS: 422,
    ErrorCode.INTERNAL_ERROR: 500,
    ErrorCode.NO_REPLY: 500,
    ErrorCode.TIMEOUT: 504,
    ErrorCode.SERVER_STOPPED: 503,
}


def _sse(event: dict[str, t.Any]) -> str:
    return f"id: {event['seq']}\nevent: {event['name']}\ndata: {json.dumps(event)}\n\n"


class HttpServerTransport:
    """``port`` defaults to the protocol spec's ``endpoints.http.port``; with neither, ``start`` raises ``ValueError``."""

    def __init__(self, host: str = "127.0.0.1", port: int | None = None) -> None:
        self.host, self.port = host, port or 0
        self._queues: dict[str, set[asyncio.Queue[dict[str, t.Any] | None]]] = defaultdict(set)
        self._inflight: set[asyncio.Task[dict[str, t.Any]]] = set()
        self._closing = False

    def endpoints(self) -> dict[str, str]:
        return {"http": f"http://{self.host}:{self.port}"}

    def _app(self, server: Server) -> FastAPI:
        app = FastAPI(title=server.protocol.__protocol_name__ or server.name)

        def _respond(reply: dict[str, t.Any]) -> JSONResponse:
            status = 200 if reply["kind"] == "reply" else _STATUS.get(reply["payload"]["code"], 409)
            return JSONResponse(reply, status_code=status)

        @app.get("/describe")
        async def describe(request: Request) -> JSONResponse:
            message = RequestMessage[t.Any](
                name=DESCRIBE,
                id=request.headers.get("x-sprig-id") or new_id(),
                source=request.headers.get("x-sprig-source", "http"),
                payload={},
            )
            reply = await server.dispatch(dump(message))
            return JSONResponse(reply["payload"]) if reply["kind"] == "reply" else _respond(reply)

        @app.post("/rpc/{operation}")
        async def call(operation: str, request: Request) -> JSONResponse:
            body = await request.body()
            message = RequestMessage[t.Any](
                name=operation,
                id=request.headers.get("x-sprig-id") or new_id(),
                source=request.headers.get("x-sprig-source", "http"),
                payload=json.loads(body or b"{}"),
            )
            task = asyncio.create_task(server.dispatch(dump(message)))  # refused with server_stopped once stopping
            self._inflight.add(task)
            try:
                reply = await task
            except asyncio.CancelledError:
                if not server.stopping:
                    raise
                reply = server.stopped_error(message.id, message.name)  # every request gets one response
            finally:
                self._inflight.discard(task)
            return _respond(reply)

        @app.get("/events/{channel}")
        async def events(channel: str) -> StreamingResponse:
            queue: asyncio.Queue[dict[str, t.Any] | None] = asyncio.Queue()
            self._queues[channel].add(queue)
            if self._closing:
                queue.put_nowait(None)  # opened after the streams were ended
            retained = server.retained(channel)

            async def stream() -> t.AsyncIterator[str]:
                try:
                    if retained is not None:
                        yield _sse(retained)
                    while (event := await queue.get()) is not None:  # None: the server is stopping
                        yield _sse(event)
                finally:
                    self._queues[channel].discard(queue)

            return StreamingResponse(stream(), media_type="text/event-stream")

        @app.post("/events/{channel}", status_code=202)
        async def inbound(channel: str, request: Request) -> None:
            message = Notification[t.Any](
                name=channel,
                seq=int(request.headers.get("x-sprig-seq", "0")),
                source=request.headers.get("x-sprig-source", "http"),
                payload=await request.json(),
            )
            await server.on_notification(dump(message))

        return app

    async def start(self, server: Server) -> None:
        self.port = self.port or server.protocol.spec().endpoints.http.port or 0
        if not self.port:
            raise ValueError(f"http address {self.host} has no port, and the spec declares no endpoints.http.port")
        config = uvicorn.Config(self._app(server), host=self.host, port=self.port, log_level="warning", lifespan="off")
        self._uvicorn = uvicorn.Server(config)
        self._task = asyncio.create_task(self._uvicorn.serve())
        while not self._uvicorn.started:
            await asyncio.sleep(0.02)

    async def stop(self) -> None:
        for task in list(self._inflight):
            task.cancel()  # their handlers answer server_stopped
        # Stay connected for the flush: streams deliver lifecycle stopping, new requests get server_stopped.
        await asyncio.sleep(FLUSH_MS / 1000)
        self._closing = True
        for queues in self._queues.values():
            for queue in queues:
                queue.put_nowait(None)  # end event streams, which would otherwise hold the shutdown
        loop = asyncio.get_running_loop()
        deadline = loop.time() + FLUSH_MS / 1000
        while any(self._queues.values()) and loop.time() < deadline:  # linger until the stream ends went out
            await asyncio.sleep(0.01)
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
        self._closed = False
        self._readers: set[asyncio.Task[None]] = set()
        self._requests: dict[httpx.AsyncClient, int] = {}  # requests in flight per client
        self._retired: set[httpx.AsyncClient] = set()  # replaced by reconnect(), closed once their requests end
        self._closing: set[asyncio.Task[None]] = set()
        self._silenced = 0  # reconnect() calls so far; a reader started before one was dropped, not failed
        self._streams = 0  # event streams wanted
        self._open = 0  # event streams open
        self._outage = False  # a warning went out, and not every stream is open again yet

    async def open(self) -> None:
        self._http = httpx.AsyncClient(base_url=self._base, timeout=None)

    def bind_endpoints(self, endpoints: dict[str, str]) -> None:
        pass

    def reconnect(self) -> None:
        """The server went silent: reopen the event streams at once on a new client, which new requests use too.

        Pooled connections may be dead, so nothing new goes through the old client; requests already in flight
        finish on it (a slow server may still answer), and it closes once the last one ends.
        """
        if self._closed:
            return
        silent, self._http = self._http, httpx.AsyncClient(base_url=self._base, timeout=None)
        self._silenced += 1
        for reader in list(self._readers):
            reader.cancel()
        if self._requests.get(silent):
            self._retired.add(silent)
        else:
            self._close_later(silent)

    def _close_later(self, client: httpx.AsyncClient) -> None:
        task = asyncio.get_running_loop().create_task(client.aclose())
        self._closing.add(task)
        task.add_done_callback(self._closing.discard)

    @contextlib.asynccontextmanager
    async def _client(self) -> t.AsyncIterator[httpx.AsyncClient]:
        """The current client, counted as in use while a request runs on it."""
        client = self._http
        self._requests[client] = self._requests.get(client, 0) + 1
        try:
            yield client
        finally:
            self._requests[client] -= 1
            if not self._requests[client]:
                del self._requests[client]
                if client in self._retired:
                    self._retired.discard(client)
                    self._close_later(client)

    async def close(self) -> None:
        self._closed = True
        for reader in list(self._readers):
            reader.cancel()
        for client in self._retired:
            self._close_later(client)
        self._retired.clear()
        await self._http.aclose()
        await asyncio.gather(*self._closing, return_exceptions=True)

    async def request(self, envelope: dict[str, t.Any], timeout: float) -> dict[str, t.Any]:
        """Raises ``TimeoutError`` when no answer arrives within ``timeout``, like the ZeroMQ transport. A server
        that cannot be reached is not retried and is reported the same way at the deadline, as the C# client does."""
        loop = asyncio.get_running_loop()
        deadline = loop.time() + timeout
        try:
            return await self._request(envelope, timeout)
        except httpx.TimeoutException as e:
            raise TimeoutError(f"no answer within {timeout} s") from e
        except httpx.TransportError as e:
            await asyncio.sleep(max(0.0, deadline - loop.time()))
            raise TimeoutError(f"{self._base}: {e!r}") from e

    async def _request(self, envelope: dict[str, t.Any], timeout: float) -> dict[str, t.Any]:
        headers = {"x-sprig-id": envelope["id"], "x-sprig-source": envelope["source"]}
        async with self._client() as http:
            if envelope["name"] == DESCRIBE:
                r = await http.get("/describe", headers=headers, timeout=timeout)
                if r.status_code != 200:
                    return t.cast(dict[str, t.Any], r.json())
                return dump(Reply[t.Any](name=DESCRIBE, id=envelope["id"], source="http", payload=r.json()))
            r = await http.post(f"/rpc/{envelope['name']}", json=envelope["payload"], headers=headers, timeout=timeout)
            return t.cast(dict[str, t.Any], r.json())

    async def notify(self, envelope: dict[str, t.Any]) -> None:
        async with self._client() as http:
            r = await http.post(
                f"/events/{envelope['name']}",
                json=envelope["payload"],
                headers={"x-sprig-source": envelope["source"], "x-sprig-seq": str(envelope["seq"])},
            )
        r.raise_for_status()

    async def events(self, channel: str) -> t.AsyncIterator[dict[str, t.Any]]:
        """Reopens the stream ``RECONNECT_DELAY`` after it ends or fails, until the transport closes."""
        self._streams += 1
        try:
            while not self._closed:
                queue: asyncio.Queue[dict[str, t.Any] | None] = asyncio.Queue()
                reader = asyncio.create_task(self._read(channel, queue))
                self._readers.add(reader)
                try:
                    while (event := await queue.get()) is not None:
                        yield event
                finally:
                    reader.cancel()
                    self._readers.discard(reader)
                await asyncio.sleep(RECONNECT_DELAY)
        finally:
            self._streams -= 1

    async def _read(self, channel: str, out: asyncio.Queue[dict[str, t.Any] | None]) -> None:
        """Puts each event of one stream on ``out``, then None when the stream ends, fails or is dropped."""
        opened = False
        silenced = self._silenced
        try:
            async with self._http.stream("GET", f"/events/{channel}") as r:
                r.raise_for_status()
                opened = True
                self._open += 1
                if self._open == self._streams:
                    self._outage = False
                data: list[str] = []
                async for line in r.aiter_lines():
                    if line.startswith("data:"):
                        data.append(line[6:] if line.startswith("data: ") else line[5:])
                    elif not line and data:
                        with contextlib.suppress(json.JSONDecodeError):
                            out.put_nowait(json.loads("\n".join(data)))
                        data = []
        except asyncio.CancelledError:
            if self._silenced != silenced:
                self._failed(channel, "the server's heartbeat stopped")
            raise
        except (httpx.HTTPError, RuntimeError) as e:  # RuntimeError: the client was replaced or closed
            self._failed(channel, str(e) or type(e).__name__)
        finally:
            if opened:
                self._open -= 1
            out.put_nowait(None)

    def _failed(self, channel: str, reason: str) -> None:
        """Warns once per outage, however many streams it ends: the outage lasts until every stream is open again."""
        if self._closed or self._outage:
            return
        self._outage = True
        logger.warning(
            "%s: lost the event streams (%s: %s); retrying every %g s", self._base, channel, reason, RECONNECT_DELAY
        )
