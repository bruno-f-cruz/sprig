"""A Python server over ZeroMQ and HTTP, used from a dynamic client and a typed client.

The dynamic client imports nothing from examples/: it learns the protocol from `describe`.
The typed client uses the protocol class and gets messages with their header.
"""

import asyncio

from servers import python_behavior_server, say

from comrx import Empty, RemoteError, connect
from examples.behavior_protocol import BehaviorProtocol, TaskNotRunning


async def dynamic_session(url: str) -> None:
    say(f"--- dynamic client, {url}")
    async with await connect(url) as client:
        m = client.manifest
        say(f"describe -> {m.protocol} {m.version}; operations={list(m.operations)}; channels={list(m.channels)}")
        say(f"client.call.start.__doc__ = {client.call.start.__doc__!r}")

        hb = await client.subscribe.heartbeat().first(timeout=2)
        say(f"heartbeat (retained, arrives on subscribe) -> {hb}")

        trials = client.subscribe.trial()
        say(f"call.start() -> {await client.call.start()}")
        async for trial in trials:
            say(f"  trial -> {trial}")
            if trial.trial == 3:
                break
        await trials.aclose()

        say(f"call.stop() -> {await client.call.stop()}")
        try:
            await client.call.stop()
        except RemoteError as e:
            say(f"call.stop() again -> RemoteError code={e.code!r} message={e.message!r}")
        try:
            client.call.reset
        except AttributeError as e:
            say(f"client.call.reset -> AttributeError: {e}")


async def typed_session(url: str) -> None:
    say(f"--- typed client, {url}")
    async with await connect(url, name="demo") as client:
        state = client.listen(BehaviorProtocol.state)
        say(f"listen(state) first -> {await state.first(timeout=2)!r}")

        reply = await client.invoke(BehaviorProtocol.start, Empty())
        say(f"invoke(start) -> kind={reply.kind} name={reply.name} id={reply.id} source={reply.source}")
        say(f"                 timestamp={reply.timestamp.isoformat()} payload={reply.payload!r}")

        async for event in client.listen(BehaviorProtocol.trial):
            say(f"  event seq={event.seq} source={event.source} payload={event.payload!r}")
            if event.payload.trial == 2:
                break

        stopped = await client.invoke(BehaviorProtocol.stop, Empty())
        say(f"invoke(stop) -> {stopped.payload!r}")
        try:
            await client.invoke(BehaviorProtocol.stop, Empty())
        except RemoteError as e:
            say(f"invoke(stop) again -> e.error={e.error!r} isinstance(TaskNotRunning)={isinstance(e.error, TaskNotRunning)}")


async def main() -> None:
    async with python_behavior_server(zmq_ports=(7555, 7556), http_port=8090):
        await dynamic_session("zmq://localhost:7555")
        await dynamic_session("http://127.0.0.1:8090")
        await typed_session("zmq://localhost:7555")
        await typed_session("http://127.0.0.1:8090")


asyncio.run(main())
