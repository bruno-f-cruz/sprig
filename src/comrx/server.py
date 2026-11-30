"""Transport-independent server: dispatches requests, publishes events, routes inbound channels."""

from __future__ import annotations

import asyncio
import inspect
import logging
import typing as t
from collections import defaultdict

from pydantic import BaseModel, ValidationError

from .envelope import (
    ErrorCode,
    ErrorInfo,
    ErrorReply,
    Event,
    Notification,
    Reply,
    Request,
    dump,
    new_id,
    parse_message,
)
from .manifest import Manifest, build_manifest
from .protocol import Channel, Direction, Protocol, ProtocolError, Rpc

logger = logging.getLogger(__name__)

TReq = t.TypeVar("TReq", bound=BaseModel)
TRep = t.TypeVar("TRep", bound=BaseModel)
TPay = t.TypeVar("TPay", bound=BaseModel)

Handler: t.TypeAlias = t.Callable[[Request[TReq]], TRep | t.Awaitable[TRep]]

__all__ = ["RpcFault", "Server", "ServerTransport", "new_id"]


class RpcFault(Exception):
    """Raise from a handler to return one of the operation's declared errors."""

    def __init__(self, error: BaseModel, message: str | None = None) -> None:
        super().__init__(message or type(error).__name__)
        self.error = error


class ServerTransport(t.Protocol):
    async def start(self, server: Server) -> None: ...
    async def stop(self) -> None: ...
    async def send_event(self, event: dict[str, t.Any]) -> None: ...
    def endpoints(self) -> dict[str, str]: ...


