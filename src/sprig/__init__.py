"""sprig: request/reply and pub/sub protocols written as YAML specs, for Python and Bonsai."""

import os
from pathlib import Path

from ._run import run
from .base import BaseProtocol, Heartbeat, HeartbeatCode, Lifecycle, LifecycleState
from .client import Client, ParamsError, RemoteError, Subscription, connect
from .envelope import ErrorCode, ErrorInfo, ErrorReply, Event, Message, MessageKind, Notification, Reply, Request
from .loader import load
from .protocol import Channel, Direction, Empty, Model, Protocol, ProtocolError, Rpc, channel, rpc
from .recording import Recorder, Recording, open_recording
from .server import RpcFault, Server
from .spec import Spec, SpecError, load_spec
from .types import Bytes


def generate(config: str | os.PathLike[str] = "sprig.toml", *, check: bool = False) -> int:
    """Run ``sprig generate`` on ``config``; returns its exit status (0 written or up to date, 1 stale).

    Raises ``SpecError`` for an invalid spec. Targets resolve against the config's folder.
    """
    from .codegen import cli

    return cli.generate(Path(config), check)


__all__ = [
    "BaseProtocol",
    "Bytes",
    "Channel",
    "Client",
    "Direction",
    "Empty",
    "ErrorCode",
    "ErrorInfo",
    "ErrorReply",
    "Event",
    "Heartbeat",
    "HeartbeatCode",
    "Lifecycle",
    "LifecycleState",
    "Message",
    "MessageKind",
    "Model",
    "Notification",
    "ParamsError",
    "Protocol",
    "ProtocolError",
    "Recorder",
    "Recording",
    "RemoteError",
    "Reply",
    "Request",
    "Rpc",
    "RpcFault",
    "Server",
    "Spec",
    "SpecError",
    "Subscription",
    "channel",
    "connect",
    "generate",
    "load",
    "load_spec",
    "open_recording",
    "rpc",
    "run",
]
