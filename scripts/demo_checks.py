"""Mistakes caught when a spec is loaded or a server starts, before anything runs."""

import asyncio
import textwrap

import servers  # noqa: F401  (event loop policy)

from comrx import ProtocolError, Server, SpecError, load_spec

BASE = """\
comrx: 1
protocol: demo
version: 1.0.0
"""


def attempt(title: str, spec: str) -> None:
    try:
        load_spec(BASE + textwrap.dedent(spec), name="demo.yml")
        print(f"[ok]     {title}")
    except SpecError as e:
        print(f"[caught] {title}\n         {e}")


attempt(
    "operation names are snake_case",
    """
    operations:
      startTask: {request: Empty, reply: Empty}
    """,
)
attempt(
    "'describe' is reserved",
    """
    operations:
      describe: {request: Empty, reply: Empty}
    """,
)
attempt(
    "redefining a channel every protocol carries",
    """
    channels:
      heartbeat: {payload: Empty}
    """,
)
attempt(
    "a type that does not exist",
    """
    operations:
      start: {request: StartRequest, reply: Empty}
    """,
)
attempt(
    "a default that breaks its own constraint",
    """
    types:
      StartRequest:
        properties:
          frame_rate_hz: {type: number, default: 500, maximum: 100}
    """,
)
attempt(
    "an inline object instead of a named type",
    """
    types:
      Configure:
        properties:
          rig: {properties: {gain: {type: number}}}
    """,
)
attempt(
    "a JSON Schema feature comrx does not generate",
    """
    types:
      Configure:
        properties:
          gain: {type: number, multipleOf: 0.5}
    """,
)
attempt(
    "the same port for requests and events",
    """
    endpoints:
      zmq: {rpc: 5555, events: 5555}
    """,
)
attempt(
    "a YAML mistake: an unquoted comma in a flow mapping",
    """
    channels:
      frames: {payload: Empty, description: rate, about 2 Hz}
    """,
)


def server_attempt(title: str, fn) -> None:
    try:
        fn()
        print(f"[ok]     {title}")
    except ProtocolError as e:
        print(f"[caught] {title}\n         ProtocolError: {e}")


def handler_for_other_protocol():
    from examples.behavior.behavior import BehaviorProtocol
    from examples.fip.fip import FipProtocol

    Server(FipProtocol).handle(BehaviorProtocol.start)(lambda req: None)


def publish_wrong_direction():
    from examples.fip.fip import FipProtocol, Led, LedPower

    asyncio.run(Server(FipProtocol).publish(FipProtocol.led_power, LedPower(led=Led.UV, power_percent=10)))


server_attempt("handler registered with another protocol's operation", handler_for_other_protocol)
server_attempt("server publishes to a client-to-server channel", publish_wrong_direction)
