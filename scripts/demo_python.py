"""A Python server over ZeroMQ and HTTP, used from a client that has only the server, and from the generated code.

The first client imports nothing from examples/: it builds the protocol's classes from the server's manifest
(`client.module`, the same code `comrx generate` writes). The second uses the generated module.
"""

import asyncio

from servers import python_behavior_server, say

from comrx import Empty, RemoteError, connect
from examples.behavior.behavior import BehaviorProtocol, TaskNotRunning


async def from_manifest(url: str) -> None:
    say(f"--- client built from the server's manifest, {url}")
    async with await connect(url) as client:
        m = client.manifest
        say(f"describe -> {m.protocol} {m.version}; operations={list(m.operations)}; channels={list(m.channels)}")
        proto = client.module  # generated in memory from the manifest
        P = proto.BehaviorProtocol
        say(f"client.module.BehaviorProtocol.start = {P.start}")

        hb = await client.listen(P.heartbeat).first(timeout=3)
        say(f"heartbeat (retained, arrives on subscribe) -> {hb.payload!r}")

        trials = client.listen(P.trial)
        say(f"invoke(start) -> {(await client.invoke(P.start, proto.Empty())).payload!r}")
        async for trial in trials:
            say(f"  trial -> {trial.payload!r}")
            if trial.payload.trial == 3:
                break
        await trials.aclose()

        say(f"invoke(stop) -> {(await client.invoke(P.stop, proto.Empty())).payload!r}")
        again = await client.invoke(P.stop, proto.Empty())
        say(f"invoke(stop) again -> error={again.error!r}")


async def generated(url: str) -> None:
    say(f"--- client with the generated module, {url}")
    async with await connect(url, BehaviorProtocol, name="demo") as client:
        state = client.listen(BehaviorProtocol.state)
        say(f"listen(state) first -> {(await state.first(timeout=2)).payload!r}")

        reply = await client.invoke(BehaviorProtocol.start, Empty())
        say(f"invoke(start) -> kind={reply.kind} name={reply.name} id={reply.id} source={reply.source}")
        say(f"                 timestamp={reply.timestamp.isoformat()} payload={reply.payload!r}")

        async for event in client.listen(BehaviorProtocol.trial):
            say(f"  event seq={event.seq} source={event.source} payload={event.payload!r}")
            if event.payload.trial == 2:
                break

        stopped = await client.invoke(BehaviorProtocol.stop, Empty())
        say(f"invoke(stop) -> {stopped.payload!r}")
        again = await client.invoke(BehaviorProtocol.stop, Empty())
        try:
            again.raise_from_error()
        except RemoteError as e:
            say(
                f"invoke(stop) again -> raise_from_error: isinstance(e.error, TaskNotRunning)={isinstance(e.error, TaskNotRunning)}"
            )


async def main() -> None:
    async with python_behavior_server(http_port=8090):  # ZeroMQ ports from the spec: 7555 / 7556
        await from_manifest("zmq://localhost:7555")
        await from_manifest("http://127.0.0.1:8090")
        await generated("zmq://localhost")  # port from the spec
        await generated("http://127.0.0.1")


asyncio.run(main())
