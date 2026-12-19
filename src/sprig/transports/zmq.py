"""ZeroMQ binding.

- Requests and client-to-server notifications: DEALER (client) -> ROUTER (server), one JSON frame.
- Server-to-client events: XPUB (server) -> SUB (client), frames ``[name, json]``.
  XPUB sees each new subscription, so ``retain_last`` channels are re-sent to late joiners.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import logging
import re
import typing as t
import warnings
from urllib.parse import urlparse

import zmq
import zmq.asyncio

if t.TYPE_CHECKING:
    from ..server import Server

logger = logging.getLogger(__name__)

# pyzmq warns when it adds tornado's selector thread on a Proactor loop; there is no public hook to avoid it.
warnings.filterwarnings("ignore", message="Proactor event loop does not implement add_reader", category=RuntimeWarning)


def _dumps(obj: t.Any) -> bytes:
    return json.dumps(obj, separators=(",", ":")).encode()


def _bind_address(address: str, port: int | None, what: str) -> str:
    """``address`` as given, with the spec's port when it has none, else ``tcp://*:<port>``."""
    if not address:
        address = "tcp://*"
    if re.search(r":\d+$", address):
        return address
    if port is None:
        raise ValueError(f"zmq {what} address '{address}' has no port, and the spec declares no endpoints.zmq.{what}")
    return f"{address}:{port}"


FLUSH_MS = 500  # how long a stopping server stays connected to deliver its farewell (server_stopped, lifecycle)


