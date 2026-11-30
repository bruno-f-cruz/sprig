"""Client of a running server.

``await connect(url, FipProtocol)`` asks the server to ``describe`` itself, checks the protocol and major
version, and returns a client: ``invoke(FipProtocol.start, StartRequest(...))``,
``listen(FipProtocol.frames)``, ``send(FipProtocol.led_power, LedPower(...))``. Results are messages
(``Reply[StartReply]``, ``Event[FrameStats]``) with their header.

Without the generated code, ``client.module`` builds the same classes from the server's manifest.
Values are checked against the manifest's JSON Schema before sending.
"""

from __future__ import annotations

import asyncio
import collections
import contextlib
import logging
import types
import typing as t
from collections import defaultdict
from datetime import datetime
from urllib.parse import urlparse

import jsonschema
from pydantic import BaseModel

from .base import Lifecycle
from .envelope import (
    ErrorCode,
    ErrorInfo,
    ErrorReply,
    Event,
    Notification,
    RemoteError,
    Reply,
    Request,
    dump,
    new_id,
    parse_message,
    utcnow,
)

__all__ = ["Client", "ParamsError", "RemoteError", "Subscription", "connect"]
from .loader import load
from .protocol import Channel, Direction, Protocol, Rpc
from .server import ALIVE
from .spec import Spec, load_spec
from .transports.zmq import ZmqClientTransport

logger = logging.getLogger(__name__)

T = t.TypeVar("T")
TReq = t.TypeVar("TReq", bound=BaseModel)
TRep = t.TypeVar("TRep", bound=BaseModel)
TPay = t.TypeVar("TPay", bound=BaseModel)


class ParamsError(ValueError):
    """Arguments did not match the schema (caught before sending)."""


class _Validator:
    def __init__(self, manifest: Spec) -> None:
        self._manifest = manifest
        self._cache: dict[str, jsonschema.protocols.Validator] = {}

    def check(self, label: str, type_name: str, value: t.Any) -> None:
        v = self._cache.get(type_name)
        if v is None:
            v = self._cache[type_name] = jsonschema.Draft202012Validator(self._manifest.type_schema(type_name))
        problems = [f"{'.'.join(map(str, e.absolute_path)) or '<root>'}: {e.message}" for e in v.iter_errors(value)]
        if problems:
            raise ParamsError(f"{label}({type_name}): " + "; ".join(problems))


class Subscription(t.Generic[T]):
    """Async iterator over a channel. Drops duplicate seqs and counts gaps."""

    def __init__(
        self,
        events: t.AsyncIterator[dict[str, t.Any]],
        convert: t.Callable[[dict[str, t.Any]], T],
        dedupe: bool = True,
    ) -> None:
        self._events = events
        self._convert = convert
        self._dedupe = dedupe
        self.last_seq = 0
        self.dropped = 0

    def __aiter__(self) -> Subscription[T]:
        return self

    async def __anext__(self) -> T:
        while True:
            event = await self._events.__anext__()
            if not self._dedupe:
                return self._convert(event)
            seq = event["seq"]
            if seq <= self.last_seq:
                continue  # replayed retained value we already have
            if self.last_seq and seq > self.last_seq + 1:
                self.dropped += seq - self.last_seq - 1
                logger.warning("%s: missed %d event(s)", event["name"], seq - self.last_seq - 1)
            self.last_seq = seq
            return self._convert(event)

    async def first(self, predicate: t.Callable[[T], bool] = lambda _: True, timeout: float | None = None) -> T:
        async def scan() -> T:
            async for value in self:
                if predicate(value):
                    return value
            raise StopAsyncIteration

        try:
            return await asyncio.wait_for(scan(), timeout)
        finally:
            await self.aclose()

    async def aclose(self) -> None:
        aclose = getattr(self._events, "aclose", None)
        if aclose is not None:
            await aclose()


