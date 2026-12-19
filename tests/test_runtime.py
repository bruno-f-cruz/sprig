"""Python server and client over ZeroMQ (and HTTP): calls, errors, events, lifecycle, expiry, stop."""

from __future__ import annotations

import asyncio
import contextlib
import itertools
import json
import logging
import sys
import threading
import types
import typing as t

import pytest
import zmq
import zmq.asyncio
from conftest import free_port, free_ports

import sprig
from examples.behavior.behavior import (
    BehaviorProtocol,
    Choice,
    StartTaskReply,
    StopTaskReply,
    TaskNotRunning,
    TaskState,
    TrialOutcome,
)
from examples.fip.fip import FipProtocol, Led, MeasureReply, MeasureRequest, StartReply, StartRequest
from examples.reward.reward import DeliverReply, DeliverRequest, RewardProtocol
from sprig import Empty, ErrorCode, ParamsError, RemoteError, Request, RpcFault, Server, connect
from sprig.envelope import dump
from sprig.transports import ZmqServerTransport


class Behavior:
    """A minimal behavior server: start/stop and a trial event per publish()."""

    def __init__(self, server: Server) -> None:
        self.server, self.running, self.trials = server, False, 0
        server.handle(BehaviorProtocol.start)(self.start)
        server.handle(BehaviorProtocol.stop)(self.stop)

    async def start(self, request: Request[Empty]) -> StartTaskReply:
        self.running = True
        await self.server.publish(BehaviorProtocol.state, TaskState(running=True))
        return StartTaskReply(session_id="s1")

    async def stop(self, request: Request[Empty]) -> StopTaskReply:
        if not self.running:
            raise RpcFault(TaskNotRunning())
        self.running = False
        return StopTaskReply(trials=self.trials, rewards=0)


@pytest.fixture
async def behavior() -> t.AsyncIterator[tuple[Server, str]]:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    await server.publish(BehaviorProtocol.state, TaskState(running=False))
    try:
        yield server, f"zmq://localhost:{rpc}"
    finally:
        await server.stop()


async def test_typed_calls_events_and_declared_errors(behavior: tuple[Server, str]) -> None:
    server, url = behavior
    async with await connect(url, BehaviorProtocol) as client:
        assert (await client.listen(BehaviorProtocol.state).first(timeout=3)).payload == TaskState(running=False)
        reply = await client.invoke(BehaviorProtocol.start, Empty())
        assert reply.payload == StartTaskReply(session_id="s1") and reply.source == "Behavior"
        trials = client.listen(BehaviorProtocol.trial)
        await asyncio.sleep(0.2)
        await server.publish(BehaviorProtocol.trial, TrialOutcome(trial=1, choice=Choice.LEFT, rewarded=True))
        event = await trials.first(timeout=3)
        assert event.payload.choice is Choice.LEFT and event.seq >= 1
        assert (await client.invoke(BehaviorProtocol.stop, Empty())).payload.trials == 0


async def test_error_replies_are_values(behavior: tuple[Server, str]) -> None:
    _, url = behavior
    async with await connect(url, BehaviorProtocol) as client:
        reply = await client.invoke(BehaviorProtocol.stop, Empty())  # not running: a declared error
        assert not reply.ok and reply.payload is None
        assert reply.error is not None and reply.error.code == "TaskNotRunning"
        assert isinstance(reply.error.as_(TaskNotRunning), TaskNotRunning)
        assert reply.request is not None and reply.request.name == "Stop" and reply.request.id == reply.id
        with pytest.raises(RemoteError) as info:
            reply.raise_from_error()
        assert info.value.code == "TaskNotRunning" and isinstance(info.value.error, TaskNotRunning)
        ok = await client.invoke(BehaviorProtocol.start, Empty())
        assert ok.raise_from_error() == StartTaskReply(session_id="s1"), "raise_from_error returns the payload"


async def test_heartbeat_code_is_a_string_on_the_wire(behavior: tuple[Server, str]) -> None:
    server, url = behavior
    assert sprig.Heartbeat(code=sprig.HeartbeatCode.WARNING).model_dump(mode="json", by_alias=True)["Code"] == "warning"
    sent: list[dict[str, t.Any]] = []
    server._taps.append(lambda direction, message: sent.append(message))
    async with await connect(url, BehaviorProtocol) as client:
        heartbeats = client.listen(BehaviorProtocol.heartbeat)
        await server.publish(
            BehaviorProtocol.heartbeat, sprig.Heartbeat(code=sprig.HeartbeatCode.CRITICAL, message="x")
        )
        hb = await heartbeats.first(lambda h: h.payload.message == "x", timeout=5)
        assert hb.payload.code is sprig.HeartbeatCode.CRITICAL
    wire = [m["payload"]["Code"] for m in sent if m.get("name") == "Heartbeat"]
    assert wire and all(isinstance(code, str) for code in wire), wire
    assert "critical" in wire


