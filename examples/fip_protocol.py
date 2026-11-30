"""FIP photometry acquisition. The server is the generated Bonsai/C# code."""

from __future__ import annotations

from pydantic import BaseModel, Field

from comrx import Channel, Direction, Empty, Rpc, channel, rpc
from comrx.base import BaseProtocol


class StartRequest(BaseModel):
    frame_rate_hz: float = Field(default=20.0, gt=0, le=100, description="Camera frame rate")


class StartReply(BaseModel):
    session_id: str


class StopReply(BaseModel):
    frames_acquired: int


class AlreadyRunning(BaseModel):
    session_id: str


class NotRunning(BaseModel):
    pass


class FrameStats(BaseModel):
    fps: float
    frames_acquired: int


class LedPower(BaseModel):
    led: str = Field(description="green | red | uv")
    power_percent: float = Field(ge=0, le=100)


class AcquisitionState(BaseModel):
    running: bool


class FipProtocol(BaseProtocol, name="fip", version="0.2.0"):
    start: Rpc[StartRequest, StartReply] = rpc(errors=[AlreadyRunning], description="Start acquisition")
    stop: Rpc[Empty, StopReply] = rpc(errors=[NotRunning], description="Stop acquisition")
    state: Channel[AcquisitionState] = channel(retain_last=True, description="Whether acquisition is running")
    frames: Channel[FrameStats] = channel(description="Acquisition rate, ~2 Hz")
    led_power: Channel[LedPower] = channel(direction=Direction.CLIENT_TO_SERVER, description="Set LED power")
