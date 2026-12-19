"""Python <-> Bonsai: the generated operators, built by Bonsai's compiler, against the Python runtime.

Runs once per target framework of dotnet/tests/Sprig.Interop (net472, net8.0). Needs the .NET SDK:
    uv run pytest -m interop
"""

from __future__ import annotations

import asyncio
import json
import time
import typing as t
from pathlib import Path

import pytest
import zmq
import zmq.asyncio
from conftest import FipHost, free_port, free_ports, start_host

from examples.behavior.behavior import BehaviorProtocol, TaskState
from examples.behavior.task import BehaviorTask
from examples.fip.fip import AlreadyRunning, FipProtocol, Led, LedPower, MeasureRequest, StartRequest
from sprig import Empty, ErrorCode, HeartbeatCode, RemoteError, Request, Server, connect, open_recording
from sprig.envelope import dump
from sprig.transports import ZmqServerTransport

pytestmark = pytest.mark.interop


async def raw_request(url: str, name: str, payload: dict[str, t.Any], **header: t.Any) -> dict[str, t.Any]:
    """Send a request without the Python client (no client-side checks)."""
    if url.startswith("http://"):
        import httpx

        async with httpx.AsyncClient(base_url=url) as http:
            r = await http.post(f"/rpc/{name}", json=payload, headers={"x-sprig-source": "raw"}, timeout=10)
            return t.cast(dict[str, t.Any], r.json())
    dealer = zmq.asyncio.Context.instance().socket(zmq.DEALER)
    dealer.connect(url.replace("zmq://", "tcp://"))
    try:
        message = Request(name=name, source="raw", payload=payload)
        for key, value in header.items():
            setattr(message, key, value)
        await dealer.send(json.dumps(dump(message)).encode())
        return t.cast(dict[str, t.Any], json.loads(await asyncio.wait_for(dealer.recv(), 10)))
    finally:
        dealer.close(0)


# -- Python client -> Bonsai server ----------------------------------------------------------------------------


async def test_describe_reports_what_the_workflow_handles(bonsai_fip: FipHost) -> None:
    async with await connect(bonsai_fip.url, FipProtocol) as fip:
        m = fip.manifest
        assert (m.protocol, m.version) == ("Fip", "0.3.0")
        assert {n: o.handled for n, o in m.operations.items()} == {"Start": True, "Stop": True, "Measure": True}
        assert m.digest() == FipProtocol.spec().digest(), "C# and Python serve the same spec"


async def test_replies_and_declared_errors(bonsai_fip: FipHost) -> None:
    async with await connect(bonsai_fip.url, FipProtocol) as fip:
        started = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
        assert started.payload.session_id.startswith("fip-") and started.source == "Fip"
        again = await fip.invoke(FipProtocol.start, StartRequest())
        assert again.error is not None and again.error.code == "AlreadyRunning"
        assert again.error.as_(AlreadyRunning).session_id == started.payload.session_id
        with pytest.raises(RemoteError) as info:
            again.raise_from_error()
        assert isinstance(info.value.error, AlreadyRunning)
        stopped = await fip.invoke(FipProtocol.stop, Empty())
        assert stopped.raise_from_error().frames_acquired >= 0
        not_running = await fip.invoke(FipProtocol.stop, Empty())
        assert not_running.error is not None and not_running.error.code == "NotRunning"


async def test_retained_state_events_and_notifications(bonsai_fip: FipHost) -> None:
    async with await connect(bonsai_fip.url, FipProtocol) as fip:
        state = await fip.listen(FipProtocol.state).first(timeout=5)
        assert state.payload.running is False
        heartbeats = fip.listen(FipProtocol.heartbeat)
        await asyncio.sleep(0.3)
        await fip.send(FipProtocol.led_power, LedPower(led=Led.GREEN, power_percent=40))
        hb = await heartbeats.first(lambda h: "LED" in h.payload.message, timeout=5)
        assert hb.payload.message == "green LED set to 40%"
        assert hb.payload.code is HeartbeatCode.OK, "the C# server sends the code as a string"
        await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=20))
        frame = await fip.listen(FipProtocol.frames).first(timeout=5)
        assert frame.payload.fps == 20


async def test_one_reply_operator_answers_requests_concurrently(bonsai_fip: FipHost) -> None:
    async with await connect(bonsai_fip.url, FipProtocol) as fip:
        loop = asyncio.get_running_loop()
        t0 = loop.time()
        order: list[str] = []

        async def measure(led: Led, duration: float) -> None:
            reply = await fip.invoke(FipProtocol.measure, MeasureRequest(led=led, duration_s=duration))
            order.append(reply.payload.led.value)

        await asyncio.gather(measure(Led.GREEN, 1.5), measure(Led.RED, 0.5), measure(Led.UV, 1.0))
        assert order == ["red", "uv", "green"]
        assert loop.time() - t0 < 2.5, "requests ran one after another"


