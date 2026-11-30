"""Recordings: written by the Python recorder (server or client side), read back typed from their own spec."""

from __future__ import annotations

import asyncio
import json
from pathlib import Path

import pytest
from conftest import free_ports

from comrx import Empty, Recorder, Server, connect, open_recording
from comrx.transports import ZmqServerTransport
from examples.behavior.behavior import BehaviorProtocol, Choice, TaskState, TrialOutcome
from test_runtime import Behavior


async def _session(tmp_path: Path, record: str) -> Path:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with (
            await connect(f"zmq://localhost:{rpc}", BehaviorProtocol, name="rec-client") as client,
            Recorder(tmp_path) as rec,
        ):
            path = rec.attach(server if record == "server" else client)
            await asyncio.sleep(0.3)
            await client.invoke(BehaviorProtocol.start, Empty())
            await server.publish(BehaviorProtocol.trial, TrialOutcome(trial=1, choice=Choice.RIGHT, rewarded=True))
            await server.publish(BehaviorProtocol.state, TaskState(running=True))
            await client.invoke(BehaviorProtocol.stop, Empty())
            await client.invoke(BehaviorProtocol.stop, Empty())  # an error reply
            await asyncio.sleep(0.4)
    finally:
        await server.stop()
    return path


@pytest.mark.parametrize("side", ["server", "client"])
async def test_recording_round_trip(tmp_path: Path, side: str) -> None:
    path = await _session(tmp_path, side)
    assert path == tmp_path / "behavior", "the folder is named after the protocol"
    rec = open_recording(path)
    assert (path / "protocol.yml").read_text(
        encoding="utf-8"
    ) == BehaviorProtocol.spec().to_yaml() or rec.spec.digest() == BehaviorProtocol.spec().digest()
    assert rec.session["side"] == side and rec.session["protocol"] == "behavior"
    assert rec.runs()[0][1] is not None, "stopped time written on close"

    trials = list(rec.channel("trial"))
    assert len(trials) == 1 and isinstance(trials[0].payload, rec.module.TrialOutcome)
    assert trials[0].payload.choice == "right" and trials[0].received_at is not None
    assert any(e.payload.running for e in rec.channel("state"))
    assert any(e.payload.state == "started" for e in rec.channel("lifecycle"))

    rpc = list(rec.rpc())
    kinds = [(d, m.kind.value, m.name) for d, m in rpc if m.name != "describe"]
    out_, in_ = ("in", "out") if side == "server" else ("out", "in")
    assert (out_, "request", "start") in kinds and (in_, "reply", "start") in kinds
    assert (in_, "error", "stop") in kinds, "error replies are recorded"


async def test_existing_folder_is_refused_unless_append(tmp_path: Path) -> None:
    await _session(tmp_path, "server")
    with pytest.raises(FileExistsError):
        Recorder(tmp_path)._open(BehaviorProtocol.spec(), "server", "x", {}, None)  # type: ignore[arg-type]
    rec = Recorder(tmp_path, append=True)
    rec._open(BehaviorProtocol.spec(), "server", "x", {}, None)  # type: ignore[arg-type]
    await rec.close()
    assert len(json.loads((tmp_path / "behavior" / "session.json").read_text())["runs"]) == 2


async def test_a_torn_last_line_is_skipped(tmp_path: Path) -> None:
    path = await _session(tmp_path, "server")
    with (path / "trial.jsonl").open("a", encoding="utf-8") as handle:
        handle.write('{"direction": "out", "received_at": "2026-')  # the recorder died mid-write
    assert len(list(open_recording(path).channel("trial"))) == 1