class _Monitor:
    """Watches a server's ``lifecycle`` and ``heartbeat`` channels for the client.

    Keeps the latest lifecycle, and reports ``lost`` on the lifecycle channel when no heartbeat arrives for
    ``misses`` heartbeat periods. When heartbeats resume from the same server instance, it reports the server's
    last lifecycle again; a restarted server announces itself with a new instance.
    """

    def __init__(self, client: Client, misses: int = 3) -> None:
        self._client = client
        self._misses = misses
        self._listeners: set[asyncio.Queue[dict[str, t.Any]]] = set()
        self._latest: dict[str, t.Any] | None = None  # latest lifecycle event, server's or synthesized
        self._server_latest: dict[str, t.Any] | None = None
        self._last_beat = 0.0
        self.lost = False
        self._tasks: list[asyncio.Task[None]] = []
        self._offsets: collections.deque[float] = collections.deque(maxlen=30)

    def start(self) -> None:
        self._tasks = [
            asyncio.create_task(self._watch_lifecycle()),
            asyncio.create_task(self._watch_heartbeat()),
            asyncio.create_task(self._watchdog()),
            asyncio.create_task(self._keepalive()),
        ]

    async def stop(self) -> None:
        for task in self._tasks:
            task.cancel()
        for task in self._tasks:
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await task

    @property
    def latest(self) -> dict[str, t.Any] | None:
        return self._latest

    def listen(self) -> t.AsyncIterator[dict[str, t.Any]]:
        queue: asyncio.Queue[dict[str, t.Any]] = asyncio.Queue()
        if self._latest is not None:
            queue.put_nowait(self._latest)
        self._listeners.add(queue)

        async def gen() -> t.AsyncIterator[dict[str, t.Any]]:
            try:
                while True:
                    yield await queue.get()
            finally:
                self._listeners.discard(queue)

        return gen()

    def _emit(self, event: dict[str, t.Any]) -> None:
        self._latest = event
        for queue in self._listeners:
            queue.put_nowait(event)

    def _now(self) -> float:
        return asyncio.get_running_loop().time()

    async def _watch_lifecycle(self) -> None:
        async for event in self._client._transport.events("lifecycle"):
            last = self._server_latest
            if last is not None and (last["source"], last["seq"]) == (event["source"], event["seq"]):
                continue  # retained value re-sent on reconnect
            self._server_latest = event
            self._last_beat = self._now()
            self.lost = False
            self._emit(event)

    @property
    def clock_offset(self) -> float | None:
        """Local clock minus the server's, plus the shortest delivery delay seen, in seconds (None before a heartbeat)."""
        return min(self._offsets) if self._offsets else None

    def _period(self) -> float:
        """The server's heartbeat period; a short poll until its lifecycle says it (or if it sends none)."""
        server = self._server_latest
        period = float(server["payload"]["heartbeat_period_s"]) if server else 0.0
        return period if period > 0 else 0.25

    async def _keepalive(self) -> None:
        while True:
            await asyncio.sleep(self._period())
            if self._server_latest is None:
                continue  # not connected yet
            note = Notification[t.Any](name=ALIVE, source=self._client.name, payload={})
            with contextlib.suppress(Exception):  # the server may be gone; the watchdog reports that
                await asyncio.wait_for(self._client._transport.notify(dump(note)), self._period())

    async def _watch_heartbeat(self) -> None:
        async for event in self._client._transport.events("heartbeat"):
            self._last_beat = self._now()
            sent, received = event.get("timestamp"), event.get("received_at")
            if sent and received:
                delta = datetime.fromisoformat(received) - datetime.fromisoformat(sent)
                self._offsets.append(delta.total_seconds())
            if self.lost and self._server_latest is not None:
                self.lost = False
                self._emit(self._server_latest)  # the same instance is back

    async def _watchdog(self) -> None:
        while True:
            server = self._server_latest
            period = float(server["payload"]["heartbeat_period_s"]) if server else 0.0
            await asyncio.sleep(period / 2 if period > 0 else 0.5)
            if server is None or period <= 0 or self.lost:
                continue
            if server["payload"]["state"] != "started":
                continue  # stopping on purpose is not lost
            if self._now() - self._last_beat > self._misses * period:
                self.lost = True
                self._emit(
                    dump(
                        Event[t.Any](
                            name="lifecycle",
                            seq=server["seq"],
                            source=self._client.name,
                            payload={**server["payload"], "state": "lost"},
                        )
                    )
                )