async def test_a_transport_failing_to_stop_does_not_stop_the_others() -> None:
    (rpc1, ev1), (rpc2, ev2) = free_ports(), free_ports()
    failing, other = (
        ZmqServerTransport(f"tcp://*:{rpc1}", f"tcp://*:{ev1}"),
        ZmqServerTransport(f"tcp://*:{rpc2}", f"tcp://*:{ev2}"),
    )
    stopped: list[str] = []

    async def fail(original: t.Callable[[], t.Awaitable[None]] = failing.stop) -> None:
        await original()  # closes its sockets, then reports a failure
        raise RuntimeError("cannot stop")

    async def stop_other(original: t.Callable[[], t.Awaitable[None]] = other.stop) -> None:
        await original()
        stopped.append("other")

    failing.stop = fail  # type: ignore[method-assign]
    other.stop = stop_other  # type: ignore[method-assign]
    server = Server(BehaviorProtocol, heartbeat_period=0)
    Behavior(server)
    await server.start(failing, other)
    with pytest.raises(RuntimeError, match="cannot stop"):
        await server.stop()
    assert stopped == ["other"]
    assert not server._transports


async def test_timeout_is_an_error_value() -> None:
    rpc, events = free_ports()
    server = Server(FipProtocol, timeout=30)

    async def never(request: Request[MeasureRequest]) -> MeasureReply:
        await asyncio.sleep(30)
        raise AssertionError("not reached")

    server.handle(FipProtocol.start)(lambda r: StartReply(session_id="x"))
    server.handle(FipProtocol.stop)(lambda r: None)
    server.handle(FipProtocol.measure)(never)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol, timeout=0.5) as fip:
            reply = await fip.invoke(FipProtocol.measure, MeasureRequest())
            assert reply.error is not None and reply.error.code == ErrorCode.TIMEOUT
            assert reply.source == fip.name, "the client reported it"
    finally:
        await server.stop()


async def _start_slowly(
    server_timeout: float, handler_s: float, calls: int, stagger: float = 0.0
) -> tuple[list[str | None], list[list[float]]]:
    """Serves FIP with a sequential start that sleeps ``handler_s``; sends ``calls`` starts ``stagger`` seconds apart.
    Returns the error codes (None for a reply) and each run's [start, end], ended early if it was cancelled."""
    rpc, events = free_ports()
    server = Server(FipProtocol, timeout=server_timeout)
    runs: list[list[float]] = []
    loop = asyncio.get_running_loop()

    @server.handle(FipProtocol.start, sequential=True)
    async def start(request: Request[StartRequest]) -> StartReply:
        run = [loop.time()]
        runs.append(run)
        try:
            await asyncio.sleep(handler_s)
        finally:
            run.append(loop.time())
        return StartReply(session_id="s")

    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol, timeout=10) as fip:

            async def call(i: int) -> sprig.Reply[StartReply]:
                await asyncio.sleep(i * stagger)
                return await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=5))

            replies = await asyncio.gather(*(call(i) for i in range(calls)))
            await asyncio.sleep(handler_s)
    finally:
        await server.stop()
    return [r.error.code if r.error else None for r in replies], runs


async def test_sequential_handler_runs_one_at_a_time() -> None:
    codes, runs = await _start_slowly(server_timeout=5, handler_s=0.2, calls=3)
    assert codes == [None, None, None]
    assert len(runs) == 3
    assert all(later[0] >= earlier[1] for earlier, later in itertools.pairwise(runs)), runs


async def test_sequential_queue_wait_counts_toward_timeout() -> None:
    # The first call runs at 0 and is cancelled at its 0.3 s timeout. The second, sent at 0.1, waits for it, runs
    # from 0.3, and is cancelled at 0.4: 0.3 s after it arrived, not after it started.
    codes, runs = await _start_slowly(server_timeout=0.3, handler_s=0.4, calls=2, stagger=0.1)
    assert codes == [ErrorCode.TIMEOUT, ErrorCode.TIMEOUT]
    assert len(runs) == 2, runs
    (first_start, first_end), (second_start, second_end) = runs
    assert first_end - first_start < 0.35, "the timed-out call was cancelled"
    assert second_start >= first_end, "the second call waited for the first"
    assert second_end - second_start < 0.25, "the queue wait counted toward the second call's timeout"


async def test_values_are_checked_before_sending() -> None:
    rpc, events = free_ports()
    server = Server(FipProtocol)
    server.handle(FipProtocol.start)(lambda r: StartReply(session_id="x"))
    server.handle(FipProtocol.stop)(lambda r: None)
    server.handle(FipProtocol.measure)(lambda r: MeasureReply(led=r.payload.led, duration_s=0, mean_counts=0))
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol) as fip:
            with pytest.raises(ParamsError, match="FrameRateHz"):
                await fip.invoke(FipProtocol.start, StartRequest.model_construct(frame_rate_hz=500))
    finally:
        await server.stop()


async def test_port_comes_from_the_spec() -> None:
    server = Server(BehaviorProtocol)  # spec: 7555 / 7556
    Behavior(server)
    await server.start(ZmqServerTransport())
    try:
        assert server.manifest().bound["zmq.rpc"] == "tcp://*:7555"
        async with await connect("zmq://localhost", BehaviorProtocol) as client:
            assert client.manifest.protocol == "Behavior"
    finally:
        await server.stop()


