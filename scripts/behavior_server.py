"""Serve the behavior protocol from Python for examples/bonsai/behavior_client.bonsai.

    uv run python scripts/behavior_server.py

then start the workflow in Bonsai. Ctrl+C stops the server.
"""

import asyncio

from servers import python_behavior_server, say


async def main() -> None:
    async with python_behavior_server((7555, 7556), http_port=8090):
        say("behavior server on zmq://localhost:7555 and http://127.0.0.1:8090; Ctrl+C to stop")
        await asyncio.Event().wait()


try:
    asyncio.run(main())
except KeyboardInterrupt:
    pass
