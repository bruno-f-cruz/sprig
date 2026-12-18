"""Running a program's ``main`` on an event loop that ZeroMQ works with."""

from __future__ import annotations

import asyncio
import sys
import typing as t

T = t.TypeVar("T")


def run(main: t.Coroutine[t.Any, t.Any, T]) -> T:
    """Run ``main`` to completion. On Windows it uses a selector loop, which ZeroMQ sockets use natively."""
    if sys.platform == "win32":
        with asyncio.Runner(loop_factory=asyncio.SelectorEventLoop) as runner:
            return runner.run(main)
    return asyncio.run(main)