async def test_client_built_from_the_manifest(behavior: tuple[Server, str]) -> None:
    _, url = behavior
    async with await connect(url) as client:
        proto = client.module
        assert proto.BehaviorProtocol.spec().digest() == BehaviorProtocol.spec().digest()
        reply = await client.invoke(proto.BehaviorProtocol.start, proto.Empty())
        assert reply.payload.session_id == "s1"


async def test_lifecycle_started_then_stopping() -> None:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    async with await connect(f"zmq://localhost:{rpc}", BehaviorProtocol) as client:
        started = await client.listen(BehaviorProtocol.lifecycle).first(timeout=3)
        assert started.payload.state == "started" and started.payload.instance == server.instance
        assert client.alive is True
        stopping = asyncio.create_task(
            client.listen(BehaviorProtocol.lifecycle).first(lambda e: e.payload.state == "stopping", timeout=5)
        )
        await asyncio.sleep(0.2)
        await server.stop()
        assert (await stopping).payload.instance == server.instance
        assert client.alive is False


async def test_lost_when_heartbeats_stop() -> None:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    transport = ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}")
    await server.start(transport)
    async with await connect(f"zmq://localhost:{rpc}", BehaviorProtocol) as client:
        await client.listen(BehaviorProtocol.lifecycle).first(timeout=3)
        lost = asyncio.create_task(
            client.listen(BehaviorProtocol.lifecycle).first(lambda e: e.payload.state == "lost", timeout=5)
        )
        # A crash: the heartbeat stops and nothing says goodbye.
        assert server._heartbeat_task is not None
        server._heartbeat_task.cancel()
        await transport.stop()
        event = await lost
        assert event.source == client.name and client.alive is False


async def test_closing_while_an_alive_notification_completes_does_not_hang() -> None:
    """Python 3.11's ``asyncio.wait_for`` returned the result, and dropped the cancel, when both landed together."""
    from sprig.client import _Monitor

    sent = asyncio.Event()

    class Transport:
        async def notify(self, envelope: dict[str, t.Any]) -> None:
            sent.set()  # wakes the test in the same loop iteration that completes this send

    client = t.cast(t.Any, types.SimpleNamespace(_transport=Transport(), name="watcher"))
    monitor = _Monitor(client)
    monitor._server_latest = {"payload": {"HeartbeatPeriodS": 0.01}}
    monitor._tasks = [asyncio.create_task(monitor._keepalive())]
    await asyncio.wait_for(sent.wait(), 5)
    stopped, _ = await asyncio.wait({asyncio.create_task(monitor.stop())}, timeout=5)
    monitor._server_latest = None  # if the cancel was lost: stop notifying, so the next cancel lands
    while not monitor._tasks[0].done():
        monitor._tasks[0].cancel()
        await asyncio.sleep(0.05)
    assert stopped, "the keepalive ignored the cancel"


LOOPS = [pytest.param(asyncio.SelectorEventLoop, id="selector")]
if sys.platform == "win32":
    LOOPS.append(pytest.param(asyncio.ProactorEventLoop, id="proactor"))


@pytest.mark.parametrize("loop_factory", LOOPS)
def test_server_stopped_answers_a_running_request(loop_factory: t.Callable[[], asyncio.AbstractEventLoop]) -> None:
    with asyncio.Runner(loop_factory=loop_factory) as runner:
        runner.run(_server_stopped_answers_a_running_request())


async def _server_stopped_answers_a_running_request() -> None:
    rpc, events = free_ports()
    server = Server(FipProtocol, timeout=30)
    running = asyncio.Event()

    async def slow(request: Request[MeasureRequest]) -> MeasureReply:
        running.set()
        await asyncio.sleep(10)
        raise AssertionError("not reached")

    server.handle(FipProtocol.start)(lambda r: StartReply(session_id="x"))
    server.handle(FipProtocol.stop)(lambda r: None)
    server.handle(FipProtocol.measure)(slow)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    async with await connect(f"zmq://localhost:{rpc}", FipProtocol, timeout=30) as fip:
        pending = asyncio.create_task(fip.invoke(FipProtocol.measure, MeasureRequest(led=Led.RED)))
        await asyncio.wait_for(running.wait(), 10)
        await server.stop()
        reply = await pending
        assert reply.error is not None and reply.error.code == ErrorCode.SERVER_STOPPED


async def _until_readable(socket: zmq.asyncio.Socket) -> None:
    while not await socket.poll(0):
        await asyncio.sleep(0.01)


