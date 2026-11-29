"""One client script, two transports: a Python server over ZeroMQ and over HTTP.

The client imports nothing from examples/: it learns the protocol from `describe`.
"""

import asyncio

from servers import python_behavior_server, say

from aind_rpc import RemoteError, connect


async def session(url: str) -> None:
    say(f"--- {url}")
    async with await connect(url) as client:
        m = client.manifest
        say(f"describe -> {m.protocol} {m.version}; operations={list(m.operations)}; channels={list(m.channels)}")
        say(f"client.call.start.__doc__ = {client.call.start.__doc__!r}")

        hb = await client.subscribe.heartbeat().first(timeout=2)
        say(f"heartbeat (retained, arrives on subscribe) -> {hb}")

        trials = client.subscribe.trial()
        reply = await client.call.start()
        say(f"call.start() -> {reply}")
        async for trial in trials:
            say(f"  trial -> {trial}")
            if trial.trial == 3:
                break
        await trials.aclose()

        reply = await client.call.stop()
        say(f"call.stop() -> {reply}")
        try:
            await client.call.stop()
        except RemoteError as e:
            say(f"call.stop() again -> RemoteError code={e.code!r} message={e.message!r}")
        try:
            client.call.reset
        except AttributeError as e:
            say(f"client.call.reset -> AttributeError: {e}")


async def main() -> None:
    async with python_behavior_server(zmq_ports=(7555, 7556), http_port=8090):
        await session("zmq://localhost:7555")
        await session("http://127.0.0.1:8090")


asyncio.run(main())
