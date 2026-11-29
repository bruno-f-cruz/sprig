"""Channels every AIND protocol carries."""

from __future__ import annotations

import enum

from pydantic import BaseModel, Field

from .protocol import Channel, Protocol, channel


class HeartbeatStatus(enum.IntEnum):
    OK = 0
    WARNING = 1
    ERROR = 2
    CRITICAL = 3


class Heartbeat(BaseModel):
    status: HeartbeatStatus = HeartbeatStatus.OK
    running: bool = Field(description="True while an experiment is running")


class LogLevel(enum.IntEnum):
    CRITICAL = 50
    ERROR = 40
    WARNING = 30
    INFO = 20
    DEBUG = 10


class LogEntry(BaseModel):
    level: LogLevel = LogLevel.INFO
    message: str


class BaseProtocol(Protocol):
    heartbeat: Channel[Heartbeat] = channel(retain_last=True, description="Health and running state, ~1 Hz")
    log: Channel[LogEntry] = channel(description="Log messages")