async def test_server_stopped_answers_a_request_not_yet_read() -> None:
    rpc, events = free_ports()
    server = Server(FipProtocol, timeout=30)
    server.handle(FipProtocol.measure)(lambda r: MeasureReply(led=Led.RED, duration_s=1, mean_counts=0))
    transport = ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}")
    await server.start(transport)
    for task in transport._tasks:  # stop reading, as if the server were busy when the request arrived
        task.cancel()
    # A raw socket sends nothing but the request (a client also sends keepalives), so a readable router means it arrived.
    dealer = zmq.asyncio.Context.instance().socket(zmq.DEALER)
    dealer.connect(f"tcp://localhost:{rpc}")
    try:
        request = Request(name="Measure", source="raw", payload={"Led": "Red"})
        await dealer.send(json.dumps(dump(request)).encode())
        await asyncio.wait_for(_until_readable(transport._router), 5)
        await server.stop()
        reply = json.loads(await asyncio.wait_for(dealer.recv(), 10))
    finally:
        dealer.close(0)
    assert reply["payload"]["code"] == ErrorCode.SERVER_STOPPED


async def _until_stopping(sub: zmq.asyncio.Socket) -> None:
    while True:
        _, body = await sub.recv_multipart()
        if json.loads(body)["payload"]["State"] == "stopping":
            return


async def test_request_during_stop_flush_gets_server_stopped() -> None:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0)
    Behavior(server)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    ctx = zmq.asyncio.Context.instance()
    sub = ctx.socket(zmq.SUB)
    sub.setsockopt(zmq.SUBSCRIBE, b"Lifecycle")
    sub.connect(f"tcp://localhost:{events}")
    dealer = ctx.socket(zmq.DEALER)
    dealer.connect(f"tcp://localhost:{rpc}")
    stopping = None
    try:
        await asyncio.wait_for(sub.recv_multipart(), 5)  # the retained "started": subscribed
        stopping = asyncio.create_task(server.stop())
        with contextlib.suppress(TimeoutError):
            await asyncio.wait_for(_until_stopping(sub), 0.1)
        await asyncio.sleep(0.1)  # past draining the unread requests: inside the flush
        assert not stopping.done()
        for name in ("Start", "Describe"):
            await dealer.send(json.dumps(dump(Request(name=name, source="raw", payload={}))).encode())
        replies = [json.loads(await asyncio.wait_for(dealer.recv(), 2)) for _ in range(2)]
        assert not await dealer.poll(100), "one response per request"
    finally:
        dealer.close(0)
        sub.close(0)
        if stopping is not None:
            await stopping
    assert sorted(r["name"] for r in replies) == ["Describe", "Start"]
    assert all(r["kind"] == "error" and r["payload"]["code"] == ErrorCode.SERVER_STOPPED for r in replies)


async def test_http_request_during_stop_gets_503() -> None:
    pytest.importorskip("fastapi")
    import httpx

    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(BehaviorProtocol, heartbeat_period=0)
    Behavior(server)
    await server.start(HttpServerTransport("127.0.0.1", port))
    async with httpx.AsyncClient(base_url=f"http://127.0.0.1:{port}") as http:
        stopping = asyncio.create_task(server.stop())
        try:
            await asyncio.sleep(0.1)
            assert not stopping.done()
            r = await asyncio.wait_for(http.post("/rpc/Start", json={}), 2)
            described = await asyncio.wait_for(http.get("/describe"), 2)
        finally:
            await stopping
    assert r.status_code == 503 and r.json()["payload"]["code"] == ErrorCode.SERVER_STOPPED
    assert described.status_code == 503 and described.json()["payload"]["code"] == ErrorCode.SERVER_STOPPED


async def test_http_stop_stays_connected_for_the_flush() -> None:
    """Farewell, then 500 ms during which streams stay open and requests get 503, then the streams end."""
    pytest.importorskip("fastapi")
    import httpx

    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(BehaviorProtocol, heartbeat_period=0)
    Behavior(server)
    await server.start(HttpServerTransport("127.0.0.1", port))
    async with (
        httpx.AsyncClient(base_url=f"http://127.0.0.1:{port}", timeout=5) as http,
        http.stream("GET", "/events/Lifecycle") as events,
    ):
        lines = events.aiter_lines()

        async def next_data() -> str | None:
            async for line in lines:
                if line.startswith("data: "):
                    return line
            return None

        assert '"started"' in (await next_data() or "")
        loop = asyncio.get_running_loop()
        t0 = loop.time()
        stopping = asyncio.create_task(server.stop())
        try:
            assert '"stopping"' in (await asyncio.wait_for(next_data(), 2) or "")
            await asyncio.sleep(0.4 - (loop.time() - t0))
            late = await asyncio.wait_for(http.post("/rpc/Start", json={}), 2)
            assert await asyncio.wait_for(next_data(), 2) is None, "the stream ends after the flush"
            ended = loop.time() - t0
        finally:
            await stopping
    assert late.status_code == 503 and late.json()["payload"]["code"] == ErrorCode.SERVER_STOPPED
    assert ended >= 0.45, f"the stream ended {ended:.3f} s into the stop, before the 500 ms flush"


