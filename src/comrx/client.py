"""Runtime client built from a server's manifest.

``await connect(url)`` asks the server to ``describe`` itself. Two ways to use the result:

- Typed, with the protocol class: ``invoke(FipProtocol.start, StartRequest(...))``,
  ``listen(FipProtocol.frames)``, ``send(FipProtocol.led_power, LedPower(...))``.
  Returns messages (``Reply[StartReply]``, ``Event[FrameStats]``) with their header.
- Dynamic, without it: ``client.call.start(...)``, ``client.subscribe.frames()``,
  ``client.publish.led_power(...)``. Returns payloads as ``Record`` objects, or pydantic
  models when ``connect(url, protocol=...)`` was given.

Values are checked against the manifest's JSON Schema before sending.
"""

from __future__ import annotations

import asyncio
import contextlib
import logging
import typing as t
from collections import defaultdict
from urllib.parse import urlparse

import jsonschema
from pydantic import BaseModel

from .base import Lifecycle
from .envelope import ErrorReply, Event, Notification, Reply, Request, dump, new_id, parse_message
from .manifest import Manifest
from .protocol import Channel, Direction, Protocol, Rpc
from .transports.http import HttpClientTransport
from .transports.zmq import ZmqClientTransport

logger = logging.getLogger(__name__)

T = t.TypeVar("T")
TReq = t.TypeVar("TReq", bound=BaseModel)
TRep = t.TypeVar("TRep", bound=BaseModel)
TPay = t.TypeVar("TPay", bound=BaseModel)


class Record(dict):  # type: ignore[type-arg]
    """A dict with attribute access, for results of an untyped client."""

    def __getattr__(self, name: str) -> t.Any:
        try:
            value = self[name]
        except KeyError:
            raise AttributeError(name) from None
        return Record(value) if isinstance(value, dict) else value

    def __repr__(self) -> str:
        return "Record(" + ", ".join(f"{k}={v!r}" for k, v in self.items()) + ")"


class RemoteError(Exception):
    def __init__(self, code: str, message: str, data: t.Any = None, error: BaseModel | None = None) -> None:
        super().__init__(f"{code}: {message}")
        self.code, self.message, self.data = code, message, data
        self.error = error  # the declared error's model, when the client knows it


class ParamsError(ValueError):
    """Arguments did not match the schema (caught before sending)."""


class _Validator:
    def __init__(self, manifest: Manifest) -> None:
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


