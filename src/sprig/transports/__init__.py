"""Transports. ZeroMQ is always available; HTTP needs the ``http`` extra (``pip install sprigpy[http]``)."""

from __future__ import annotations

import typing as t

from .zmq import ZmqClientTransport, ZmqServerTransport

if t.TYPE_CHECKING:
    from .http import HttpClientTransport, HttpServerTransport

__all__ = ["HttpClientTransport", "HttpServerTransport", "ZmqClientTransport", "ZmqServerTransport"]


def __getattr__(name: str) -> t.Any:
    if name in ("HttpClientTransport", "HttpServerTransport"):
        try:
            from . import http
        except ModuleNotFoundError as e:
            raise ModuleNotFoundError(
                f"{name} needs the http extra: pip install 'sprigpy[http]' ({e.name} missing)"
            ) from e
        return getattr(http, name)
    raise AttributeError(name)