class Client:
    def __init__(
        self, transport: t.Any, manifest: Spec, protocol: type[Protocol] | None, timeout: float, name: str
    ) -> None:
        self._transport = transport
        self.manifest = manifest
        self.protocol = protocol
        self.timeout = timeout
        self.name = name
        managed = "lifecycle" in manifest.channels and "heartbeat" in manifest.channels
        self._monitor: _Monitor | None = _Monitor(self) if managed else None
        self._validator = _Validator(manifest)
        self._seq: dict[str, int] = defaultdict(int)
        self._module: types.ModuleType | None = None
        self._taps: list[t.Callable[[str, dict[str, t.Any]], None]] = []  # recorders: (direction, message)
        if protocol is not None:
            self._check_protocol(protocol)

    @property
    def module(self) -> types.ModuleType:
        """The protocol module built from the server's manifest (``comrx.load``): models and the protocol class,
        for talking to a server without its generated code."""
        if self._module is None:
            self._module = load(self.manifest)
        return self._module

    def _check_protocol(self, protocol: type[Protocol]) -> None:
        name, version = protocol.__protocol_name__, protocol.__protocol_version__
        if name != self.manifest.protocol:
            raise TypeError(f"server speaks {self.manifest.protocol}, not {name}")
        if (version or "").split(".")[0] != self.manifest.version.split(".")[0]:
            raise TypeError(f"server is {self.manifest.protocol} {self.manifest.version}; client expects {version}")

    # -- typed API ----------------------------------------------------------
    async def invoke(self, operation: Rpc[TReq, TRep], request: TReq) -> Reply[TRep]:
        """Call ``operation`` and return its reply. Errors are values, like HTTP responses: an error reply or a
        timeout returns a ``Reply`` with ``error`` set; ``reply.raise_from_error()`` raises ``RemoteError`` or
        returns the payload. Only misuse raises here (``ParamsError``, an unknown operation, a closed client)."""
        spec = self.manifest.operations.get(operation.name)
        if spec is None or spec.request != operation.request.__name__ or spec.reply != operation.reply.__name__:
            raise TypeError(f"server {self.manifest.protocol} has no operation matching {operation}")
        raw = await self._request(
            operation.name, request.model_dump(mode="json"), {e.__name__: e for e in operation.errors}
        )
        if raw.error is not None:
            typed = Reply[operation.reply](  # type: ignore[name-defined]
                name=raw.name, id=raw.id, timestamp=raw.timestamp, source=raw.source, payload=None
            )
        else:
            typed = Reply[operation.reply].model_validate(dump(raw))  # type: ignore[name-defined]
        typed.error, typed.request, typed.received_at, typed.declared = (
            raw.error,
            raw.request,
            raw.received_at,
            raw.declared,
        )
        return t.cast(Reply[TRep], typed)

    def listen(self, channel: Channel[TPay]) -> Subscription[Event[TPay]]:
        """Subscribe to a server-to-client channel; yields event messages.

        ``lifecycle`` starts with the current state and includes ``lost`` reported by this client.
        """
        self._check_channel(channel, Direction.SERVER_TO_CLIENT)
        model = Event[channel.payload]  # type: ignore[name-defined]
        if channel.name == "lifecycle" and self._monitor is not None:
            return Subscription(self._monitor.listen(), model.model_validate, dedupe=False)
        return Subscription(self._transport.events(channel.name), model.model_validate)

    @property
    def alive(self) -> bool | None:
        """True while the server's heartbeat arrives; False once lost or stopping; None before it is first seen."""
        if self._monitor is None or self._monitor.latest is None:
            return None
        return bool(self._monitor.latest["payload"]["state"] == "started")

    @property
    def clock_offset(self) -> float | None:
        """Estimated local clock minus the server's clock, in seconds, from heartbeat timestamps (it includes the
        shortest delivery delay seen, so it is an upper bound). None before the first heartbeat."""
        return self._monitor.clock_offset if self._monitor is not None else None

    @property
    def lifecycle(self) -> Lifecycle | None:
        """The server's latest lifecycle, including ``lost`` reported by this client."""
        latest = self._monitor.latest if self._monitor is not None else None
        return Lifecycle.model_validate(latest["payload"]) if latest is not None else None

    async def send(self, channel: Channel[TPay], payload: TPay) -> None:
        """Send on a client-to-server channel."""
        self._check_channel(channel, Direction.CLIENT_TO_SERVER)
        await self._notify(channel.name, payload.model_dump(mode="json"))

    def _check_channel(self, channel: Channel[t.Any], direction: Direction) -> None:
        spec = self.manifest.channels.get(channel.name)
        if spec is None or spec.payload != channel.payload.__name__:
            raise TypeError(f"server {self.manifest.protocol} has no channel matching {channel}")
        if spec.direction is not direction:
            raise TypeError(f"'{channel.name}' is {spec.direction}")

    # -- wire ---------------------------------------------------------------
    async def _request(self, name: str, payload: dict[str, t.Any], errors: dict[str, type[BaseModel]]) -> Reply[t.Any]:
        spec = self.manifest.operations[name]
        self._validator.check(name, spec.request, payload)
        request = Request[t.Any](name=name, id=new_id(), source=self.name, payload=payload)
        self._tapped("out", dump(request))
        try:
            raw = await self._transport.request(dump(request), self.timeout)
        except TimeoutError:
            info = ErrorInfo(code=ErrorCode.TIMEOUT, message=f"no reply within {self.timeout} s")
            return Reply[t.Any](
                name=name, id=request.id, source=self.name, error=info, request=request, received_at=utcnow()
            )
        self._tapped("in", raw)
        message = parse_message(raw)
        received_at = message.received_at or utcnow()
        if isinstance(message, ErrorReply):
            info = message.payload
            model = errors.get(info.code) if info.code in spec.errors else None
            return Reply[t.Any](
                name=message.name,
                id=message.id,
                timestamp=message.timestamp,
                source=message.source,
                error=info,
                request=request,
                received_at=received_at,
                declared=model.model_validate(info.data or {}) if model else None,
            )
        if not isinstance(message, Reply):
            info = ErrorInfo(code=ErrorCode.INTERNAL_ERROR, message=f"expected a reply, got {message.kind}")
            return Reply[t.Any](
                name=name, id=request.id, source=self.name, error=info, request=request, received_at=received_at
            )
        message.request, message.received_at = request, received_at
        return message

    async def _notify(self, name: str, payload: dict[str, t.Any]) -> None:
        self._validator.check(name, self.manifest.channels[name].payload, payload)
        self._seq[name] += 1
        note = Notification[t.Any](name=name, seq=self._seq[name], source=self.name, payload=payload)
        self._tapped("out", dump(note))
        await asyncio.wait_for(self._transport.notify(dump(note)), self.timeout)  # not sent if the server is gone

    def _tapped(self, direction: str, raw: dict[str, t.Any]) -> None:
        for tap in self._taps:
            try:
                tap(direction, raw)
            except Exception:
                logger.exception("recorder failed")

    async def close(self) -> None:
        if self._monitor is not None:
            await self._monitor.stop()
        await self._transport.close()

    async def __aenter__(self) -> t.Self:
        return self

    async def __aexit__(self, *exc: object) -> None:
        await self.close()


