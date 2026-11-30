"""Drive examples/bonsai/fip_server.bonsai from Python.

Start the workflow in Bonsai first (open it with .bonsai/Bonsai.exe and press Start), then:

    uv run python scripts/fip_client.py
"""

import asyncio

import servers  # noqa: F401  (selector event loop on Windows)

from comrx import Empty, RemoteError, connect
from examples.fip_protocol import FipProtocol, LedPower, StartRequest


async def main() -> None:
    async with await connect("zmq://localhost:6555", FipProtocol, name="python", timeout=30) as fip:
        m = fip.manifest
        print(f"connected to {m.protocol} {m.version}; handled: {[n for n, o in m.operations.items() if o.handled]}")
        print("state:", (await fip.listen(FipProtocol.state).first(timeout=5)).payload)

        reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=25))
        print(f"start -> {reply.payload}  (from {reply.source} at {reply.timestamp:%H:%M:%S.%f})")
        try:
            await fip.invoke(FipProtocol.start, StartRequest())
        except RemoteError as e:
            print(f"start again -> {e.code}: {e.error}")

        frames = fip.listen(FipProtocol.frames)
        for _ in range(3):
            event = await anext(frames)
            print(f"  frames #{event.seq}: {event.payload}")
        await frames.aclose()

        heartbeats = fip.listen(FipProtocol.heartbeat)
        await asyncio.sleep(0.3)
        await fip.send(FipProtocol.led_power, LedPower(led="green", power_percent=40))
        hb = await heartbeats.first(lambda h: "LED" in h.payload.message, timeout=5)
        print("led_power -> heartbeat:", hb.payload.message)

        print("stop ->", (await fip.invoke(FipProtocol.stop, Empty())).payload)


asyncio.run(main())
