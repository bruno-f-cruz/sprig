"""The channels every protocol carries. Servers and clients manage both; users only set the heartbeat status."""

from __future__ import annotations

import enum

from pydantic import Field

from .protocol import Channel, Model, Protocol, channel
from .spec import LIFECYCLE


class HeartbeatCode(enum.StrEnum):
    OK = "ok"
    WARNING = "warning"
    ERROR = "error"
    CRITICAL = "critical"


class Heartbeat(Model):
    code: HeartbeatCode = HeartbeatCode.OK
    message: str = ""


class LifecycleState(enum.StrEnum):
    STARTED = "started"  # published by the server when it starts
    STOPPING = "stopping"  # published by the server when it stops
    LOST = "lost"  # added by a client when heartbeats stop arriving


class Lifecycle(Model):
    state: LifecycleState
    instance: str = Field(description="Unique per server run; a new value means the server restarted")
    heartbeat_period_s: float = Field(description="How often the server sends a heartbeat; 0 for never")


class BaseProtocol(Protocol):
    heartbeat: Channel[Heartbeat] = channel(
        retain_last=True, description="Health code and message, re-sent every heartbeat period"
    )
    lifecycle: Channel[Lifecycle] = channel(
        retain_last=True, description="Server started or stopping; clients add 'lost' when heartbeats stop"
    )


# Published by the server itself; user code cannot publish to these.
SERVER_MANAGED = frozenset({LIFECYCLE})