@pytest.mark.parametrize("first", ["zmq", "http"])
async def test_every_transport_refuses_requests_once_the_server_stops(first: str) -> None:
    pytest.importorskip("fastapi")
    import httpx

    from sprig.transports import HttpServerTransport

    rpc, events = free_ports()
    port = free_port()
    zmq_transport = ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}")
    http_transport = HttpServerTransport("127.0.0.1", port)
    server = Server(BehaviorProtocol, heartbeat_period=0)
    behavior = Behavior(server)
    await server.start(*((zmq_transport, http_transport) if first == "zmq" else (http_transport, zmq_transport)))
    dealer = zmq.asyncio.Context.instance().socket(zmq.DEALER)
    dealer.connect(f"tcp://localhost:{rpc}")
    async with httpx.AsyncClient(base_url=f"http://127.0.0.1:{port}") as http:
        await asyncio.sleep(0.2)  # the dealer is connected
        stopping = asyncio.create_task(server.stop())
        try:
            await asyncio.sleep(0.1)  # both transports are flushing
            assert not stopping.done()
            if first == "zmq":
                r = await asyncio.wait_for(http.post("/rpc/Start", json={}), 2)
                assert r.status_code == 503
                reply = r.json()
            else:
                await dealer.send(json.dumps(dump(Request(name="Start", source="raw", payload={}))).encode())
                reply = json.loads(await asyncio.wait_for(dealer.recv(), 2))
        finally:
            dealer.close(0)
            await stopping
    assert reply["kind"] == "error" and reply["payload"]["code"] == ErrorCode.SERVER_STOPPED
    assert not behavior.running, "the handler never ran"


async def test_the_wire_carries_the_spec_names(behavior: tuple[Server, str]) -> None:
    _, url = behavior
    dealer = zmq.asyncio.Context.instance().socket(zmq.DEALER)
    dealer.connect(url.replace("zmq://", "tcp://"))
    await dealer.send(json.dumps(dump(Request(name="Start", source="raw", payload={}))).encode())
    reply = json.loads(await asyncio.wait_for(dealer.recv(), 5))
    dealer.close(0)
    assert reply["kind"] == "reply" and reply["name"] == "Start"
    assert reply["payload"] == {"SessionId": "s1"}, "fields go on the wire as the spec spells them"


async def test_server_knows_which_clients_are_alive() -> None:
    rpc, events = free_ports()
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with await connect(f"zmq://localhost:{rpc}", BehaviorProtocol, name="watcher") as client:
            await client.listen(BehaviorProtocol.lifecycle).first(timeout=3)
            await asyncio.sleep(0.7)  # past 3 heartbeat periods: kept alive by _alive notifications
            assert server.clients["watcher"].alive
        await asyncio.sleep(0.8)
        assert not server.clients["watcher"].alive, "gone after 3 silent heartbeat periods"
    finally:
        await server.stop()


async def test_unhandled_operations_are_allowed() -> None:
    rpc, events = free_ports()
    server = Server(FipProtocol)
    server.handle(FipProtocol.start)(lambda r: StartReply(session_id="x"))  # stop and measure not handled
    await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
    try:
        async with await connect(f"zmq://localhost:{rpc}", FipProtocol) as fip:
            assert {n: o.handled for n, o in fip.manifest.operations.items()} == {
                "Start": True,
                "Stop": False,
                "Measure": False,
            }
            reply = await fip.invoke(FipProtocol.stop, Empty())
            assert reply.error is not None and reply.error.code == ErrorCode.METHOD_NOT_FOUND
    finally:
        await server.stop()


async def test_http_server_stopped_answers_running_requests() -> None:
    pytest.importorskip("fastapi")
    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(FipProtocol, timeout=30)
    running = asyncio.Event()

    async def slow(request: Request[MeasureRequest]) -> MeasureReply:
        running.set()
        await asyncio.sleep(10)
        raise AssertionError("not reached")

    server.handle(FipProtocol.measure)(slow)
    await server.start(HttpServerTransport("127.0.0.1", port))
    async with await connect(f"http://127.0.0.1:{port}", FipProtocol, timeout=30) as fip:
        pending = asyncio.create_task(fip.invoke(FipProtocol.measure, MeasureRequest()))
        await asyncio.sleep(0.3)
        await server.stop()
        reply = await pending
        assert reply.error is not None and reply.error.code == ErrorCode.SERVER_STOPPED


@pytest.mark.parametrize("first", ["zmq", "http"])
async def test_stop_answers_every_transport_at_once(first: str) -> None:
    """Every transport says farewell together, then they flush together: one flush, not one per transport."""
    pytest.importorskip("fastapi")
    from sprig.transports import HttpServerTransport

    rpc, events = free_ports()
    port = free_port()
    server = Server(FipProtocol, timeout=30)
    running = 0

    async def slow(request: Request[MeasureRequest]) -> MeasureReply:
        nonlocal running
        running += 1
        await asyncio.sleep(10)
        raise AssertionError("not reached")

    server.handle(FipProtocol.measure)(slow)
    zmq_transport = ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}")
    http_transport = HttpServerTransport("127.0.0.1", port)
    await server.start(*((zmq_transport, http_transport) if first == "zmq" else (http_transport, zmq_transport)))
    async with (
        await connect(f"zmq://localhost:{rpc}", FipProtocol, timeout=30) as over_zmq,
        await connect(f"http://127.0.0.1:{port}", FipProtocol, timeout=30) as over_http,
    ):
        loop = asyncio.get_running_loop()

        async def measure(client: t.Any) -> tuple[t.Any, float]:
            reply = await client.invoke(FipProtocol.measure, MeasureRequest())
            return reply, loop.time()

        pending = [asyncio.create_task(measure(c)) for c in (over_zmq, over_http)]
        while running < 2:
            await asyncio.sleep(0.01)
        t0 = loop.time()
        await server.stop()
        stopped = loop.time() - t0
        for reply, at in await asyncio.gather(*pending):
            assert reply.error is not None and reply.error.code == ErrorCode.SERVER_STOPPED
            assert at - t0 < 0.3, f"answered {at - t0:.3f} s into the stop"
    assert stopped < 1.5, f"the stop took {stopped:.3f} s"