class Server:
    def __init__(self, protocol: type[Protocol], name: str | None = None, timeout: float = 10.0) -> None:
        self.protocol = protocol
        self.name = name or protocol.__protocol_name__ or protocol.__name__
        self.timeout = timeout
        self._handlers: dict[str, Handler[t.Any, t.Any]] = {}
        self._seq: dict[str, int] = defaultdict(int)
        self._retained: dict[str, dict[str, t.Any]] = {}
        self._inbound: dict[str, list[asyncio.Queue[Notification[t.Any]]]] = defaultdict(list)
        self._transports: list[ServerTransport] = []

    # -- declaring handlers -------------------------------------------------
    def handle(self, operation: Rpc[TReq, TRep]) -> t.Callable[[Handler[TReq, TRep]], Handler[TReq, TRep]]:
        """Register the handler of ``operation``: ``@server.handle(FipProtocol.start)``."""
        op = self._operation(operation)

        def register(fn: Handler[TReq, TRep]) -> Handler[TReq, TRep]:
            if op.name in self._handlers:
                raise ProtocolError(f"'{op.name}' already has a handler")
            self._handlers[op.name] = fn
            return fn

        return register

    def _operation(self, operation: Rpc[t.Any, t.Any] | str) -> Rpc[t.Any, t.Any]:
        name = operation if isinstance(operation, str) else operation.name
        op = self.protocol.__operations__.get(name)
        if op is None or (not isinstance(operation, str) and op != operation):
            raise ProtocolError(f"{self.protocol.__name__} has no operation {name!r}")
        return op

    def _channel(self, channel: Channel[t.Any] | str) -> Channel[t.Any]:
        name = channel if isinstance(channel, str) else channel.name
        ch = self.protocol.__channels__.get(name)
        if ch is None or (not isinstance(channel, str) and ch != channel):
            raise ProtocolError(f"{self.protocol.__name__} has no channel {name!r}")
        return ch

    def manifest(self) -> Manifest:
        m = build_manifest(self.protocol)
        for name, spec in m.operations.items():
            spec.handled = name in self._handlers
        for tr in self._transports:
            m.endpoints.update(tr.endpoints())
        return m

    # -- lifecycle ----------------------------------------------------------
    async def start(self, *transports: ServerTransport) -> None:
        missing = set(self.protocol.__operations__) - set(self._handlers)
        if missing:
            raise ProtocolError(f"no handler for: {', '.join(sorted(missing))}")
        for tr in transports:
            await tr.start(self)
            self._transports.append(tr)

    async def stop(self) -> None:
        for tr in self._transports:
            await tr.stop()
        self._transports.clear()

    # -- request/reply ------------------------------------------------------
    async def dispatch(self, raw: t.Any) -> dict[str, t.Any]:
        """Answer one request envelope. Always returns exactly one reply or error envelope."""
        try:
            req = parse_message(raw)
        except ValidationError as e:
            fallback = raw if isinstance(raw, dict) else {}
            return self._error(str(fallback.get("id", "?")), str(fallback.get("name", "?")), ErrorCode.INVALID_PARAMS, str(e))
        if not isinstance(req, Request):
            return self._error(getattr(req, "id", "?"), req.name, ErrorCode.INVALID_PARAMS, f"expected a request, got {req.kind}")
        if req.name == "describe":
            return dump(Reply(name=req.name, id=req.id, source=self.name, payload=self.manifest().model_dump(mode="json")))
        op = self.protocol.__operations__.get(req.name)
        handler = self._handlers.get(req.name)
        if op is None or handler is None:
            return self._error(req.id, req.name, ErrorCode.METHOD_NOT_FOUND, f"no operation '{req.name}'")
        try:
            typed = req.model_copy(update={"payload": op.request.model_validate(req.payload)})
        except ValidationError as e:
            return self._error(req.id, req.name, ErrorCode.INVALID_PARAMS, "invalid params", e.errors(include_url=False))
        try:
            result = handler(typed)
            if inspect.isawaitable(result):
                result = await asyncio.wait_for(result, self.timeout)
            if not isinstance(result, op.reply):
                result = op.reply.model_validate(result)
        except RpcFault as f:
            if type(f.error) not in op.errors:
                logger.error("%s raised undeclared error %s", op.name, type(f.error).__name__)
                return self._error(req.id, req.name, ErrorCode.INTERNAL_ERROR, f"undeclared error {type(f.error).__name__}")
            return self._error(req.id, req.name, type(f.error).__name__, str(f), f.error.model_dump(mode="json"))
        except TimeoutError:
            return self._error(req.id, req.name, ErrorCode.TIMEOUT, f"no reply within {self.timeout} s")
        except Exception as e:
            logger.exception("handler %s failed", op.name)
            return self._error(req.id, req.name, ErrorCode.INTERNAL_ERROR, repr(e))
        return dump(Reply(name=req.name, id=req.id, source=self.name, payload=result))

    def _error(self, id_: str, name: str, code: str, message: str, data: t.Any = None) -> dict[str, t.Any]:
        info = ErrorInfo(code=code, message=message, data=data)
        return dump(ErrorReply(name=name, id=id_, source=self.name, payload=info))

    # -- server-to-client channels -------------------------------------------
    @t.overload
    async def publish(self, channel: Channel[TPay], payload: TPay) -> None: ...
    @t.overload
    async def publish(self, channel: str, payload: BaseModel | dict[str, t.Any]) -> None: ...
    async def publish(self, channel: Channel[t.Any] | str, payload: BaseModel | dict[str, t.Any]) -> None:
        ch = self._channel(channel)
        if ch.direction is not Direction.SERVER_TO_CLIENT:
            raise ProtocolError(f"'{ch.name}' is {ch.direction}; the server cannot publish to it")
        model = payload if isinstance(payload, ch.payload) else ch.payload.model_validate(payload)
        self._seq[ch.name] += 1
        event = dump(Event(name=ch.name, seq=self._seq[ch.name], source=self.name, payload=model))
        if ch.retain_last:
            self._retained[ch.name] = event
        for tr in self._transports:
            await tr.send_event(event)

    def retained(self, channel: str) -> dict[str, t.Any] | None:
        return self._retained.get(channel)

    # -- client-to-server channels -------------------------------------------
    @t.overload
    def receive(self, channel: Channel[TPay]) -> t.AsyncIterator[Notification[TPay]]: ...
    @t.overload
    def receive(self, channel: str) -> t.AsyncIterator[Notification[t.Any]]: ...
    def receive(self, channel: Channel[t.Any] | str) -> t.AsyncIterator[Notification[t.Any]]:
        ch = self._channel(channel)
        if ch.direction is not Direction.CLIENT_TO_SERVER:
            raise ProtocolError(f"'{ch.name}' is not a client-to-server channel")
        queue: asyncio.Queue[Notification[t.Any]] = asyncio.Queue()
        self._inbound[ch.name].append(queue)

        async def gen() -> t.AsyncIterator[Notification[t.Any]]:
            try:
                while True:
                    yield await queue.get()
            finally:
                self._inbound[ch.name].remove(queue)

        return gen()

    async def on_notification(self, raw: t.Any) -> None:
        try:
            note = parse_message(raw)
            if not isinstance(note, Notification):
                raise ProtocolError(f"expected a notification, got {note.kind}")
            ch = self._channel(note.name)
            if ch.direction is not Direction.CLIENT_TO_SERVER:
                raise ProtocolError(f"'{note.name}' is not client-to-server")
            typed = note.model_copy(update={"payload": ch.payload.model_validate(note.payload)})
        except (ValidationError, ProtocolError) as e:
            logger.warning("dropped invalid notification: %s", e)
            return
        for q in self._inbound[note.name]:
            q.put_nowait(typed)
