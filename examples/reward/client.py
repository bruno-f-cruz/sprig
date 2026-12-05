"""The tutorial's client: deliver water, see a declared error, read retained state, listen to licks.

uv run python -m examples.reward.client      # with the server running
"""

import asyncio
import sys

from sprig import connect

from .reward import DeliverRequest, RewardProtocol, Side, ValveBusy


async def main() -> None:
    async with await connect("zmq://localhost", RewardProtocol) as reward:
        reply = await reward.invoke(RewardProtocol.deliver, DeliverRequest(volume_ul=4))
        if reply.error:
            print("not delivered:", reply.error.code, reply.error.message)
        else:
            print(f"valve open for {reply.payload.open_ms:.0f} ms")

        # two at once on the same side: the second one gets the declared error
        a, b = await asyncio.gather(
            reward.invoke(RewardProtocol.deliver, DeliverRequest(side=Side.RIGHT, volume_ul=5)),
            reward.invoke(RewardProtocol.deliver, DeliverRequest(side=Side.RIGHT, volume_ul=5)),
        )
        for r in (a, b):
            if r.error and r.error.code == "ValveBusy":
                busy = r.error.as_(ValveBusy)  # the declared error, typed
                print("busy:", busy.side)
            else:
                print("ok:", r.raise_from_error().open_ms, "ms")

        total = await reward.listen(RewardProtocol.delivered).first(timeout=2)
        print("delivered so far:", total.payload.total_ul, "uL")

        licks = reward.listen(RewardProtocol.licks)
        n = 0
        async for event in licks:
            print(f"lick on the {event.payload.side} side at {event.timestamp:%H:%M:%S} (seq {event.seq})")
            n += 1
            if n == 3:
                break
        await licks.aclose()


if __name__ == "__main__":
    if sys.platform == "win32":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
    asyncio.run(main())