async def test_http_transport() -> None:
    pytest.importorskip("fastapi")
    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(BehaviorProtocol)
    Behavior(server)
    await server.start(HttpServerTransport("127.0.0.1", port))
    try:
        async with await connect(f"http://127.0.0.1:{port}", BehaviorProtocol) as client:
            assert (await client.invoke(BehaviorProtocol.start, Empty())).payload.session_id == "s1"
            assert (await client.invoke(BehaviorProtocol.stop, Empty())).ok
            again = await client.invoke(BehaviorProtocol.stop, Empty())
            assert again.error is not None and again.error.code == "TaskNotRunning"
    finally:
        await server.stop()


async def test_http_timeout_is_an_error_value() -> None:
    pytest.importorskip("fastapi")
    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(FipProtocol, timeout=30)

    async def never(request: Request[MeasureRequest]) -> MeasureReply:
        await asyncio.sleep(30)
        raise AssertionError("not reached")

    server.handle(FipProtocol.start)(lambda r: StartReply(session_id="x"))
    server.handle(FipProtocol.stop)(lambda r: None)
    server.handle(FipProtocol.measure)(never)
    await server.start(HttpServerTransport("127.0.0.1", port))
    try:
        async with await connect(f"http://127.0.0.1:{port}", FipProtocol, timeout=0.5) as fip:
            reply = await fip.invoke(FipProtocol.measure, MeasureRequest())
            assert reply.error is not None and reply.error.code == ErrorCode.TIMEOUT
            assert reply.source == fip.name, "the client reported it"
    finally:
        await server.stop()


async def test_http_unreachable_server_is_an_error_value() -> None:
    pytest.importorskip("fastapi")
    from sprig.transports import HttpServerTransport

    port = free_port()
    server = Server(BehaviorProtocol)
    Behavior(server)
    await server.start(HttpServerTransport("127.0.0.1", port))
    stopped = False
    try:
        async with await connect(f"http://127.0.0.1:{port}", BehaviorProtocol, timeout=0.5) as client:
            await server.stop()
            stopped = True
            reply = await client.invoke(BehaviorProtocol.start, Empty())
            assert reply.error is not None and reply.error.code == ErrorCode.TIMEOUT, reply.error
    finally:
        if not stopped:
            await server.stop()


async def test_http_connect_to_nothing_times_out() -> None:
    pytest.importorskip("fastapi")
    with pytest.raises(TimeoutError):
        await connect(f"http://127.0.0.1:{free_port()}", BehaviorProtocol, timeout=0.3)


async def _collect(subscription: t.AsyncIterator[t.Any], into: list[t.Any]) -> None:
    async for item in subscription:
        into.append(item)


async def _until(condition: t.Callable[[], bool], message: str, timeout: float = 5) -> None:
    loop = asyncio.get_running_loop()
    deadline = loop.time() + timeout
    while not condition():
        assert loop.time() < deadline, message
        await asyncio.sleep(0.02)


def _serving(transport: str) -> tuple[str, t.Callable[[], t.Any]]:
    """The client URL and a factory of server transports on fixed ports, so a second server takes the first's place."""
    if transport == "http":
        pytest.importorskip("fastapi")
        from sprig.transports import HttpServerTransport

        port = free_port()
        return f"http://127.0.0.1:{port}", lambda: HttpServerTransport("127.0.0.1", port)
    rpc, events = free_ports()
    return f"zmq://localhost:{rpc}", lambda: ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}")


def _stream_warnings(caplog: pytest.LogCaptureFixture) -> list[str]:
    return [
        r.getMessage() for r in caplog.records if r.name == "sprig.transports.http" and r.levelno == logging.WARNING
    ]


