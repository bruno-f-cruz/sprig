"""Recording: everything a server or client sends and receives, as JSON lines, plus the spec that explains it.

A recording is one folder per protocol (named after the protocol unless you name it)::

    <root>/fip/
      protocol.yml     the exact spec the code was generated from: the key to every other file
      session.json     who recorded, from where, when (one entry per run with append=True)
      rpc.jsonl        requests, replies and errors, in both directions
      <channel>.jsonl  one file per channel (events and notifications)

Each line is ``{"direction": "in" | "out", "received_at": ..., "message": <the message as on the wire>}``.
Python (``Recorder``) and Bonsai (``Record``) write the same layout; ``open_recording`` reads either, with typed
models built from the recording's own ``protocol.yml``.
"""

from __future__ import annotations

import asyncio
import contextlib
import json
import types
import typing as t
from datetime import datetime
from importlib.metadata import PackageNotFoundError, version
from pathlib import Path

from .envelope import Event, Message, Notification, parse_message, utcnow
from .spec import Direction, Spec, load_spec, spec_text

if t.TYPE_CHECKING:
    from .client import Client
    from .server import Server

RPC_KINDS = frozenset({"request", "reply", "error"})


def _sprig_version() -> str:
    try:
        return version("pysprig")
    except PackageNotFoundError:
        return "dev"


class Recorder:
    """Writes a recording of one server or client.

    ``Recorder(root)`` writes to ``root/<protocol>``; ``folder=`` names it. An existing folder is refused unless
    ``append=True``. Use ``async with Recorder(root) as rec: rec.attach(client)``.
    """

    def __init__(self, root: str | Path, folder: str | None = None, append: bool = False) -> None:
        self.root = Path(root)
        self.folder_name = folder
        self.append = append
        self.path: Path | None = None
        self._files: dict[str, t.TextIO] = {}
        self._tasks: list[asyncio.Task[None]] = []
        self._session: dict[str, t.Any] = {}
        self._endpoint: Server | Client | None = None

    # -- attaching -------------------------------------------------------------------------------------------
    def attach(self, endpoint: Server | Client) -> Path:
        """Start recording ``endpoint`` (a Server or a Client). Returns the recording folder."""
        from .client import Client
        from .server import Server

        if self._endpoint is not None:
            raise RuntimeError("a Recorder records one server or client")
        if isinstance(endpoint, Server):
            spec, side, name, where = endpoint.protocol.spec(), "server", endpoint.name, endpoint.manifest().bound
        elif isinstance(endpoint, Client):
            side, name, where = "client", endpoint.name, endpoint.manifest.bound
            if endpoint.protocol is not None and endpoint.protocol.__protocol_spec__ is not None:
                spec = endpoint.protocol.spec()  # the exact text the client was generated from
            else:  # only the server's manifest: its normalized form, without what the server filled in
                spec = endpoint.manifest.model_copy(deep=True, update={"bound": {}})
                for op in spec.operations.values():
                    op.handled = None
        else:
            raise TypeError(f"can only record a Server or a Client, not {type(endpoint).__name__}")
        self._open(spec, side, name, where, endpoint)
        if isinstance(endpoint, Server):
            for channel in spec.channels:  # start from the current state, as a subscribing client would
                retained = endpoint.retained(channel)
                if retained is not None:
                    self._tap("out", retained)
        endpoint._taps.append(self._tap)
        if isinstance(endpoint, Client):
            for channel, ch in spec.channels.items():
                if ch.direction is Direction.SERVER_TO_CLIENT:
                    self._tasks.append(asyncio.create_task(self._subscribe(endpoint, channel)))
        self._endpoint = endpoint
        assert self.path is not None
        return self.path

    def _open(self, spec: Spec, side: str, name: str, where: dict[str, str], endpoint: Server | Client) -> None:
        path = self.root / (self.folder_name or spec.protocol)
        if path.exists() and not self.append:
            raise FileExistsError(f"{path} exists; pass append=True to add to it, or another folder name")
        path.mkdir(parents=True, exist_ok=True)
        self.path = path
        spec_file = path / "protocol.yml"
        text = spec_text(spec)
        if spec_file.exists() and load_spec(spec_file).digest() != spec.digest():
            raise ValueError(f"{path} holds a recording of a different spec; record into another folder")
        spec_file.write_text(text, encoding="utf-8", newline="\n")
        session_file = path / "session.json"
        previous = json.loads(session_file.read_text(encoding="utf-8")) if session_file.exists() else {}
        self._session = {
            "sprig": 1,
            "protocol": spec.protocol,
            "version": spec.version,
            "recorder": f"python {_sprig_version()}",
            "side": side,
            "name": name,
            "endpoints": where,
            "runs": [*previous.get("runs", []), {"started": utcnow().isoformat(), "stopped": None}],
        }
        self._write_session()

    def _write_session(self) -> None:
        assert self.path is not None
        (self.path / "session.json").write_text(json.dumps(self._session, indent=2) + "\n", encoding="utf-8")

    # -- writing ---------------------------------------------------------------------------------------------
    def _tap(self, direction: str, raw: dict[str, t.Any]) -> None:
        """Called by the server or client for every message it sends ("out") or receives ("in")."""
        if self.path is None or raw.get("name") == "_alive":
            return
        kind = raw.get("kind")
        file = "rpc" if kind in RPC_KINDS else str(raw.get("name"))
        message = {k: v for k, v in raw.items() if k != "received_at"}
        line = {
            "direction": direction,
            "received_at": raw.get("received_at") or utcnow().isoformat(),
            "message": message,
        }
        handle = self._files.get(file)
        if handle is None:
            handle = self._files[file] = open(  # noqa: SIM115 - kept open for the recording, closed in close()
                self.path / f"{file}.jsonl", "a", encoding="utf-8", buffering=1, newline="\n"
            )
        handle.write(json.dumps(line, separators=(",", ":")) + "\n")  # line-buffered: a crash loses at most one line

    async def _subscribe(self, client: Client, channel: str) -> None:
        async for event in client._transport.events(channel):
            self._tap("in", event)

    # -- closing ---------------------------------------------------------------------------------------------
    async def close(self) -> None:
        for task in self._tasks:
            task.cancel()
        for task in self._tasks:
            with contextlib.suppress(asyncio.CancelledError, Exception):
                await task
        if self._endpoint is not None:
            with contextlib.suppress(ValueError):
                self._endpoint._taps.remove(self._tap)
        if self._session:
            self._session["runs"][-1]["stopped"] = utcnow().isoformat()
            self._write_session()
        for handle in self._files.values():
            handle.close()
        self._files.clear()

    async def __aenter__(self) -> t.Self:
        return self

    async def __aexit__(self, *exc: object) -> None:
        await self.close()


