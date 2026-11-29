"""Runtime client built from a server's manifest.

``await connect(url)`` asks the server to ``describe`` itself and builds
``client.call.<operation>``, ``client.subscribe.<channel>`` and ``client.publish.<channel>``
from the answer. Values are checked against the manifest's JSON Schema and returned as
``Record`` objects (attribute access). Pass ``protocol=`` to get pydantic models instead.
"""

from __future__ import annotations

import asyncio
import logging
import typing as t
from urllib.parse import urlparse

import jsonschema
from pydantic import BaseModel

from .manifest import Manifest
from .protocol import Direction, Protocol
from .server import new_id
from .transports.http import HttpClientTransport
from .transports.zmq import ZmqClientTransport

logger = logging.getLogger(__name__)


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
        self.error = error  # typed error model when the client was built with protocol=


class ParamsError(ValueError):
    """Arguments did not match the operation's request schema (caught before sending)."""


class _Validator:
    def __init__(self, manifest: Manifest) -> None:
        self._manifest = manifest
        self._cache: dict[str, jsonschema.protocols.Validator] = {}

    def errors(self, type_name: str, value: t.Any) -> list[str]:
        v = self._cache.get(type_name)
        if v is None:
            schema = self._manifest.type_schema(type_name)
            v = self._cache[type_name] = jsonschema.Draft202012Validator(schema)
        return [f"{'.'.join(map(str, e.absolute_path)) or '<root>'}: {e.message}" for e in v.iter_errors(value)]


class Subscription:
    """Async iterator over a channel. Drops duplicate seqs and counts gaps."""

    def __init__(self, events: t.AsyncIterator[dict[str, t.Any]], convert: t.Callable[[t.Any], t.Any]) -> None:
        self._events = events
        self._convert = convert
        self.last_seq = 0
        self.dropped = 0

    def __aiter__(self) -> Subscription:
        return self

    async def __anext__(self) -> t.Any:
        while True:
            event = await self._events.__anext__()
            seq = event["seq"]
            if seq <= self.last_seq:
                continue  # replayed retained value we already have
            if self.last_seq and seq > self.last_seq + 1:
                self.dropped += seq - self.last_seq - 1
                logger.warning("%s: missed %d event(s)", event["channel"], seq - self.last_seq - 1)
            self.last_seq = seq
            return self._convert(event["payload"])

    async def first(self, predicate: t.Callable[[t.Any], bool] = lambda _: True, timeout: float | None = None) -> t.Any:
        async def scan() -> t.Any:
            async for value in self:
                if predicate(value):
                    return value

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
    def __init__(self, transport: t.Any, manifest: Manifest, protocol: type[Protocol] | None, timeout: float) -> None:
        self._transport = transport
        self.manifest = manifest
        self.protocol = protocol
        self.timeout = timeout
        self._validator = _Validator(manifest)
        self._models: dict[str, type[BaseModel]] = {}
        if protocol is not None:
            self._check_protocol(protocol)
            self._models = {m.__name__: m for m in protocol.models()}

        ops = manifest.operations
        chans = manifest.channels
        out = {n: c for n, c in chans.items() if c.direction is Direction.SERVER_TO_CLIENT}
        inb = {n: c for n, c in chans.items() if c.direction is Direction.CLIENT_TO_SERVER}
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
            params = self._to_params(args, kwargs)
            problems = self._validator.errors(spec.request, params)
            if problems:
                raise ParamsError(f"{name}({spec.request}): " + "; ".join(problems))
            reply = await self._transport.request({"id": new_id(), "method": name, "params": params}, self.timeout)
            error = reply.get("error")
            if error is not None:
                typed = None
                if error["code"] in spec.errors and error["code"] in self._models:
                    typed = self._models[error["code"]].model_validate(error.get("data") or {})
                raise RemoteError(error["code"], error["message"], error.get("data"), typed)
            return self._to_value(spec.reply, reply.get("result"))

        call.__name__ = name
        call.__doc__ = f"{spec.request} -> {spec.reply}" + (
            f"; errors: {', '.join(spec.errors)}" if spec.errors else ""
        )
        return call

    def _make_subscribe(self, name: str) -> t.Callable[[], Subscription]:
        spec = self.manifest.channels[name]

        def subscribe() -> Subscription:
            return Subscription(self._transport.events(name), lambda p: self._to_value(spec.payload, p))

        subscribe.__name__ = name
        return subscribe

    def _make_publish(self, name: str) -> t.Callable[..., t.Awaitable[None]]:
        spec = self.manifest.channels[name]

        async def publish(*args: t.Any, **kwargs: t.Any) -> None:
            payload = self._to_params(args, kwargs)
            problems = self._validator.errors(spec.payload, payload)
            if problems:
                raise ParamsError(f"{name}({spec.payload}): " + "; ".join(problems))
            await self._transport.notify(name, payload)

        publish.__name__ = name
        return publish

    async def close(self) -> None:
        await self._transport.close()

    async def __aenter__(self) -> t.Self:
        return self

    async def __aexit__(self, *exc: object) -> None:
        await self.close()


async def connect(url: str, protocol: type[Protocol] | None = None, timeout: float = 5.0) -> Client:
    """Connect to ``zmq://host:port`` or ``http://host:port`` and build a client from its manifest."""
    scheme = urlparse(url).scheme
    if scheme == "zmq":
        transport: t.Any = ZmqClientTransport(url)
    elif scheme in ("http", "https"):
        transport = HttpClientTransport(url)
    else:
        raise ValueError(f"unsupported scheme '{scheme}'")
    await transport.open()
    try:
        reply = await transport.request({"id": new_id(), "method": "describe", "params": {}}, timeout)
        manifest = Manifest.model_validate(reply["result"])
    except BaseException:
        await transport.close()
        raise
    transport.bind_endpoints(manifest.endpoints)
    return Client(transport, manifest, protocol, timeout)
