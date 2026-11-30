"""Servers used by the demos: the generated C# FIP host, and a Python behavior server."""

from __future__ import annotations

import asyncio
import contextlib
import itertools
import random
import subprocess
import sys
import threading
import time
import typing as t
from pathlib import Path

from comrx import Empty, Request, RpcFault, Server
from comrx.base import Heartbeat
from comrx.transports import HttpServerTransport, ZmqServerTransport
from examples.behavior_protocol import (
    BehaviorProtocol,
    StartTaskReply,
    StopTaskReply,
    TaskNotRunning,
    TaskState,
    TrialOutcome,
)

ROOT = Path(__file__).resolve().parents[1]
T0 = time.monotonic()


def say(*parts: object) -> None:
    print(f"{time.monotonic() - T0:6.2f}s", *parts, flush=True)


BONSAI_HOST = ROOT / "dotnet" / "BonsaiHost" / "bin" / "Debug" / "net8.0" / "BonsaiHost.exe"


async def bonsai_call_behavior(rpc_port: int = 7555, events_port: int = 7556) -> list[str]:
    """Run the Bonsai client workflow that drives the behavior server; return its log lines."""
    proc = await asyncio.to_thread(
        subprocess.run,
        [str(BONSAI_HOST), "call-behavior", f"tcp://localhost:{rpc_port}", f"tcp://localhost:{events_port}"],
        capture_output=True,
        text=True,
        timeout=30,
    )
    return proc.stdout.splitlines()


class HostLog(list[str]):
    """The Bonsai host's log lines, plus its process (to crash it on purpose)."""

    proc: subprocess.Popen[str]


@contextlib.asynccontextmanager
async def bonsai_fip_server(rpc_port: int = 6555, events_port: int = 6556) -> t.AsyncIterator[HostLog]:
    """Run the FIP server workflow (generated operators, built by Bonsai) and collect its log lines."""
    # subprocess.Popen + a reader thread: the selector loop pyzmq needs on Windows cannot spawn processes.
    proc = subprocess.Popen(
        [str(BONSAI_HOST), "serve", f"tcp://*:{rpc_port}", f"tcp://*:{events_port}"],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        text=True,
    )
    assert proc.stdout is not None and proc.stdin is not None
    lines = HostLog()
    lines.proc = proc
    ready = threading.Event()

    def pump() -> None:
        assert proc.stdout is not None
        for line in proc.stdout:
            if line.strip() == "ready":
                ready.set()
            else:
                lines.append(line.rstrip())
        ready.set()

    reader = threading.Thread(target=pump, daemon=True)
    reader.start()
    await asyncio.to_thread(ready.wait, 30)
    try:
        yield lines
    finally:
        with contextlib.suppress(OSError):
            proc.stdin.close()  # the host stops the workflow when stdin closes
        await asyncio.to_thread(proc.wait, 10)
        await asyncio.to_thread(reader.join, 5)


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
                TrialOutcome(trial=self.trials, choice=rng.choice(["left", "right"]), rewarded=rewarded),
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


@contextlib.asynccontextmanager
async def python_behavior_server(
    zmq_ports: tuple[int, int] = (7555, 7556), http_port: int | None = 8090, **task_kwargs: t.Any
) -> t.AsyncIterator[BehaviorTask]:
    server = Server(BehaviorProtocol)
    task = BehaviorTask(server, **task_kwargs)
    transports: list[t.Any] = [ZmqServerTransport(f"tcp://*:{zmq_ports[0]}", f"tcp://*:{zmq_ports[1]}")]
    if http_port:
        transports.append(HttpServerTransport("127.0.0.1", http_port))
    await server.start(*transports)  # announces lifecycle started and starts the heartbeat
    await server.publish(BehaviorProtocol.state, TaskState(running=False))
    try:
        yield task
    finally:
        task.running = False
        await server.stop()


if sys.platform == "win32":
    asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())  # pyzmq asyncio needs a selector loop
