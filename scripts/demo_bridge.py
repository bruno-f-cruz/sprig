"""The dynamic-foraging + FIP bridge, written against the protocol.

FIP is a Bonsai workflow; behavior is a Python server. The session logic is the
`run_session` function; everything else is starting the two servers.
"""

import asyncio

from servers import bonsai_fip_server, python_behavior_server, say

from comrx import Empty, connect
from examples.behavior_protocol import BehaviorProtocol
from examples.fip_protocol import FipProtocol, StartRequest


async def run_session(fip_url: str, behavior_url: str, baseline_s: float, end_delay_s: float) -> None:
    async with await connect(fip_url, FipProtocol) as fip, await connect(behavior_url, BehaviorProtocol) as behavior:
        await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=20))
        await fip.listen(FipProtocol.state).first(lambda s: s.payload.running, timeout=5)
        say(f"FIP running; baseline {baseline_s}s")
        await asyncio.sleep(baseline_s)

        async def log_trials() -> None:
            async for trial in behavior.listen(BehaviorProtocol.trial):
                say(f"  trial {trial.payload.trial}: {trial.payload.choice}, rewarded={trial.payload.rewarded}")

        trial_log = asyncio.create_task(log_trials())
        await asyncio.sleep(0.1)  # let the trial subscription reach the server before starting
        started = await behavior.invoke(BehaviorProtocol.start, Empty())
        say(f"behavior started: {started.payload.session_id}")
        await behavior.listen(BehaviorProtocol.state).first(lambda s: not s.payload.running)

        say(f"behavior finished; FIP keeps recording {end_delay_s}s")
        await asyncio.sleep(end_delay_s)
        trial_log.cancel()
        stopped = await fip.invoke(FipProtocol.stop, Empty())
        say(f"FIP stopped: {stopped.payload.frames_acquired} frames")


async def main() -> None:
    async with bonsai_fip_server(6555, 6556), python_behavior_server((7555, 7556), None, max_trials=5):
        await run_session("zmq://localhost:6555", "zmq://localhost:7555", baseline_s=1.0, end_delay_s=0.5)


asyncio.run(main())