class ZmqServerTransport:
    """``rpc`` and ``events`` default to ``tcp://*``; an address without a port takes the protocol spec's."""

    def __init__(self, rpc: str | None = None, events: str | None = None) -> None:
        self._rpc_addr, self._events_addr = rpc or "", events or ""
        self._ctx = zmq.asyncio.Context.instance()
        self._tasks: list[asyncio.Task[None]] = []
        self._inflight: dict[asyncio.Task[None], tuple[bytes, str, str]] = {}  # task -> (identity, id, name)

    def endpoints(self) -> dict[str, str]:
        return {"zmq.rpc": self._rpc_addr, "zmq.events": self._events_addr}

    async def start(self, server: Server) -> None:
        self._server = server
        ports = server.protocol.spec().endpoints
        self._rpc_addr = _bind_address(self._rpc_addr, ports.zmq.rpc, "rpc")
        self._events_addr = _bind_address(self._events_addr, ports.zmq.events, "events")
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
        # Every request gets exactly one response: those still running get server_stopped.
        for task, (identity, id_, name) in list(self._inflight.items()):
            task.cancel()
            await self._router.send_multipart([identity, _dumps(self._server.stopped_error(id_, name))])
        self._inflight.clear()
        # So do requests that arrived but were not read yet.
        while await self._router.poll(0):
            await self._refuse(await self._router.recv_multipart())
        # Stay connected for the flush window: a client drops replies it has not read yet once the server
        # disconnects (ZeroMQ IMMEDIATE), so closing at once would lose the farewell. Linger alone delivers but
        # still disconnects. Requests that arrive meanwhile get server_stopped too.
        deadline = asyncio.get_running_loop().time() + FLUSH_MS / 1000
        while (left := deadline - asyncio.get_running_loop().time()) > 0:
            if await self._router.poll(left * 1000):
                await self._refuse(await self._router.recv_multipart())
        self._router.close(FLUSH_MS)
        self._xpub.close(FLUSH_MS)

    async def _refuse(self, frames: list[bytes]) -> None:
        with contextlib.suppress(ValueError):
            msg = json.loads(frames[-1])
            if isinstance(msg, dict) and msg.get("kind") == "request":
                await self._router.send_multipart(
                    [frames[0], _dumps(await self._server.dispatch(msg))]
                )  # server_stopped

    async def send_event(self, event: dict[str, t.Any]) -> None:
        await self._xpub.send_multipart([event["name"].encode(), _dumps(event)])

    async def _rpc_loop(self) -> None:
        while True:
            frames = await self._router.recv_multipart()
            identity, body = frames[0], frames[-1]
            msg = json.loads(body)
            task = asyncio.create_task(self._handle(identity, msg))
            if isinstance(msg, dict) and msg.get("kind") == "request":
                self._inflight[task] = (identity, str(msg.get("id", "?")), str(msg.get("name", "?")))
                task.add_done_callback(lambda done: self._inflight.pop(done, None))

    async def _handle(self, identity: bytes, msg: t.Any) -> None:
        if isinstance(msg, dict) and msg.get("kind") == "notification":
            await self._server.on_notification(msg)
            return
        reply = await self._server.dispatch(msg)
        self._inflight.pop(t.cast(asyncio.Task[None], asyncio.current_task()), None)  # answered: not stopped_error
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
    def __init__(self, url: str, default_port: int | None = None) -> None:
        u = urlparse(url)
        self.host = u.hostname or "localhost"
        port = u.port or default_port
        if port is None:
            raise ValueError(f"{url}: give a port, or pass the protocol so its spec's port is used")
        self._rpc_addr = f"tcp://{self.host}:{port}"
        self._ctx = zmq.asyncio.Context.instance()
        self._pending: dict[str, asyncio.Future[dict[str, t.Any]]] = {}
        self._events_addr: str | None = None

    async def open(self) -> None:
        self._dealer = self._ctx.socket(zmq.DEALER)
        self._dealer.setsockopt(zmq.LINGER, 0)
        # Never queue for a server that is not connected: a request sent while the server is down would
        # otherwise be delivered when it comes back, after its caller timed out.
        self._dealer.setsockopt(zmq.IMMEDIATE, 1)
        self._dealer.connect(self._rpc_addr)
        self._reader = asyncio.create_task(self._read_loop())

    def bind_endpoints(self, endpoints: dict[str, str]) -> None:
        events = endpoints.get("zmq.events")
        if events:
            self._events_addr = events.replace("*", self.host).replace("0.0.0.0", self.host)

    def reconnect(self) -> None:
        """Nothing to do: ZeroMQ reconnects a socket whose connection fails."""

    async def close(self) -> None:
        self._reader.cancel()
        with contextlib.suppress(asyncio.CancelledError):
            await self._reader
        self._dealer.close(0)

    async def request(self, envelope: dict[str, t.Any], timeout: float) -> dict[str, t.Any]:
        fut: asyncio.Future[dict[str, t.Any]] = asyncio.get_running_loop().create_future()
        self._pending[envelope["id"]] = fut

        async def send_and_wait() -> dict[str, t.Any]:
            await self._dealer.send(_dumps(envelope))  # waits while no server is connected
            return await fut

        try:
            # The timeout covers sending too: a request that could not be sent in time is never sent.
            async with asyncio.timeout(timeout):
                return await send_and_wait()
        finally:
            self._pending.pop(envelope["id"], None)

    async def notify(self, envelope: dict[str, t.Any]) -> None:
        await self._dealer.send(_dumps(envelope))

    def events(self, channel: str) -> t.AsyncIterator[dict[str, t.Any]]:
        """Subscribe now (not on first iteration), so events published after this call are not missed."""
        if self._events_addr is None:
            raise RuntimeError("server did not advertise a zmq.events endpoint")
        sub = self._ctx.socket(zmq.SUB)
        sub.setsockopt(zmq.LINGER, 0)
        sub.setsockopt(zmq.SUBSCRIBE, channel.encode())
        sub.connect(self._events_addr)

        async def read() -> t.AsyncIterator[dict[str, t.Any]]:
            try:
                while True:
                    topic, body = await sub.recv_multipart()
                    if topic.decode() == channel:  # SUB filters by prefix; keep exact matches only
                        yield json.loads(body)
            finally:
                sub.close(0)

        return read()

    async def _read_loop(self) -> None:
        while True:
            reply = json.loads(await self._dealer.recv())
            fut = self._pending.get(str(reply.get("id")))
            if fut is not None and not fut.done():
                fut.set_result(reply)
