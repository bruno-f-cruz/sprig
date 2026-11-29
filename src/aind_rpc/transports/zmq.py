"""ZeroMQ binding.

- Requests and client-to-server notifications: DEALER (client) -> ROUTER (server), one JSON frame.
- Server-to-client events: XPUB (server) -> SUB (client), frames ``[channel, json]``.
  XPUB sees each new subscription, so ``retain_last`` channels are re-sent to late joiners.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import logging
import typing as t
from urllib.parse import urlparse

import zmq
import zmq.asyncio

if t.TYPE_CHECKING:
    from ..server import Server

logger = logging.getLogger(__name__)


def _dumps(obj: t.Any) -> bytes:
    return json.dumps(obj, separators=(",", ":")).encode()


class ZmqServerTransport:
    def __init__(self, rpc: str = "tcp://*:5555", events: str = "tcp://*:5556") -> None:
        self._rpc_addr, self._events_addr = rpc, events
        self._ctx = zmq.asyncio.Context.instance()
        self._tasks: list[asyncio.Task[None]] = []

    def endpoints(self) -> dict[str, str]:
        return {"zmq.rpc": self._rpc_addr, "zmq.events": self._events_addr}

    async def start(self, server: Server) -> None:
        self._server = server
        self._router = self._ctx.socket(zmq.ROUTER)
        self._router.bind(self._rpc_addr)
        self._xpub = self._ctx.socket(zmq.XPUB)
        self._xpub.setsockopt(zmq.XPUB_VERBOSE, 1)
        self._xpub.bind(self._events_addr)
        self._tasks = [asyncio.create_task(self._rpc_loop()), asyncio.create_task(self._subscription_loop())]

    async def stop(self) -> None:
        for task in self._tasks:
            task.cancel()
        for task in self._tasks:
            with contextlib.suppress(asyncio.CancelledError):
                await task
        self._router.close(0)
        self._xpub.close(0)

    async def send_event(self, event: dict[str, t.Any]) -> None:
        await self._xpub.send_multipart([event["channel"].encode(), _dumps(event)])

    async def _rpc_loop(self) -> None:
        while True:
            frames = await self._router.recv_multipart()
            identity, body = frames[0], frames[-1]
            asyncio.create_task(self._handle(identity, json.loads(body)))

    async def _handle(self, identity: bytes, msg: t.Any) -> None:
        if isinstance(msg, dict) and "notify" in msg:
            await self._server.on_notification(msg)
            return
        reply = await self._server.dispatch(msg)
        await self._router.send_multipart([identity, _dumps(reply)])

    async def _subscription_loop(self) -> None:
        while True:
            frame = await self._xpub.recv()
            if frame[:1] != b"\x01":
                continue
            topic = frame[1:].decode()
            for name in self._server.protocol.__channels__:
                event = self._server.retained(name)
                if event is not None and name.startswith(topic):
                    await self.send_event(event)


class ZmqClientTransport:
    def __init__(self, url: str) -> None:
        u = urlparse(url)
        self.host = u.hostname or "localhost"
        self._rpc_addr = f"tcp://{self.host}:{u.port or 5555}"
        self._ctx = zmq.asyncio.Context.instance()
        self._pending: dict[str, asyncio.Future[dict[str, t.Any]]] = {}
        self._events_addr: str | None = None

    async def open(self) -> None:
        self._dealer = self._ctx.socket(zmq.DEALER)
        self._dealer.setsockopt(zmq.LINGER, 0)
        self._dealer.connect(self._rpc_addr)
        self._reader = asyncio.create_task(self._read_loop())

    def bind_endpoints(self, endpoints: dict[str, str]) -> None:
        events = endpoints.get("zmq.events")
        if events:
            self._events_addr = events.replace("*", self.host).replace("0.0.0.0", self.host)

    async def close(self) -> None:
        self._reader.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await self._reader
        self._dealer.close(0)

    async def request(self, envelope: dict[str, t.Any], timeout: float) -> dict[str, t.Any]:
        fut: asyncio.Future[dict[str, t.Any]] = asyncio.get_running_loop().create_future()
        self._pending[envelope["id"]] = fut
        try:
            await self._dealer.send(_dumps(envelope))
            return await asyncio.wait_for(fut, timeout)
        finally:
            self._pending.pop(envelope["id"], None)

    async def notify(self, channel: str, payload: dict[str, t.Any]) -> None:
        await self._dealer.send(_dumps({"notify": channel, "payload": payload}))

    async def events(self, channel: str) -> t.AsyncIterator[dict[str, t.Any]]:
        if self._events_addr is None:
            raise RuntimeError("server did not advertise a zmq.events endpoint")
        sub = self._ctx.socket(zmq.SUB)
        sub.setsockopt(zmq.LINGER, 0)
        sub.setsockopt(zmq.SUBSCRIBE, channel.encode())
        sub.connect(self._events_addr)
        try:
            while True:
                topic, body = await sub.recv_multipart()
                if topic.decode() == channel:  # SUB filters by prefix; keep exact matches only
                    yield json.loads(body)
        finally:
            sub.close(0)

    async def _read_loop(self) -> None:
        while True:
            reply = json.loads(await self._dealer.recv())
            fut = self._pending.get(reply.get("id"))
            if fut is not None and not fut.done():
                fut.set_result(reply)