async def test_malformed_and_unknown_requests(bonsai_fip: FipHost) -> None:
    bad = await raw_request(bonsai_fip.url, "Start", {"FrameRateHz": "fast"})
    assert bad["kind"] == "error" and bad["payload"]["code"] == ErrorCode.INVALID_PARAMS
    unknown = await raw_request(bonsai_fip.url, "reset", {})
    assert unknown["payload"]["code"] == ErrorCode.METHOD_NOT_FOUND


async def test_constraints_are_enforced_by_the_bonsai_server(bonsai_fip: FipHost) -> None:
    """Requests that skip client-side checks are refused by the server with the same schema."""
    too_fast = await raw_request(bonsai_fip.url, "Start", {"FrameRateHz": 500})  # maximum: 100
    assert too_fast["payload"]["code"] == ErrorCode.INVALID_PARAMS
    assert "FrameRateHz: 500 must be at most 100" in too_fast["payload"]["message"]
    bad_led = await raw_request(bonsai_fip.url, "Measure", {"Led": "purple"})
    assert 'Led: "purple" is not one of ["green","red","uv"]' in bad_led["payload"]["message"]
    missing = await raw_request(bonsai_fip.url, "Measure", {"DurationS": 0})  # exclusiveMinimum: 0
    assert "DurationS: 0 must be greater than 0" in missing["payload"]["message"]


async def test_invalid_notifications_are_dropped(bonsai_fip: FipHost) -> None:
    async with await connect(bonsai_fip.url, FipProtocol) as fip:
        heartbeats = fip.listen(FipProtocol.heartbeat)
        await asyncio.sleep(0.3)
        payload = {"Led": "green", "PowerPercent": 500}
        if bonsai_fip.transport == "http":
            import httpx

            async with httpx.AsyncClient(base_url=bonsai_fip.url) as http:
                r = await http.post(
                    "/events/LedPower", json=payload, headers={"x-sprig-source": "raw", "x-sprig-seq": "1"}
                )
                assert r.status_code == 202
        else:
            dealer = zmq.asyncio.Context.instance().socket(zmq.DEALER)
            dealer.connect(bonsai_fip.url.replace("zmq://", "tcp://"))
            bad = {"kind": "notification", "name": "LedPower", "source": "raw", "seq": 1, "payload": payload}
            await dealer.send(json.dumps(bad).encode())
            dealer.close(0)
        with pytest.raises(TimeoutError):
            await heartbeats.first(lambda h: "LED" in h.payload.message, timeout=2)


async def test_one_bonsai_server_on_zmq_and_http_at_once(framework: str) -> None:
    rpc, events = free_ports()
    port = free_port()
    host = start_host(framework, "serve", f"zmq://*:{rpc}?events={events}, http://localhost:{port}")
    try:
        async with (
            await connect(f"zmq://localhost:{rpc}", FipProtocol) as over_zmq,
            await connect(f"http://localhost:{port}", FipProtocol) as over_http,
        ):
            assert over_zmq.manifest.bound == {"zmq.rpc": f"tcp://*:{rpc}", "zmq.events": f"tcp://*:{events}"}
            assert over_http.manifest.bound == {"http": f"http://localhost:{port}"}
            retained = await asyncio.gather(
                over_zmq.listen(FipProtocol.state).first(timeout=5),
                over_http.listen(FipProtocol.state).first(timeout=5),
            )
            assert [s.payload for s in retained] == [retained[0].payload] * 2 and not retained[0].payload.running
            assert abs(retained[0].seq - retained[1].seq) <= 1, "the same retained State (or one timer tick apart)"
            replies = await asyncio.gather(
                over_zmq.invoke(FipProtocol.measure, MeasureRequest(duration_s=0.1)),
                over_http.invoke(FipProtocol.measure, MeasureRequest(led=Led.RED, duration_s=0.1)),
            )
            assert [r.raise_from_error().led for r in replies] == [Led.GREEN, Led.RED]
            running = asyncio.gather(
                over_zmq.listen(FipProtocol.state).first(lambda s: s.payload.running, timeout=5),
                over_http.listen(FipProtocol.state).first(lambda s: s.payload.running, timeout=5),
            )
            await asyncio.sleep(0.3)  # both streams are open
            await over_http.invoke(FipProtocol.start, StartRequest(frame_rate_hz=20))
            states = await running
            assert states[0].seq == states[1].seq, "one published State reached both transports"
            pending = [
                asyncio.create_task(c.invoke(FipProtocol.measure, MeasureRequest(duration_s=8)))
                for c in (over_zmq, over_http)
            ]
            await asyncio.sleep(0.5)
            await asyncio.to_thread(host.stop)
            for reply in await asyncio.gather(*pending):
                assert reply.error is not None and reply.error.code == ErrorCode.SERVER_STOPPED
    finally:
        await asyncio.to_thread(host.stop)


