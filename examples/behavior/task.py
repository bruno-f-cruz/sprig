"""The example behavior server: a pretend dynamic-foraging task. Used by the tests and by
examples/bonsai/behavior_client.bonsai:

    uv run python -m examples.behavior.task

then start the workflow in Bonsai. Ctrl+C stops the server.
"""

from __future__ import annotations

import asyncio
import contextlib
import itertools
import random
import sys

from sprig import Empty, Heartbeat, Request, RpcFault, Server
from sprig.transports import ZmqServerTransport

from .behavior import BehaviorProtocol, Choice, StartTaskReply, StopTaskReply, TaskNotRunning, TaskState, TrialOutcome


class BehaviorTask:
    """A pretend dynamic-foraging task: one trial every `trial_s` until stopped or `max_trials`."""

    def __init__(self, server: Server, trial_s: float = 0.3, max_trials: int | None = None) -> None:
        self.server, self.trial_s, self.max_trials = server, trial_s, max_trials
        self.running = False
        self.trials = self.rewards = 0
        self.session = itertools.count(1)
        self._task: asyncio.Task[None] | None = None
        server.handle(BehaviorProtocol.start)(self.start)
        server.handle(BehaviorProtocol.stop)(self.stop)

    async def start(self, request: Request[Empty]) -> StartTaskReply:
        self.running, self.trials, self.rewards = True, 0, 0
        self._task = asyncio.create_task(self._run())
        await self.server.publish(BehaviorProtocol.state, TaskState(running=True))
        return StartTaskReply(session_id=f"df-{next(self.session)}")

    async def stop(self, request: Request[Empty]) -> StopTaskReply:
        if not self.running:
            raise RpcFault(TaskNotRunning(), "the task is not running")
        await self._end()
        return StopTaskReply(trials=self.trials, rewards=self.rewards)

    async def _run(self) -> None:
        rng = random.Random(self.trials + 11)
        while self.running:
            await asyncio.sleep(self.trial_s)
            self.trials += 1
            rewarded = rng.random() < 0.6
            self.rewards += rewarded
            await self.server.publish(
                BehaviorProtocol.trial,
                TrialOutcome(trial=self.trials, choice=rng.choice([Choice.LEFT, Choice.RIGHT]), rewarded=rewarded),
            )
            if self.max_trials and self.trials >= self.max_trials:
                await self.server.publish(
                    BehaviorProtocol.heartbeat, Heartbeat(message=f"task finished after {self.trials} trials")
                )
                self.running = False
                await self.server.publish(BehaviorProtocol.state, TaskState(running=False))

    async def _end(self) -> None:
        self.running = False
        if self._task:
            self._task.cancel()
            with contextlib.suppress(asyncio.CancelledError):
                await self._task
        await self.server.publish(BehaviorProtocol.state, TaskState(running=False))


async def main() -> None:
    server = Server(BehaviorProtocol)
    BehaviorTask(server)
    await server.start(ZmqServerTransport())  # ports from the spec: 7555, 7556
    await server.publish(BehaviorProtocol.state, TaskState(running=False))
    print("behavior server on zmq://localhost:7555; Ctrl+C to stop", flush=True)
    try:
        await asyncio.Event().wait()
    finally:
        await server.stop()


if __name__ == "__main__":
    if sys.platform == "win32":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())  # pyzmq asyncio needs a selector loop
    with contextlib.suppress(KeyboardInterrupt):
        asyncio.run(main())