@pytest.mark.parametrize("transport", ["zmq", "http"])
async def test_client_follows_a_server_restart(transport: str, caplog: pytest.LogCaptureFixture) -> None:
    """The old server numbered State 1..3, the new one numbers from 1 again: a subscription open across the restart
    gets the new server's retained value and live events, and the lifecycle says stopping, never lost."""
    caplog.set_level(logging.WARNING, logger="sprig.transports.http")
    url, serve = _serving(transport)
    first = Server(BehaviorProtocol, heartbeat_period=0.2)
    second = Server(BehaviorProtocol, heartbeat_period=0.2)
    await first.start(serve())
    await first.publish(BehaviorProtocol.state, TaskState(running=False))
    lifecycle: list[t.Any] = []
    states: list[t.Any] = []
    tasks: list[asyncio.Task[None]] = []
    try:
        async with await connect(url, BehaviorProtocol) as client:
            tasks += [
                asyncio.create_task(_collect(client.listen(BehaviorProtocol.lifecycle), lifecycle)),
                asyncio.create_task(_collect(client.listen(BehaviorProtocol.state), states)),
            ]
            await _until(lambda: bool(lifecycle) and len(states) == 1, "the first server's lifecycle and State")
            for _ in range(2):
                await first.publish(BehaviorProtocol.state, TaskState(running=False))
            await _until(lambda: len(states) == 3, "the first server's State events")
            await first.stop()
            await _until(lambda: lifecycle[-1].payload.state == "stopping", "no stopping")
            # Over HTTP, long enough for reconnects to fail (a refused connect takes about 2 s on Windows).
            await asyncio.sleep(4 if transport == "http" else 0.5)
            await second.start(serve())
            await second.publish(BehaviorProtocol.state, TaskState(running=True))
            await _until(lambda: lifecycle[-1].payload.instance == second.instance, "the new instance never arrived")
            await _until(lambda: len(states) == 4, "the new server's retained State (seq 1) never arrived")
            await second.publish(BehaviorProtocol.state, TaskState(running=False))
            await _until(lambda: len(states) == 5, "the new server's live State (seq 2) never arrived")
    finally:
        for task in tasks:
            task.cancel()
        await second.stop()
    assert [(e.seq, e.payload.running) for e in states] == [(1, False), (2, False), (3, False), (1, True), (2, False)]
    assert [e.payload.state for e in lifecycle] == ["started", "stopping", "started"]
    if transport == "http":
        assert len(_stream_warnings(caplog)) == 1, _stream_warnings(caplog)


@pytest.mark.parametrize("transport", ["zmq", "http"])
async def test_client_reports_the_new_instance_after_a_crash(transport: str) -> None:
    url, serve = _serving(transport)
    first = Server(BehaviorProtocol, heartbeat_period=0.2)
    second = Server(BehaviorProtocol, heartbeat_period=0.2)
    crashing = serve()
    await first.start(crashing)
    await first.publish(BehaviorProtocol.state, TaskState(running=False))
    lifecycle: list[t.Any] = []
    states: list[t.Any] = []
    tasks: list[asyncio.Task[None]] = []
    try:
        async with await connect(url, BehaviorProtocol) as client:
            tasks += [
                asyncio.create_task(_collect(client.listen(BehaviorProtocol.lifecycle), lifecycle)),
                asyncio.create_task(_collect(client.listen(BehaviorProtocol.state), states)),
            ]
            await _until(lambda: bool(lifecycle) and len(states) == 1, "the first server's lifecycle and State")
            assert first._heartbeat_task is not None
            first._heartbeat_task.cancel()  # a crash: the heartbeat stops and nothing says goodbye
            await crashing.stop()
            await _until(lambda: lifecycle[-1].payload.state == "lost", "no lost")
            await second.start(serve())
            await second.publish(BehaviorProtocol.state, TaskState(running=True))
            await _until(lambda: lifecycle[-1].payload.instance == second.instance, "the new instance never arrived")
            await _until(lambda: len(states) == 2, "the new server's State (seq 1, like the old one's) never arrived")
    finally:
        for task in tasks:
            task.cancel()
        await second.stop()
    assert lifecycle[-1].payload.state == "started"
    assert [(e.seq, e.payload.running) for e in states] == [(1, False), (1, True)]


class StallingProxy:
    """Forwards TCP to a server; can freeze the connections it has, which then neither carry data nor close."""

    def __init__(self, target: int) -> None:
        self.target = target
        self.stalled: list[bool] = []
        self.events: list[bool] = []  # a request on the connection opened an event stream, which holds it from then on

    async def start(self) -> int:
        self._server = await asyncio.start_server(self._pipe, "127.0.0.1", 0)
        return int(self._server.sockets[0].getsockname()[1])

    def stall_existing(self) -> None:
        self.stalled[:] = [True] * len(self.stalled)

    def stall_event_streams(self) -> None:
        """Freezes the event streams only: the server goes silent while requests still flow."""
        self.stalled[:] = [s or e for s, e in zip(self.stalled, self.events, strict=True)]

    async def _pipe(self, client_r: asyncio.StreamReader, client_w: asyncio.StreamWriter) -> None:
        server_r, server_w = await asyncio.open_connection("127.0.0.1", self.target)
        index = len(self.stalled)
        self.stalled.append(False)
        self.events.append(False)

        async def pump(r: asyncio.StreamReader, w: asyncio.StreamWriter) -> None:
            with contextlib.suppress(OSError):
                while data := await r.read(65536):
                    if r is client_r and data.startswith(b"GET /events/"):
                        self.events[index] = True
                    if not self.stalled[index]:
                        w.write(data)
                        await w.drain()
            if not self.stalled[index]:
                w.close()

        await asyncio.gather(pump(client_r, server_w), pump(server_r, client_w))

    async def stop(self) -> None:
        self._server.close()