class _Namespace:
    def __init__(self, kind: str, members: dict[str, t.Callable[..., t.Any]], hint: dict[str, str]) -> None:
        self._kind, self._members, self._hint = kind, members, hint

    def __getattr__(self, name: str) -> t.Callable[..., t.Any]:
        try:
            return self._members[name]
        except KeyError:
            extra = f" ({self._hint[name]})" if name in self._hint else ""
            raise AttributeError(f"no {self._kind} '{name}'{extra}") from None

    def __dir__(self) -> list[str]:
        return sorted(self._members)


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

    def start(self) -> None:
        self._tasks = [
            asyncio.create_task(self._watch_lifecycle()),
            asyncio.create_task(self._watch_heartbeat()),
            asyncio.create_task(self._watchdog()),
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

    async def _watch_heartbeat(self) -> None:
        async for _ in self._client._transport.events("heartbeat"):
            self._last_beat = self._now()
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
        self, transport: t.Any, manifest: Manifest, protocol: type[Protocol] | None, timeout: float, name: str
    ) -> None:
        self._transport = transport
        self.manifest = manifest
        self.protocol = protocol
        self.timeout = timeout
        self.name = name
        managed = "lifecycle" in manifest.channels and "heartbeat" in manifest.channels
        self._monitor: _Monitor | None = _Monitor(self) if managed else None
        self._validator = _Validator(manifest)
        self._models: dict[str, type[BaseModel]] = {}
        self._seq: dict[str, int] = defaultdict(int)
        if protocol is not None:
            self._check_protocol(protocol)
            self._models = {m.__name__: m for m in protocol.models()}

        ops = manifest.operations
        out = {n for n, c in manifest.channels.items() if c.direction is Direction.SERVER_TO_CLIENT}
        inb = {n for n, c in manifest.channels.items() if c.direction is Direction.CLIENT_TO_SERVER}
        self.call = _Namespace("operation", {n: self._make_call(n) for n in ops}, {})
        self.subscribe = _Namespace(
            "subscribable channel",
            {n: self._make_subscribe(n) for n in out},
            {n: "the client publishes to it" for n in inb},
        )
        self.publish = _Namespace(
            "publishable channel",
            {n: self._make_publish(n) for n in inb},
            {n: "only the server publishes to it" for n in out},
        )

    def _check_protocol(self, protocol: type[Protocol]) -> None:
        name, version = protocol.__protocol_name__, protocol.__protocol_version__
        if name != self.manifest.protocol:
            raise TypeError(f"server speaks {self.manifest.protocol}, not {name}")
        if (version or "").split(".")[0] != self.manifest.version.split(".")[0]:
            raise TypeError(f"server is {self.manifest.protocol} {self.manifest.version}; client expects {version}")

    # -- typed API ----------------------------------------------------------
    async def invoke(self, operation: Rpc[TReq, TRep], request: TReq) -> Reply[TRep]:
        """Call ``operation`` and return the reply message. Declared errors raise ``RemoteError`` with ``.error`` set."""
        spec = self.manifest.operations.get(operation.name)
        if spec is None or spec.request != operation.request.__name__ or spec.reply != operation.reply.__name__:
            raise TypeError(f"server {self.manifest.protocol} has no operation matching {operation}")
        reply = await self._request(
            operation.name, request.model_dump(mode="json"), {e.__name__: e for e in operation.errors}
        )
        return Reply[operation.reply].model_validate(dump(reply))  # type: ignore[name-defined]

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
        return self._monitor.latest["payload"]["state"] == "started"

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
        message = parse_message(await self._transport.request(dump(request), self.timeout))
        if isinstance(message, ErrorReply):
            info = message.payload
            model = errors.get(info.code) if info.code in spec.errors else None
            raise RemoteError(
                info.code, info.message, info.data, model.model_validate(info.data or {}) if model else None
            )
        if not isinstance(message, Reply):
            raise RemoteError("internal_error", f"expected a reply, got {message.kind}")
        return message

    async def _notify(self, name: str, payload: dict[str, t.Any]) -> None:
        self._validator.check(name, self.manifest.channels[name].payload, payload)
        self._seq[name] += 1
        note = Notification[t.Any](name=name, seq=self._seq[name], source=self.name, payload=payload)
        await asyncio.wait_for(self._transport.notify(dump(note)), self.timeout)  # not sent if the server is gone

    # -- dynamic API --------------------------------------------------------
    def _to_value(self, type_name: str, data: t.Any) -> t.Any:
        model = self._models.get(type_name)
        if model is not None:
            return model.model_validate(data)
        return Record(data) if isinstance(data, dict) else data

    @staticmethod
    def _to_params(args: tuple[t.Any, ...], kwargs: dict[str, t.Any]) -> dict[str, t.Any]:
        if args:
            if len(args) != 1 or kwargs:
                raise TypeError("pass one model/dict or keyword arguments")
            value = args[0]
            return value.model_dump(mode="json") if isinstance(value, BaseModel) else dict(value)
        return kwargs

    def _make_call(self, name: str) -> t.Callable[..., t.Awaitable[t.Any]]:
        spec = self.manifest.operations[name]

        async def call(*args: t.Any, **kwargs: t.Any) -> t.Any:
            reply = await self._request(name, self._to_params(args, kwargs), self._models)
            return self._to_value(spec.reply, reply.payload)

        call.__name__ = name
        call.__doc__ = f"{spec.request} -> {spec.reply}" + (
            f"; errors: {', '.join(spec.errors)}" if spec.errors else ""
        )
        return call

    def _make_subscribe(self, name: str) -> t.Callable[[], Subscription[t.Any]]:
        spec = self.manifest.channels[name]

        def subscribe() -> Subscription[t.Any]:
            convert = lambda e: self._to_value(spec.payload, e["payload"])
            if name == "lifecycle" and self._monitor is not None:
                return Subscription(self._monitor.listen(), convert, dedupe=False)
            return Subscription(self._transport.events(name), convert)

        subscribe.__name__ = name
        return subscribe

    def _make_publish(self, name: str) -> t.Callable[..., t.Awaitable[None]]:
        async def publish(*args: t.Any, **kwargs: t.Any) -> None:
            await self._notify(name, self._to_params(args, kwargs))

        publish.__name__ = name
        return publish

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
    """Connect to ``zmq://host:port`` or ``http://host:port`` and build a client from its manifest."""
    scheme = urlparse(url).scheme
    if scheme == "zmq":
        transport: t.Any = ZmqClientTransport(url)
    elif scheme in ("http", "https"):
        transport = HttpClientTransport(url)
    else:
        raise ValueError(f"unsupported scheme '{scheme}'")
    name = name or f"client-{new_id()[:6]}"
    await transport.open()
    try:
        request = Request[t.Any](name="describe", source=name, payload={})
        reply = parse_message(await transport.request(dump(request), timeout))
        manifest = Manifest.model_validate(reply.payload)
    except BaseException:
        await transport.close()
        raise
    transport.bind_endpoints(manifest.endpoints)
    client = Client(transport, manifest, protocol, timeout, name)
    if client._monitor is not None:
        client._monitor.start()
    return client
