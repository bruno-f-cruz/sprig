"""What servers and clients do on their own: lifecycle, heartbeat monitoring, stop and expiry.

1. A Bonsai FIP server announces 'started'. Stopping it answers a request still running with
   server_stopped and announces 'stopping'.
2. Crashing it (no goodbye): the Python client reports 'lost' after 3 missed heartbeats.
3. A request older than the server's timeout is refused as 'expired', not acted on.
4. The Python server announces 'started' and 'stopping' the same way.
"""

import asyncio
import json

import zmq
import zmq.asyncio
from servers import bonsai_fip_server, python_behavior_server, say

from comrx import RemoteError, connect
from comrx.envelope import Request, dump, utcnow
from examples.behavior_protocol import BehaviorProtocol
from examples.fip_protocol import FipProtocol, MeasureRequest

RPC, EVENTS = 6755, 6756
URL = f"zmq://localhost:{RPC}"


async def stop_while_busy() -> None:
    say("=== 1. graceful stop with a request in flight")
    host = bonsai_fip_server(RPC, EVENTS)
    await host.__aenter__()
    async with await connect(URL, FipProtocol, name="python") as fip:
        started = await fip.listen(FipProtocol.lifecycle).first(timeout=5)
        say(f"lifecycle -> {started.payload.state.value} (instance {started.payload.instance}); alive={fip.alive}")
        measure = asyncio.create_task(fip.invoke(FipProtocol.measure, MeasureRequest(duration_s=5)))
        stopping = asyncio.create_task(
            fip.listen(FipProtocol.lifecycle).first(lambda e: e.payload.state == "stopping", timeout=10)
        )
        await asyncio.sleep(0.5)
        say("stopping the workflow while a 5 s measure runs...")
        await host.__aexit__(None, None, None)
        try:
            await measure
        except RemoteError as e:
            say(f"measure -> {e.code}: {e.message}")
        say(f"lifecycle -> {(await stopping).payload.state.value}; alive={fip.alive}")


async def crash() -> None:
    say("=== 2. crash: no goodbye, so the client notices the missing heartbeat")
    async with bonsai_fip_server(RPC, EVENTS) as host, await connect(URL, FipProtocol, name="python") as fip:
        await fip.listen(FipProtocol.lifecycle).first(timeout=5)
        say(f"alive={fip.alive}; killing the server process")
        loop = asyncio.get_running_loop()
        t0 = loop.time()
        host.proc.kill()
        lost = await fip.listen(FipProtocol.lifecycle).first(lambda e: e.payload.state == "lost", timeout=10)
        say(f"lifecycle -> lost after {loop.time() - t0:.1f} s (reported by {lost.source}); alive={fip.alive}")


async def expired() -> None:
    say("=== 3. a request older than the timeout")
    async with bonsai_fip_server(RPC, EVENTS):
        ctx = zmq.asyncio.Context.instance()
        dealer = ctx.socket(zmq.DEALER)
        dealer.connect(f"tcp://localhost:{RPC}")
        old = Request(name="measure", source="time-traveller", payload={"duration_s": 0.1})
        old.timestamp = utcnow().replace(year=utcnow().year - 1)
        await dealer.send(json.dumps(dump(old)).encode())
        reply = json.loads(await asyncio.wait_for(dealer.recv(), 5))
        say(f"year-old measure -> {reply['payload']['code']}: {reply['payload']['message']}")
        dealer.close(0)


async def python_server() -> None:
    say("=== 4. the Python server does the same")
    host = python_behavior_server((7755, 7756), None)
    await host.__aenter__()
    async with await connect("zmq://localhost:7755", BehaviorProtocol, name="python") as behavior:
        started = await behavior.listen(BehaviorProtocol.lifecycle).first(timeout=5)
        say(f"lifecycle -> {started.payload.state.value}; heartbeat every {started.payload.heartbeat_period_s} s")
        stopping = asyncio.create_task(
            behavior.listen(BehaviorProtocol.lifecycle).first(lambda e: e.payload.state == "stopping", timeout=10)
        )
        await asyncio.sleep(0.3)
        await host.__aexit__(None, None, None)
        say(f"lifecycle -> {(await stopping).payload.state.value}; alive={behavior.alive}")


async def main() -> None:
    await stop_while_busy()
    await crash()
    await expired()
    await python_server()


asyncio.run(main())
