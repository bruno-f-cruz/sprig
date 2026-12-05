"""The tutorial's recording: record a client's traffic, then read it back typed.

uv run python -m examples.reward.record      # with the server running
"""

import asyncio
import sys

from sprig import Recorder, connect, open_recording

from .reward import DeliverRequest, RewardProtocol


async def main() -> None:
    async with await connect("zmq://localhost", RewardProtocol) as reward, Recorder("sessions") as recorder:
        folder = recorder.attach(reward)
        for volume in (2, 3, 4):
            await reward.invoke(RewardProtocol.deliver, DeliverRequest(volume_ul=volume))
        licks = reward.listen(RewardProtocol.licks)
        await licks.first(timeout=3)
        await asyncio.sleep(1)
        await licks.aclose()
    print("recorded into", folder)

    rec = open_recording(folder)
    print(rec.session["protocol"], rec.session["version"], rec.files)
    for direction, message in rec.rpc():
        print(direction, message.kind, message.name, message.payload)
    for event in rec.channel("Licks"):
        print("lick", event.payload.side, event.timestamp)


if __name__ == "__main__":
    if sys.platform == "win32":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
    asyncio.run(main())
