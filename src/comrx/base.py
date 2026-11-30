"""The channel every protocol carries."""

from __future__ import annotations

import enum

from pydantic import BaseModel

from .protocol import Channel, Protocol, channel


class HeartbeatCode(enum.IntEnum):
    OK = 0
    WARNING = 1
    ERROR = 2
    CRITICAL = 3


class Heartbeat(BaseModel):
    code: HeartbeatCode = HeartbeatCode.OK
    message: str = ""


class BaseProtocol(Protocol):
    heartbeat: Channel[Heartbeat] = channel(retain_last=True, description="Health code and a free-text message")
