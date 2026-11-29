"""Python client <-> generated C# (Bonsai operators) server, over ZeroMQ."""

import asyncio

from servers import csharp_fip_server, say

from aind_rpc import ParamsError, RemoteError, connect
from examples.fip_protocol import AlreadyRunning, FipProtocol, StartReply

URL = "zmq://localhost:6555"


async def main() -> None:
    async with csharp_fip_server(6555, 6556) as server_log:
        say("--- untyped client (no import of the FIP package)")
        async with await connect(URL) as fip:
            say(f"describe -> {fip.manifest.protocol} {fip.manifest.version}; endpoints={fip.manifest.endpoints}")
            say(f"heartbeat -> {await fip.subscribe.heartbeat().first(timeout=3)}")

            say(f"call.start(frame_rate_hz=30) -> {await fip.call.start(frame_rate_hz=30)}")
            try:
                await fip.call.start(frame_rate_hz=30)
            except RemoteError as e:
                say(f"call.start() again -> RemoteError code={e.code!r} data={e.data}")
            try:
                await fip.call.start(frame_rate_hz=500)
            except ParamsError as e:
                say(f"call.start(frame_rate_hz=500) -> ParamsError (not sent): {e}")

            hb = await fip.subscribe.heartbeat().first(lambda h: h.running, timeout=3)
            say(f"heartbeat.first(running) -> {hb}")
            frames = fip.subscribe.frames()
            for _ in range(2):
                say(f"  frames -> {await anext(frames)}")
            await frames.aclose()

            log = fip.subscribe.log()
            await asyncio.sleep(0.2)  # let the SUB socket's subscription reach the server
            await fip.publish.led_power(led="green", power_percent=40)
            say(f"publish.led_power(green, 40) -> log event from Bonsai: {await log.first(timeout=3)}")
            try:
                await fip.publish.led_power(led="green", power_percent=140)
            except ParamsError as e:
                say(f"publish.led_power(power_percent=140) -> ParamsError: {e}")
            try:
                fip.subscribe.led_power
            except AttributeError as e:
                say(f"subscribe.led_power -> AttributeError: {e}")
            try:
                fip.publish.frames
            except AttributeError as e:
                say(f"publish.frames -> AttributeError: {e}")
            say(f"call.stop() -> {await fip.call.stop()}")

        say("--- typed client: connect(url, FipProtocol)")
        async with await connect(URL, FipProtocol) as fip:
            reply = await fip.call.start()
            say(f"call.start() -> {reply!r}  isinstance(StartReply)={isinstance(reply, StartReply)}")
            try:
                await fip.call.start()
            except RemoteError as e:
                say(
                    f"call.start() again -> e.error={e.error!r}  isinstance(AlreadyRunning)={isinstance(e.error, AlreadyRunning)}"
                )
            await fip.call.stop()

    say("--- C# server console (generated operators)")
    for line in server_log:
        print("        " + line)


asyncio.run(main())
