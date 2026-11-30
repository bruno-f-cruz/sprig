"""Mistakes caught when a protocol is defined or a server starts, before anything runs."""

import asyncio

import servers  # noqa: F401  (event loop policy)
from pydantic import BaseModel

from comrx import Channel, Empty, Protocol, ProtocolError, Rpc, Server


def attempt(title: str, fn) -> None:
    try:
        fn()
        print(f"[ok]     {title}")
    except ProtocolError as e:
        print(f"[caught] {title}\n         ProtocolError: {e}")


class Reply(BaseModel):
    ok: bool


def wrong_annotation():
    class P(Protocol, name="p", version="1.0.0"):
        start: Reply  # forgot Rpc[...]


def reserved_name():
    class P(Protocol, name="p", version="1.0.0"):
        describe: Rpc[Empty, Reply]


def camel_case():
    class P(Protocol, name="p", version="1.0.0"):
        startTask: Rpc[Empty, Reply]


def duplicate_type_name():
    def make(module: str) -> type[BaseModel]:
        class Settings(BaseModel):
            gain: float

        Settings.__module__ = module
        Settings.__qualname__ = "Settings"
        return Settings

    rig_settings, task_settings = make("rig"), make("task")

    class Configure(BaseModel):
        rig: rig_settings  # type: ignore[valid-type]
        task: task_settings  # type: ignore[valid-type]

    class P(Protocol, name="p", version="1.0.0"):
        configure: Rpc[Configure, Reply]


def redefine_base_channel():
    from comrx.base import BaseProtocol, Heartbeat

    class P(BaseProtocol, name="p", version="1.0.0"):
        heartbeat: Channel[Heartbeat]


def plain_bytes():
    class Frame(BaseModel):
        data: bytes  # should be comrx.Bytes

    class P(Protocol, name="p", version="1.0.0"):
        frame: Channel[Frame]


def missing_handler():
    from examples.fip_protocol import FipProtocol, StartReply

    server = Server(FipProtocol)
    server.handle(FipProtocol.start)(lambda req: StartReply(session_id="x"))
    asyncio.run(server.start())


def handler_for_other_protocol():
    from examples.behavior_protocol import BehaviorProtocol
    from examples.fip_protocol import FipProtocol

    server = Server(FipProtocol)
    server.handle(BehaviorProtocol.start)(lambda req: None)


def publish_wrong_direction():
    from examples.fip_protocol import FipProtocol, LedPower

    server = Server(FipProtocol)
    asyncio.run(server.publish(FipProtocol.led_power, LedPower(led="uv", power_percent=10)))


attempt("annotation is not Rpc[...] or Channel[...]", wrong_annotation)
attempt("'describe' is reserved for the built-in", reserved_name)
attempt("operation names are snake_case", camel_case)
attempt("two different classes named 'Settings'", duplicate_type_name)
attempt("subclass redefines a channel from BaseProtocol", redefine_base_channel)
attempt("plain bytes field instead of comrx.Bytes", plain_bytes)
attempt("server starts without a handler for every operation", missing_handler)
attempt("handler registered with another protocol's operation", handler_for_other_protocol)
attempt("server publishes to a client-to-server channel", publish_wrong_direction)
