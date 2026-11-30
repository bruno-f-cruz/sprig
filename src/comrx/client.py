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
import logging
import typing as t
from collections import defaultdict
from urllib.parse import urlparse

import jsonschema
from pydantic import BaseModel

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

    def __init__(self, events: t.AsyncIterator[dict[str, t.Any]], convert: t.Callable[[dict[str, t.Any]], T]) -> None:
        self._events = events
        self._convert = convert
        self.last_seq = 0
        self.dropped = 0

    def __aiter__(self) -> Subscription[T]:
        return self

    async def __anext__(self) -> T:
        while True:
            event = await self._events.__anext__()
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


class Client:
    def __init__(
        self, transport: t.Any, manifest: Manifest, protocol: type[Protocol] | None, timeout: float, name: str
    ) -> None:
        self._transport = transport
        self.manifest = manifest
        self.protocol = protocol
        self.timeout = timeout
        self.name = name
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
        reply = await self._request(operation.name, request.model_dump(mode="json"), {e.__name__: e for e in operation.errors})
        return Reply[operation.reply].model_validate(dump(reply))  # type: ignore[name-defined]

    def listen(self, channel: Channel[TPay]) -> Subscription[Event[TPay]]:
        """Subscribe to a server-to-client channel; yields event messages."""
        self._check_channel(channel, Direction.SERVER_TO_CLIENT)
        model = Event[channel.payload]  # type: ignore[name-defined]
        return Subscription(self._transport.events(channel.name), model.model_validate)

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
            raise RemoteError(info.code, info.message, info.data, model.model_validate(info.data or {}) if model else None)
        if not isinstance(message, Reply):
            raise RemoteError("internal_error", f"expected a reply, got {message.kind}")
        return message

    async def _notify(self, name: str, payload: dict[str, t.Any]) -> None:
        self._validator.check(name, self.manifest.channels[name].payload, payload)
        self._seq[name] += 1
        note = Notification[t.Any](name=name, seq=self._seq[name], source=self.name, payload=payload)
        await self._transport.notify(dump(note))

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
        call.__doc__ = f"{spec.request} -> {spec.reply}" + (f"; errors: {', '.join(spec.errors)}" if spec.errors else "")
        return call

    def _make_subscribe(self, name: str) -> t.Callable[[], Subscription[t.Any]]:
        spec = self.manifest.channels[name]

        def subscribe() -> Subscription[t.Any]:
            return Subscription(self._transport.events(name), lambda e: self._to_value(spec.payload, e["payload"]))

        subscribe.__name__ = name
        return subscribe

    def _make_publish(self, name: str) -> t.Callable[..., t.Awaitable[None]]:
        async def publish(*args: t.Any, **kwargs: t.Any) -> None:
            await self._notify(name, self._to_params(args, kwargs))

        publish.__name__ = name
        return publish

    async def close(self) -> None:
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
    return Client(transport, manifest, protocol, timeout, name)
