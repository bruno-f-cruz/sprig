"""Wire envelopes. Identical on every transport; only the framing differs."""

from __future__ import annotations

import typing as t
from datetime import datetime

from pydantic import BaseModel


class ErrorCode:
    METHOD_NOT_FOUND = "method_not_found"
    INVALID_PARAMS = "invalid_params"
    INTERNAL_ERROR = "internal_error"
    # Declared errors use the error type's name, e.g. "AlreadyRunning".


class RpcRequest(BaseModel):
    id: str
    method: str
    params: dict[str, t.Any] = {}


class RpcError(BaseModel):
    code: str
    message: str
    data: t.Any = None


class RpcReply(BaseModel):
    id: str
    result: t.Any = None
    error: RpcError | None = None


class Notification(BaseModel):
    """Client-to-server channel message. No reply."""

    notify: str
    payload: dict[str, t.Any]


class Event(BaseModel):
    channel: str
    seq: int
    timestamp: datetime
    payload: t.Any