async def connect(
    url: str, protocol: type[Protocol] | None = None, timeout: float = 10.0, name: str | None = None
) -> Client:
    """Connect to ``zmq://host[:port]`` or ``http://host[:port]`` and build a client from its manifest.

    Without a port, the protocol's spec gives it (``endpoints``).
    """
    parsed = urlparse(url)
    ports = protocol.spec().endpoints if protocol is not None and protocol.__protocol_spec__ is not None else None
    if parsed.scheme == "zmq":
        transport: t.Any = ZmqClientTransport(url, ports.zmq.rpc if ports else None)
    elif parsed.scheme in ("http", "https"):
        if parsed.port is None and ports is not None:
            url = f"{parsed.scheme}://{parsed.hostname}:{ports.http.port}{parsed.path}"
        from .transports import HttpClientTransport  # the http extra

        transport = HttpClientTransport(url)
    else:
        raise ValueError(f"unsupported scheme '{parsed.scheme}'")
    name = name or f"client-{new_id()[:6]}"
    await transport.open()
    try:
        request = Request[t.Any](name="describe", source=name, payload={})
        reply = parse_message(await transport.request(dump(request), timeout))
        manifest = load_spec(reply.payload, name=f"{url} manifest")
    except BaseException:
        await transport.close()
        raise
    transport.bind_endpoints(manifest.bound)
    client = Client(transport, manifest, protocol, timeout, name)
    if client._monitor is not None:
        client._monitor.start()
    return client
