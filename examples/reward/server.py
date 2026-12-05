"""The tutorial's reward server: a pretend water valve and lick sensor.

uv run python -m examples.reward.server
"""

import asyncio
import random
import sys

from sprig import Request, RpcFault, Server
from sprig.transports import ZmqServerTransport

from .reward import (
    CalibrateReply,
    CalibrateRequest,
    DeliveredTotal,
    DeliverReply,
    DeliverRequest,
    Lick,
    RewardProtocol,
    Side,
    ValveBusy,
)

UL_PER_MS = 0.05  # from the last calibration
server = Server(RewardProtocol)
busy: set[Side] = set()
total_ul = 0.0


@server.handle(RewardProtocol.deliver)
async def deliver(request: Request[DeliverRequest]) -> DeliverReply:
    global total_ul
    side = request.payload.side
    if side in busy:
        raise RpcFault(ValveBusy(side=side), f"the {side} valve is already open")
    open_ms = request.payload.volume_ul / UL_PER_MS
    busy.add(side)
    try:
        await asyncio.sleep(open_ms / 1000)  # the valve is open
    finally:
        busy.discard(side)
    total_ul += request.payload.volume_ul
    await server.publish(RewardProtocol.delivered, DeliveredTotal(total_ul=total_ul))
    return DeliverReply(open_ms=open_ms)


@server.handle(RewardProtocol.calibrate)
async def calibrate(request: Request[CalibrateRequest]) -> CalibrateReply:
    await asyncio.sleep(0.5)  # pretend to weigh the water
    return CalibrateReply(ul_per_ms=UL_PER_MS)


async def licks() -> None:
    while True:
        await asyncio.sleep(random.uniform(0.2, 1.0))
        await server.publish(RewardProtocol.licks, Lick(side=random.choice(list(Side))))


async def main() -> None:
    await server.start(ZmqServerTransport())  # ports from the spec: 5700, 5701
    await server.publish(RewardProtocol.delivered, DeliveredTotal(total_ul=0))
    print("reward server on zmq://localhost:5700", flush=True)
    try:
        await licks()
    finally:
        await server.stop()


if __name__ == "__main__":
    if sys.platform == "win32":
        asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())
    asyncio.run(main())
