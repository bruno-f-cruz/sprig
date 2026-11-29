"""The dynamic-foraging + FIP bridge, written against the protocol.

FIP is the generated C# server; behavior is a Python server. The session logic is the
`run_session` function; everything else is starting the two servers.
"""

import asyncio

from servers import csharp_fip_server, python_behavior_server, say

from aind_rpc import connect


async def run_session(fip_url: str, behavior_url: str, baseline_s: float, end_delay_s: float) -> None:
    async with await connect(fip_url) as fip, await connect(behavior_url) as behavior:
        await fip.call.start(frame_rate_hz=20)
        await fip.subscribe.heartbeat().first(lambda h: h.running, timeout=5)
        say(f"FIP running; baseline {baseline_s}s")
        await asyncio.sleep(baseline_s)

        async def log_trials() -> None:
            async for trial in behavior.subscribe.trial():
                say(f"  {trial}")

        trial_log = asyncio.create_task(log_trials())
        await asyncio.sleep(0.1)  # let the trial subscription reach the server before starting
        say(f"behavior started: {await behavior.call.start()}")
        await behavior.subscribe.heartbeat().first(lambda h: not h.running)

        say(f"behavior finished; FIP keeps recording {end_delay_s}s")
        await asyncio.sleep(end_delay_s)
        trial_log.cancel()
        say(f"FIP stopped: {await fip.call.stop()}")


async def main() -> None:
    async with csharp_fip_server(6555, 6556), python_behavior_server((7555, 7556), None, max_trials=5):
        await run_session("zmq://localhost:6555", "zmq://localhost:7555", baseline_s=1.0, end_delay_s=0.5)


asyncio.run(main())
