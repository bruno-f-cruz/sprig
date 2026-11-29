"""Transport-independent server: dispatches requests, publishes events, routes inbound channels."""

from __future__ import annotations

import asyncio
import inspect
import logging
import typing as t
import uuid
from collections import defaultdict
from datetime import UTC, datetime

from pydantic import BaseModel, ValidationError

from .envelope import ErrorCode, Event, Notification, RpcError, RpcReply, RpcRequest
from .manifest import Manifest, build_manifest
from .protocol import Direction, Protocol, ProtocolError

logger = logging.getLogger(__name__)

Handler = t.Callable[[t.Any], t.Any]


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
    def __init__(self, protocol: type[Protocol]) -> None:
        self.protocol = protocol
        self._handlers: dict[str, Handler] = {}
        self._seq: dict[str, int] = defaultdict(int)
        self._retained: dict[str, dict[str, t.Any]] = {}
        self._inbound: dict[str, list[asyncio.Queue[BaseModel]]] = defaultdict(list)
        self._transports: list[ServerTransport] = []

    # -- declaring handlers -------------------------------------------------
    def handler(self, name: str) -> t.Callable[[Handler], Handler]:
        if name not in self.protocol.__operations__:
            raise ProtocolError(f"{self.protocol.__name__} has no operation '{name}'")

        def register(fn: Handler) -> Handler:
            self._handlers[name] = fn
            return fn

        return register

    def manifest(self) -> Manifest:
        m = build_manifest(self.protocol)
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
        try:
            req = RpcRequest.model_validate(raw)
        except ValidationError as e:
            return self._error(
                str(raw.get("id", "?")) if isinstance(raw, dict) else "?", ErrorCode.INVALID_PARAMS, str(e)
            )
        if req.method == "describe":
            return RpcReply(id=req.id, result=self.manifest().model_dump(mode="json")).model_dump(
                mode="json", exclude_none=True
            )
        op = self.protocol.__operations__.get(req.method)
        if op is None:
            return self._error(req.id, ErrorCode.METHOD_NOT_FOUND, f"no operation '{req.method}'")
        try:
            params = op.request.model_validate(req.params)
        except ValidationError as e:
            return self._error(req.id, ErrorCode.INVALID_PARAMS, "invalid params", e.errors(include_url=False))
        try:
            result = self._handlers[op.name](params)
            if inspect.isawaitable(result):
                result = await result
            if not isinstance(result, op.reply):
                result = op.reply.model_validate(result)
        except RpcFault as f:
            if type(f.error) not in op.errors:
                logger.error("%s raised undeclared error %s", op.name, type(f.error).__name__)
                return self._error(req.id, ErrorCode.INTERNAL_ERROR, f"undeclared error {type(f.error).__name__}")
            return self._error(req.id, type(f.error).__name__, str(f), f.error.model_dump(mode="json"))
        except Exception as e:
            logger.exception("handler %s failed", op.name)
            return self._error(req.id, ErrorCode.INTERNAL_ERROR, repr(e))
        return RpcReply(id=req.id, result=result.model_dump(mode="json")).model_dump(mode="json", exclude_none=True)

    @staticmethod
    def _error(id_: str, code: str, message: str, data: t.Any = None) -> dict[str, t.Any]:
        return RpcReply(id=id_, error=RpcError(code=code, message=message, data=data)).model_dump(
            mode="json", exclude_none=True
        )

    # -- server-to-client channels -------------------------------------------
    async def publish(self, channel: str, payload: BaseModel | dict[str, t.Any]) -> None:
        ch = self.protocol.__channels__.get(channel)
        if ch is None:
            raise ProtocolError(f"no channel '{channel}'")
        if ch.direction is not Direction.SERVER_TO_CLIENT:
            raise ProtocolError(f"'{channel}' is {ch.direction}; the server cannot publish to it")
        model = payload if isinstance(payload, ch.payload) else ch.payload.model_validate(payload)
        self._seq[channel] += 1
        event = Event(
            channel=channel, seq=self._seq[channel], timestamp=datetime.now(UTC), payload=model.model_dump(mode="json")
        ).model_dump(mode="json")
        if ch.retain_last:
            self._retained[channel] = event
        for tr in self._transports:
            await tr.send_event(event)

    def retained(self, channel: str) -> dict[str, t.Any] | None:
        return self._retained.get(channel)

    # -- client-to-server channels -------------------------------------------
    def receive(self, channel: str) -> t.AsyncIterator[BaseModel]:
        ch = self.protocol.__channels__.get(channel)
        if ch is None or ch.direction is not Direction.CLIENT_TO_SERVER:
            raise ProtocolError(f"'{channel}' is not a client-to-server channel")
        queue: asyncio.Queue[BaseModel] = asyncio.Queue()
        self._inbound[channel].append(queue)

        async def gen() -> t.AsyncIterator[BaseModel]:
            try:
                while True:
                    yield await queue.get()
            finally:
                self._inbound[channel].remove(queue)

        return gen()

    async def on_notification(self, raw: t.Any) -> None:
        try:
            note = Notification.model_validate(raw)
            ch = self.protocol.__channels__[note.notify]
            if ch.direction is not Direction.CLIENT_TO_SERVER:
                raise ProtocolError(f"'{note.notify}' is not client-to-server")
            payload = ch.payload.model_validate(note.payload)
        except (ValidationError, KeyError, ProtocolError) as e:
            logger.warning("dropped invalid notification: %s", e)
            return
        for q in self._inbound[note.notify]:
            q.put_nowait(payload)


def new_id() -> str:
    return uuid.uuid4().hex[:12]
