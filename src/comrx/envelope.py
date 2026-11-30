"""Wire messages. Every message shares one header; only the framing differs per transport.

``name`` is the operation (request, reply, error) or channel (event, notification). The
payload type follows from ``(kind, name)`` through the manifest.
"""

from __future__ import annotations

import enum
import typing as t
import uuid
from datetime import UTC, datetime

from pydantic import BaseModel, Field, TypeAdapter

P = t.TypeVar("P")


class MessageKind(enum.StrEnum):
    REQUEST = "request"
    REPLY = "reply"
    ERROR = "error"
    EVENT = "event"
    NOTIFICATION = "notification"


class ErrorCode:
    METHOD_NOT_FOUND = "method_not_found"
    INVALID_PARAMS = "invalid_params"
    INTERNAL_ERROR = "internal_error"
    TIMEOUT = "timeout"
    NO_REPLY = "no_reply"
    EXPIRED = "expired"  # the request is older than the server's timeout: its caller has stopped waiting
    SERVER_STOPPED = "server_stopped"  # the server stopped before answering
    # Declared errors use the error type's name, e.g. "AlreadyRunning".


def utcnow() -> datetime:
    return datetime.now(UTC)


def new_id() -> str:
    return uuid.uuid4().hex[:12]


class Message(BaseModel, t.Generic[P]):
    """Root of every message."""

    kind: MessageKind
    name: str
    timestamp: datetime = Field(default_factory=utcnow)
    source: str = ""
    payload: P
    received_at: datetime | None = Field(default=None, exclude=True)
    """The receiver's clock when the message arrived (set by the transport; never sent)."""


class Request(Message[P]):
    kind: t.Literal[MessageKind.REQUEST] = MessageKind.REQUEST
    id: str = Field(default_factory=new_id)


E = t.TypeVar("E", bound=BaseModel)


class ErrorInfo(BaseModel):
    code: str
    message: str
    data: t.Any = None

    def as_(self, model: type[E]) -> E:
        """The error's data as a declared error model: ``reply.error.as_(AlreadyRunning)``."""
        return model.model_validate(self.data or {})


class RemoteError(Exception):
    """An error reply, raised by ``Reply.raise_from_error()``."""

    def __init__(self, code: str, message: str, data: t.Any = None, error: BaseModel | None = None) -> None:
        super().__init__(f"{code}: {message}")
        self.code, self.message, self.data = code, message, data
        self.error = error  # the declared error's model, when the client knows it


class Reply(Message[P]):
    """A reply. On the client, an error reply or a timeout is a Reply too, with ``error`` set and no payload.

    ``request``, ``error`` and ``declared`` are filled in by the client and never sent.
    """

    kind: t.Literal[MessageKind.REPLY] = MessageKind.REPLY
    id: str
    payload: P | None = None  # type: ignore[assignment]  # None exactly when error is set
    error: ErrorInfo | None = Field(default=None, exclude=True)
    request: Request[t.Any] | None = Field(default=None, exclude=True, repr=False)
    declared: BaseModel | None = Field(default=None, exclude=True, repr=False)

    @property
    def ok(self) -> bool:
        return self.error is None

    def raise_from_error(self) -> P:
        """The payload, or ``RemoteError`` if this is an error reply (like ``raise_for_status``)."""
        if self.error is not None:
            raise RemoteError(self.error.code, self.error.message, self.error.data, self.declared)
        return t.cast(P, self.payload)


class ErrorReply(Message[ErrorInfo]):
    kind: t.Literal[MessageKind.ERROR] = MessageKind.ERROR
    id: str


class Event(Message[P]):
    """Server-to-client channel message."""

    kind: t.Literal[MessageKind.EVENT] = MessageKind.EVENT
    seq: int


class Notification(Message[P]):
    """Client-to-server channel message. No reply."""

    kind: t.Literal[MessageKind.NOTIFICATION] = MessageKind.NOTIFICATION
    seq: int = 0


AnyMessage = t.Annotated[
    Request[t.Any] | Reply[t.Any] | ErrorReply | Event[t.Any] | Notification[t.Any],
    Field(discriminator="kind"),
]
_any = TypeAdapter(AnyMessage)


def parse_message(raw: t.Any) -> Message[t.Any]:
    """Parse any wire message into its kind's class. Payloads stay as plain JSON values."""
    return t.cast(Message[t.Any], _any.validate_python(raw))


def stamp(raw: dict[str, t.Any]) -> dict[str, t.Any]:
    """Mark a received wire message with the local receive time (``Message.received_at``)."""
    raw["received_at"] = utcnow().isoformat()
    return raw


def dump(message: Message[t.Any]) -> dict[str, t.Any]:
    return message.model_dump(mode="json")
