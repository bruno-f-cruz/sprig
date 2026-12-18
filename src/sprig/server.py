"""Transport-independent server: dispatches requests, publishes events, routes inbound channels."""

from __future__ import annotations

import asyncio
import inspect
import logging
import typing as t
from collections import defaultdict
from dataclasses import dataclass
from datetime import datetime

from pydantic import BaseModel, ValidationError

from .base import SERVER_MANAGED, Heartbeat, Lifecycle, LifecycleState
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
    utcnow,
)
from .protocol import Channel, Direction, Protocol, ProtocolError, Rpc
from .spec import ALIVE, DESCRIBE, HEARTBEAT, LIFECYCLE, Spec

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


MISSED_HEARTBEATS = 3
"""Heartbeat periods of silence before a server marks a client gone (and a client marks a server lost)."""


@dataclass(frozen=True)
class ClientInfo:
    """A client as the server last heard from it."""

    name: str
    last_seen: datetime
    alive: bool


class Server:
    """Serves a protocol. For protocols built on ``BaseProtocol`` it also, without user code: announces
    ``lifecycle`` started/stopping, re-sends the heartbeat status every ``heartbeat_period`` seconds, and answers requests still running at stop
    (``server_stopped``).
    """

    def __init__(
        self, protocol: type[Protocol], name: str | None = None, timeout: float = 10.0, heartbeat_period: float = 1.0
    ) -> None:
        self.protocol = protocol
        self.name = name or protocol.__protocol_name__ or protocol.__name__
        self.timeout = timeout
        self.heartbeat_period = heartbeat_period
        self.instance = new_id()
        self._status = Heartbeat()
        self._heartbeat_task: asyncio.Task[None] | None = None
        self._last_seen: dict[str, datetime] = {}
        self._taps: list[t.Callable[[str, dict[str, t.Any]], None]] = []  # recorders: (direction, message)
        self._handlers: dict[str, Handler[t.Any, t.Any]] = {}
        self._sequential: set[str] = set()
        self._locks: dict[str, asyncio.Lock] = {}
        self._running: set[asyncio.Task[t.Any]] = set()  # sequential handlers; stop cancels them, timeouts do not
        self._seq: dict[str, int] = defaultdict(int)
        self._retained: dict[str, dict[str, t.Any]] = {}
        self._inbound: dict[str, list[asyncio.Queue[Notification[t.Any]]]] = defaultdict(list)
        self._transports: list[ServerTransport] = []
        self._stopping = False

    # -- declaring handlers -------------------------------------------------
    def handle(
        self, operation: Rpc[TReq, TRep], *, sequential: bool = False
    ) -> t.Callable[[Handler[TReq, TRep]], Handler[TReq, TRep]]:
        """Register the handler of ``operation``: ``@server.handle(FipProtocol.start)``. With ``sequential``, its
        requests run one at a time in arrival order; the timeout counts from arrival, and a request that times out
        while queued never runs."""
        op = self._operation(operation)

        def register(fn: Handler[TReq, TRep]) -> Handler[TReq, TRep]:
            if op.name in self._handlers:
                raise ProtocolError(f"'{op.name}' already has a handler")
            self._handlers[op.name] = fn
            if sequential:
                self._sequential.add(op.name)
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

    def manifest(self) -> Spec:
        """The protocol's spec with ``handled`` per operation and the addresses bound (what ``describe`` returns)."""
        m = self.protocol.spec().model_copy(deep=True)
        for name, op in m.operations.items():
            op.handled = name in self._handlers
        for tr in self._transports:
            m.bound.update(tr.endpoints())
        return m

    # -- lifecycle ----------------------------------------------------------
    async def start(self, *transports: ServerTransport) -> None:
        missing = set(self.protocol.__operations__) - set(self._handlers)
        if missing:
            # Allowed, as in Bonsai: callers get method_not_found and describe says handled: false.
            logger.warning("%s: no handler for %s; callers get method_not_found", self.name, ", ".join(sorted(missing)))
        self._stopping = False
        self._locks.clear()
        for tr in transports:
            await tr.start(self)
            self._transports.append(tr)
        if self._managed:
            await self._publish(LIFECYCLE, self._lifecycle(LifecycleState.STARTED))
            await self._publish(HEARTBEAT, self._status)
            if self.heartbeat_period > 0:
                self._heartbeat_task = asyncio.create_task(self._heartbeat_loop())

    async def stop(self) -> None:
        self._stopping = True  # every transport refuses new requests from here on, while each one flushes in turn
        if self._heartbeat_task is not None:
            self._heartbeat_task.cancel()
            self._heartbeat_task = None
        if self._managed and self._transports:
            await self._publish(LIFECYCLE, self._lifecycle(LifecycleState.STOPPING))
        for tr in self._transports:
            await tr.stop()  # answers requests still running with server_stopped, flushes, closes
        self._transports.clear()
        for task in list(self._running):
            task.cancel()

    @property
    def _managed(self) -> bool:
        return LIFECYCLE in self.protocol.__channels__ and HEARTBEAT in self.protocol.__channels__

    def _lifecycle(self, state: LifecycleState) -> Lifecycle:
        return Lifecycle(state=state, instance=self.instance, heartbeat_period_s=self.heartbeat_period)

    async def _heartbeat_loop(self) -> None:
        while True:
            await asyncio.sleep(self.heartbeat_period)
            await self._publish(HEARTBEAT, self._status)

    @property
    def clients(self) -> dict[str, ClientInfo]:
        """Clients heard from, by name, and whether each is alive (heard within 3 heartbeat periods). Internal state:
        nothing is published."""
        now = utcnow()
        window = MISSED_HEARTBEATS * self.heartbeat_period
        return {
            name: ClientInfo(name, seen, window <= 0 or (now - seen).total_seconds() <= window)
            for name, seen in self._last_seen.items()
        }

    def _seen(self, source: str) -> None:
        if source:
            self._last_seen[source] = utcnow()

    @property
    def stopping(self) -> bool:
        """True from the start of ``stop``: new requests get ``server_stopped`` and notifications are dropped."""
        return self._stopping

    def stopped_error(self, id_: str, name: str) -> dict[str, t.Any]:
        """The error sent to a request still running when the server stops."""
        error = self._stopped(id_, name)
        self._tapped("out", error)
        return error

    def _stopped(self, id_: str, name: str) -> dict[str, t.Any]:
        return self._error(id_, name, ErrorCode.SERVER_STOPPED, "the server stopped before answering")

    # -- request/reply ------------------------------------------------------
    def _tapped(self, direction: str, raw: t.Any) -> None:
        if isinstance(raw, dict):
            for tap in self._taps:
                try:
                    tap(direction, raw)
                except Exception:
                    logger.exception("recorder failed")

    async def dispatch(self, raw: t.Any) -> dict[str, t.Any]:
        """Answer one request envelope. Always returns exactly one reply or error envelope."""
        self._tapped("in", raw)
        reply = await self._dispatch(raw)
        self._tapped("out", reply)
        return reply

    async def _dispatch(self, raw: t.Any) -> dict[str, t.Any]:
        if self._stopping:
            fallback = raw if isinstance(raw, dict) else {}
            return self._stopped(str(fallback.get("id", "?")), str(fallback.get("name", "?")))
        try:
            req = parse_message(raw)
        except ValidationError as e:
            fallback = raw if isinstance(raw, dict) else {}
            return self._error(
                str(fallback.get("id", "?")), str(fallback.get("name", "?")), ErrorCode.INVALID_PARAMS, str(e)
            )
        self._seen(req.source)
        if not isinstance(req, Request):
            return self._error(
                getattr(req, "id", "?"), req.name, ErrorCode.INVALID_PARAMS, f"expected a request, got {req.kind}"
            )
        if req.name == DESCRIBE:
            return dump(
                Reply(name=req.name, id=req.id, source=self.name, payload=self.manifest().model_dump(mode="json"))
            )
        op = self.protocol.__operations__.get(req.name)
        handler = self._handlers.get(req.name)
        if op is None or handler is None:
            return self._error(req.id, req.name, ErrorCode.METHOD_NOT_FOUND, f"no operation '{req.name}'")
        try:
            typed = req.model_copy(update={"payload": op.request.model_validate(req.payload)})
        except ValidationError as e:
            return self._error(
                req.id, req.name, ErrorCode.INVALID_PARAMS, "invalid params", e.errors(include_url=False)
            )
        lock = self._locks.setdefault(op.name, asyncio.Lock()) if op.name in self._sequential else None
        try:
            if lock is not None:
                result = await asyncio.wait_for(self._one_at_a_time(lock, handler, typed), self.timeout)
            else:
                result = handler(typed)
                if inspect.isawaitable(result):
                    result = await asyncio.wait_for(result, self.timeout)
            if not isinstance(result, op.reply):
                result = op.reply.model_validate(result)
        except RpcFault as f:
            if type(f.error) not in op.errors:
                logger.error("%s raised undeclared error %s", op.name, type(f.error).__name__)
                return self._error(
                    req.id, req.name, ErrorCode.INTERNAL_ERROR, f"undeclared error {type(f.error).__name__}"
                )
            return self._error(req.id, req.name, type(f.error).__name__, str(f), f.error.model_dump(mode="json"))
        except TimeoutError:
            return self._error(req.id, req.name, ErrorCode.TIMEOUT, f"no reply within {self.timeout} s")
        except Exception as e:
            logger.exception("handler %s failed", op.name)
            return self._error(req.id, req.name, ErrorCode.INTERNAL_ERROR, repr(e))
        return dump(Reply(name=req.name, id=req.id, source=self.name, payload=result))

    async def _one_at_a_time(
        self, lock: asyncio.Lock, handler: Handler[t.Any, t.Any], request: Request[t.Any]
    ) -> t.Any:
        """Runs the handler once the previous request of its operation finished. A timeout while queued cancels the
        wait, so the handler never runs; a timeout while running answers the caller, and the next request still waits
        for this handler to finish."""
        await lock.acquire()
        task = asyncio.ensure_future(_call(handler, request))
        self._running.add(task)

        def done(finished: asyncio.Task[t.Any]) -> None:
            self._running.discard(finished)
            lock.release()

        task.add_done_callback(done)
        return await asyncio.shield(task)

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
        if ch.name in SERVER_MANAGED:
            raise ProtocolError(f"'{ch.name}' is published by the server automatically")
        if ch.direction is not Direction.SERVER_TO_CLIENT:
            raise ProtocolError(f"'{ch.name}' is {ch.direction}; the server cannot publish to it")
        await self._publish(ch.name, payload)

    async def _publish(self, name: str, payload: BaseModel | dict[str, t.Any]) -> None:
        ch = self.protocol.__channels__[name]
        model = payload if isinstance(payload, ch.payload) else ch.payload.model_validate(payload)
        if ch.name == HEARTBEAT:
            self._status = t.cast(Heartbeat, model)  # the status the heartbeat loop keeps re-sending
        self._seq[ch.name] += 1
        event = dump(Event(name=ch.name, seq=self._seq[ch.name], source=self.name, payload=model))
        if ch.retain_last:
            self._retained[ch.name] = event
        self._tapped("out", event)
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
        if self._stopping:
            return
        if isinstance(raw, dict):
            self._seen(str(raw.get("source", "")))
            if raw.get("name") == ALIVE:
                return  # a sign of life, nothing more
        self._tapped("in", raw)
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


async def _call(handler: Handler[t.Any, t.Any], request: Request[t.Any]) -> t.Any:
    result = handler(request)
    return await result if inspect.isawaitable(result) else result