class Recording:
    """A recording folder, read with typed models built from its own protocol.yml."""

    def __init__(self, path: str | Path) -> None:
        from .loader import load

        self.path = Path(path)
        self.spec: Spec = load_spec(self.path / "protocol.yml")
        self.session: dict[str, t.Any] = json.loads((self.path / "session.json").read_text(encoding="utf-8"))
        self.module: types.ModuleType = load(self.spec)
        self.protocol = getattr(self.module, self.spec.class_name)

    @property
    def files(self) -> list[str]:
        return sorted(p.stem for p in self.path.glob("*.jsonl"))

    def lines(self, file: str) -> t.Iterator[dict[str, t.Any]]:
        """The raw lines of one file. A torn last line (the recorder crashed mid-write) is skipped."""
        path = self.path / f"{file}.jsonl"
        if not path.exists():
            return
        with path.open(encoding="utf-8") as handle:
            for text in handle:
                try:
                    yield json.loads(text)
                except json.JSONDecodeError:
                    continue

    def channel(self, name: str) -> t.Iterator[Event[t.Any] | Notification[t.Any]]:
        """Messages on a channel, typed: ``Event[FrameStats]`` (or ``Notification[...]``), with ``received_at``."""
        ch = self.spec.channels[name]
        model = getattr(self.module, ch.payload, None) or _builtin(ch.payload)
        kind = Event if ch.direction is Direction.SERVER_TO_CLIENT else Notification
        typed = kind[model]
        for line in self.lines(name):
            yield typed.model_validate({**line["message"], "received_at": line["received_at"]})

    def rpc(self) -> t.Iterator[tuple[str, Message[t.Any]]]:
        """Requests, replies and errors in order, as (direction, message); payloads stay JSON."""
        for line in self.lines("rpc"):
            message = parse_message({**line["message"], "received_at": line["received_at"]})
            yield line["direction"], message

    def runs(self) -> list[tuple[datetime, datetime | None]]:
        return [
            (datetime.fromisoformat(r["started"]), datetime.fromisoformat(r["stopped"]) if r["stopped"] else None)
            for r in self.session.get("runs", [])
        ]


def _builtin(name: str) -> type[t.Any]:
    from . import base, protocol

    return t.cast(type[t.Any], getattr(base, name, None) or getattr(protocol, name))


def open_recording(path: str | Path) -> Recording:
    """Open a recording folder written by Python or Bonsai."""
    return Recording(path)
