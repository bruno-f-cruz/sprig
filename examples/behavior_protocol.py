"""Dynamic foraging behavior task. The server is plain Python in these demos."""

from __future__ import annotations

from pydantic import BaseModel

from comrx import Channel, Empty, Rpc, channel, rpc
from comrx.base import BaseProtocol


class StartTaskReply(BaseModel):
    session_id: str


class StopTaskReply(BaseModel):
    trials: int
    rewards: int


class TaskNotRunning(BaseModel):
    pass


class TrialOutcome(BaseModel):
    trial: int
    choice: str
    rewarded: bool


class TaskState(BaseModel):
    running: bool


class BehaviorProtocol(BaseProtocol, name="dynamic-foraging", version="0.2.0"):
    start: Rpc[Empty, StartTaskReply] = rpc(description="Start the task")
    stop: Rpc[Empty, StopTaskReply] = rpc(errors=[TaskNotRunning], description="Stop the task")
    state: Channel[TaskState] = channel(retain_last=True, description="Whether the task is running")
    trial: Channel[TrialOutcome] = channel(description="One event per completed trial")