async def test_http_request_in_flight_across_lost_gets_its_reply() -> None:
    """The server is live but silent while it works on a request: the lost client still gets the reply."""
    url, serve = _serving("http")
    server = Server(BehaviorProtocol, heartbeat_period=0.2)

    @server.handle(BehaviorProtocol.start)
    async def start(request: Request[Empty]) -> StartTaskReply:
        await asyncio.sleep(1.5)
        return StartTaskReply(session_id="slow")

    await server.start(serve())
    proxy = StallingProxy(int(url.rsplit(":", 1)[1]))
    port = await proxy.start()
    lifecycle: list[t.Any] = []
    try:
        async with await connect(f"http://127.0.0.1:{port}", BehaviorProtocol, timeout=5) as client:
            task = asyncio.create_task(_collect(client.listen(BehaviorProtocol.lifecycle), lifecycle))
            await _until(lambda: bool(lifecycle), "no lifecycle")
            await client.listen(BehaviorProtocol.heartbeat).first(timeout=5)
            await asyncio.sleep(0.3)  # every stream's connection is open
            call = asyncio.create_task(client.invoke(BehaviorProtocol.start, Empty()))
            await asyncio.sleep(0.1)
            proxy.stall_event_streams()
            await _until(lambda: lifecycle[-1].payload.state == "lost", "no lost")
            assert not (call.done() and call.exception() is None), "the reply came before lost: use a slower handler"
            reply = await asyncio.wait_for(call, 5)
            task.cancel()
    finally:
        await proxy.stop()
        await server.stop()
    assert reply.error is None, reply.error
    assert reply.payload.session_id == "slow"


async def test_http_client_reopens_streams_that_go_silent(caplog: pytest.LogCaptureFixture) -> None:
    caplog.set_level(logging.WARNING, logger="sprig.transports.http")
    url, serve = _serving("http")
    server = Server(BehaviorProtocol, heartbeat_period=0.2)
    Behavior(server)
    await server.start(serve())
    proxy = StallingProxy(int(url.rsplit(":", 1)[1]))
    port = await proxy.start()
    lifecycle: list[t.Any] = []
    try:
        async with await connect(f"http://127.0.0.1:{port}", BehaviorProtocol) as client:
            task = asyncio.create_task(_collect(client.listen(BehaviorProtocol.lifecycle), lifecycle))
            await _until(lambda: bool(lifecycle), "no lifecycle")
            await client.listen(BehaviorProtocol.heartbeat).first(timeout=5)
            await asyncio.sleep(0.3)  # every stream's connection is open
            proxy.stall_existing()
            await _until(lambda: lifecycle[-1].payload.state == "lost", "no lost")
            await _until(lambda: lifecycle[-1].payload.state == "started", "the streams never reopened")
            assert lifecycle[-1].payload.instance == server.instance
            assert (await client.invoke(BehaviorProtocol.start, Empty())).payload.session_id == "s1"
            task.cancel()
    finally:
        await proxy.stop()
        await server.stop()
    assert len(_stream_warnings(caplog)) == 1, _stream_warnings(caplog)


@pytest.mark.skipif(sys.platform != "win32", reason="the Proactor loop is the Windows default")
def test_round_trip_on_proactor_loop_in_thread() -> None:
    rpc, events = free_ports()
    outcome: dict[str, t.Any] = {}

    async def round_trip() -> DeliverReply:
        server = Server(RewardProtocol)

        @server.handle(RewardProtocol.deliver)
        async def deliver(request: Request[DeliverRequest]) -> DeliverReply:
            return DeliverReply(open_ms=request.payload.volume_ul)

        await server.start(ZmqServerTransport(f"tcp://*:{rpc}", f"tcp://*:{events}"))
        try:
            async with await connect(f"zmq://localhost:{rpc}", RewardProtocol) as client:
                reply = await client.invoke(RewardProtocol.deliver, DeliverRequest(volume_ul=4))
                return reply.raise_from_error()
        finally:
            await server.stop()

    def target() -> None:
        loop = asyncio.ProactorEventLoop()
        try:
            outcome["reply"] = loop.run_until_complete(round_trip())
        except BaseException as exc:  # noqa: BLE001 - handed to the main thread
            outcome["error"] = exc
        finally:
            loop.close()

    thread = threading.Thread(target=target)
    thread.start()
    thread.join(30)
    assert not thread.is_alive()
    assert "error" not in outcome, outcome.get("error")
    assert outcome["reply"].open_ms == 4


NO_ENDPOINTS = "sprig: 1\nprotocol: Bare\nversion: 1.0.0\noperations:\n  Go: {request: Empty, reply: Empty}\n"


async def test_address_without_port_or_spec_default_fails() -> None:
    bare = sprig.load(NO_ENDPOINTS).BareProtocol
    with pytest.raises(ValueError, match=r"zmq rpc address 'tcp://\*' has no port"):
        await Server(bare).start(ZmqServerTransport())
    with pytest.raises(ValueError, match="zmq://localhost"):
        await connect("zmq://localhost", bare)
    with pytest.raises(ValueError, match="http://localhost"):
        await connect("http://localhost", bare)