async def test_stopping_the_workflow_answers_running_requests_and_says_stopping(framework: str) -> None:
    rpc, events = free_ports()
    host = start_host(framework, "serve", f"zmq://*:{rpc}?events={events}")
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol, timeout=30) as fip:
            started = await fip.listen(FipProtocol.lifecycle).first(timeout=5)
            assert started.payload.state == "started"
            measure = asyncio.create_task(fip.invoke(FipProtocol.measure, MeasureRequest(duration_s=8)))
            stopping = asyncio.create_task(
                fip.listen(FipProtocol.lifecycle).first(lambda e: e.payload.state == "stopping", timeout=15)
            )
            await asyncio.sleep(0.5)
            await asyncio.to_thread(host.stop)
            reply = await measure
            assert reply.error is not None and reply.error.code == ErrorCode.SERVER_STOPPED
            assert (await stopping).payload.instance == started.payload.instance
    finally:
        host.stop()


async def test_client_reports_lost_when_the_server_dies(framework: str) -> None:
    rpc, events = free_ports()
    host = start_host(framework, "serve", f"zmq://*:{rpc}?events={events}")
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol) as fip:
            await fip.listen(FipProtocol.lifecycle).first(timeout=5)
            lost = asyncio.create_task(
                fip.listen(FipProtocol.lifecycle).first(lambda e: e.payload.state == "lost", timeout=15)
            )
            t0 = time.monotonic()
            host.kill()
            event = await lost
            assert 2.0 < time.monotonic() - t0 < 5.0, "3 missed heartbeats at 1 s"
            assert event.source == fip.name and fip.alive is False
    finally:
        host.stop()


async def test_a_bonsai_recording_reads_back_in_python(framework: str, tmp_path: Path) -> None:
    """The Record operator writes the Python recorder's layout; open_recording reads it typed from its protocol.yml."""
    rpc, events = free_ports()
    host = start_host(framework, "serve", f"zmq://*:{rpc}?events={events}", str(tmp_path))
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol, name="py") as fip:
            await fip.listen(FipProtocol.lifecycle).first(timeout=5)
            await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=20))
            await fip.invoke(FipProtocol.start, StartRequest())  # AlreadyRunning
            await fip.listen(FipProtocol.frames).first(timeout=5)
            await fip.invoke(FipProtocol.stop, Empty())
            await asyncio.sleep(0.3)
    finally:
        await asyncio.to_thread(host.stop)
    rec = open_recording(tmp_path / "Fip")
    assert rec.session["recorder"].startswith("bonsai") and rec.session["side"] == "server"
    assert (tmp_path / "Fip" / "protocol.yml").read_text(encoding="utf-8") == FipProtocol.spec()._source_text
    frames = list(rec.channel("Frames"))
    assert frames and all(isinstance(f.payload, rec.module.FrameStats) and f.payload.fps == 20 for f in frames)
    assert any(e.payload.state == "started" for e in rec.channel("Lifecycle"))
    kinds = [(d, m.kind.value, m.name) for d, m in rec.rpc()]
    assert ("in", "request", "Start") in kinds and ("out", "reply", "Start") in kinds
    assert ("out", "error", "Start") in kinds and ("out", "reply", "Stop") in kinds


# -- Bonsai client -> Python server ----------------------------------------------------------------------------


async def test_bonsai_client_refuses_another_major_version(framework: str) -> None:
    """The Bonsai client describes the server on connect and stops on a protocol or major-version mismatch."""
    import sprig

    newer = sprig.load(BehaviorProtocol.spec().to_yaml().replace("version: 0.3.0", "version: 9.0.0"))
    rpc, events = free_ports()
    server = Server(newer.BehaviorProtocol)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        host = await asyncio.to_thread(start_host, framework, "watch-behavior", "6", f"zmq://localhost:{rpc}")
        await asyncio.to_thread(host.wait_line, lambda line: "workflow error" in line, 10)
        host.stop()
    finally:
        await server.stop()
    assert any("The server speaks Behavior 9.0.0; this client is Behavior 0.3.0" in line for line in host.lines), (
        host.lines
    )


@pytest.mark.parametrize("transport", ["zmq", "http"])
async def test_bonsai_client_drives_a_python_server(framework: str, transport: str) -> None:
    server = Server(BehaviorProtocol)
    BehaviorTask(server)
    if transport == "http":
        from sprig.transports import HttpServerTransport

        port = free_port()
        await server.start(HttpServerTransport("127.0.0.1", port))
        address = f"http://127.0.0.1:{port}"
    else:
        rpc, events = free_ports()
        await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
        address = f"zmq://localhost:{rpc}"
    await server.publish(BehaviorProtocol.state, TaskState(running=False))
    try:
        host = await asyncio.to_thread(start_host, framework, "call-behavior", address, wait_ready=False)
        await asyncio.to_thread(host.proc.wait, 30)
        out = "\n".join(host.lines)
        assert "Behavior" in server.clients, "the Bonsai client was seen (requests and _alive)"
    finally:
        await server.stop()
    assert "lifecycle Lifecycle(Lifecycle { State = Started" in out
    assert "start -> StartTaskReply { SessionId = df-1 }" in out, "RaiseFromError emits the payload"
    assert "trial Trial(TrialOutcome { Trial = 1" in out
    assert "stop -> StopTaskReply { Trials = " in out
    assert "stop again -> Stop error TaskNotRunning: the task is not running" in out, "an error reply is a value"
    assert "workflow error: Stop: TaskNotRunning" in out, "RaiseFromError raises it"
