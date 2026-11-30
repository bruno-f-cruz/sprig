"""Python and Bonsai talking both ways.

1. A Python client drives the FIP server, a Bonsai workflow built from the generated operators.
2. A Bonsai client workflow drives the behavior server, written in Python.
"""

import asyncio

from servers import bonsai_call_behavior, bonsai_fip_server, python_behavior_server, say

from comrx import Empty, ParamsError, RemoteError, connect
from examples.fip_protocol import AlreadyRunning, FipProtocol, LedPower, MeasureRequest, StartRequest

FIP = "zmq://localhost:6555"


async def python_drives_bonsai() -> None:
    async with bonsai_fip_server(6555, 6556) as bonsai_log:
        async with await connect(FIP, FipProtocol, name="python") as fip:
            m = fip.manifest
            say(f"describe -> {m.protocol} {m.version}; handled={ {n: o.handled for n, o in m.operations.items()} }")

            state = await fip.listen(FipProtocol.state).first(timeout=3)
            say(f"state (retained) -> running={state.payload.running} seq={state.seq} source={state.source}")

            reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
            say(
                f"invoke(start) -> {reply.payload!r}  id={reply.id} source={reply.source} at {reply.timestamp:%H:%M:%S.%f}"
            )
            try:
                await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
            except RemoteError as e:
                say(
                    f"invoke(start) again -> {e.code}: e.error={e.error!r} isinstance={isinstance(e.error, AlreadyRunning)}"
                )
            try:
                await fip.call.start(frame_rate_hz=500)
            except ParamsError as e:
                say(f"call.start(frame_rate_hz=500) -> ParamsError, not sent: {e}")

            await fip.listen(FipProtocol.state).first(lambda s: s.payload.running, timeout=3)
            frames = fip.listen(FipProtocol.frames)
            for _ in range(2):
                f = await anext(frames)
                say(f"  frames seq={f.seq} -> {f.payload!r}")
            await frames.aclose()

            heartbeats = fip.listen(FipProtocol.heartbeat)
            await asyncio.sleep(0.2)  # let the subscription reach the server before the reply comes
            await fip.send(FipProtocol.led_power, LedPower(led="green", power_percent=40))
            hb = await heartbeats.first(lambda h: "LED" in h.payload.message, timeout=3)
            say(f"send(led_power) -> heartbeat from Bonsai: {hb.payload.message!r}")

            # Three overlapping requests to one Reply: each is answered when its own work finishes.
            loop = asyncio.get_running_loop()
            t0 = loop.time()
            order: list[str] = []

            async def measure(led: str, duration: float) -> None:
                r = await fip.invoke(FipProtocol.measure, MeasureRequest(led=led, duration_s=duration))
                order.append(r.payload.led)
                say(f"  measure({led}, {duration} s) -> mean={r.payload.mean_counts} at +{loop.time() - t0:.2f} s")

            await asyncio.gather(measure("green", 1.5), measure("red", 0.5), measure("uv", 1.0))
            total = loop.time() - t0
            assert order == ["red", "uv", "green"] and total < 2.5, (order, total)
            say(f"3 concurrent measures (1.5 + 0.5 + 1.0 s of work) done in {total:.2f} s, in completion order {order}")

            say(f"invoke(stop) -> {(await fip.invoke(FipProtocol.stop, Empty())).payload!r}")
            try:
                await fip.invoke(FipProtocol.stop, Empty())
            except RemoteError as e:
                say(f"invoke(stop) again -> {e.code}")

    say("Bonsai console:")
    for line in bonsai_log:
        print("        " + line)


async def bonsai_drives_python() -> None:
    async with python_behavior_server((7555, 7556), None):
        lines = await bonsai_call_behavior(7555, 7556)
    say("Bonsai console:")
    for line in lines:
        print("        " + line)


async def main() -> None:
    say("=== 1. Python client -> Bonsai FIP server")
    await python_drives_bonsai()
    say("=== 2. Bonsai client -> Python behavior server")
    await bonsai_drives_python()


asyncio.run(main())
