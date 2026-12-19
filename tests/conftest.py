"""Shared fixtures: golden files, free ports, and the .NET interop host (started once per target framework).

The interop harness follows bonsai.sgen's tests: MSBuild tells us how to run the host for each target framework,
and tests are parametrized over those frameworks. Interop tests are marked ``interop`` and skip without .NET.
"""

from __future__ import annotations

import json
import shlex
import shutil
import socket
import subprocess
import threading
import typing as t
from dataclasses import dataclass, field
from functools import cache
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
TESTS = ROOT / "tests"
SPECS = TESTS / "specs"
GOLDEN = TESTS / "golden"
INTEROP = ROOT / "dotnet" / "tests" / "Sprig.Interop" / "Sprig.Interop.csproj"


def pytest_addoption(parser: pytest.Parser) -> None:
    parser.addoption("--update-golden", action="store_true", help="rewrite tests/golden from the generators")


@pytest.fixture
def update_golden(request: pytest.FixtureRequest) -> bool:
    return bool(request.config.getoption("--update-golden"))


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return int(s.getsockname()[1])


def free_ports() -> tuple[int, int]:
    a = free_port()
    b = free_port()
    while b == a:
        b = free_port()
    return a, b


# -- the .NET interop host -----------------------------------------------------------------------------------


def _run(*command: str | Path) -> str:
    result = subprocess.run(check=False, args=[str(c) for c in command], capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"{' '.join(map(str, command))} failed:\n{result.stdout}{result.stderr}")
    return result.stdout


@cache
def frameworks() -> list[str]:
    output = _run("dotnet", "msbuild", INTEROP, "-getProperty:TargetFrameworks")
    return [f for f in output.strip().split(";") if f]


@cache
def _built() -> bool:
    _run("dotnet", "build", INTEROP, "-v", "q", "--nologo")
    return True


@cache
def run_command(framework: str) -> list[str]:
    """How MSBuild runs the host for one target framework (sgen's conftest does the same)."""
    _built()
    output = _run(
        "dotnet",
        "msbuild",
        INTEROP,
        f"-p:TargetFramework={framework}",
        "-getProperty:RunCommand",
        "-getProperty:RunArguments",
    )
    props = json.loads(output)["Properties"]
    return [props["RunCommand"], *shlex.split(props["RunArguments"])]


def pytest_generate_tests(metafunc: pytest.Metafunc) -> None:
    """Interop tests run once per target framework of the host (net472, net8.0)."""
    if "framework" in metafunc.fixturenames:
        if shutil.which("dotnet") is None:
            metafunc.parametrize("framework", [pytest.param(None, marks=pytest.mark.skip(reason="no .NET SDK"))])
        else:
            metafunc.parametrize("framework", frameworks())


@dataclass
class Host:
    """A running Sprig.Interop scenario. Lines it prints are collected; closing stdin stops it."""

    proc: subprocess.Popen[str]
    lines: list[str] = field(default_factory=list)
    ready: threading.Event = field(default_factory=threading.Event)

    def stop(self, timeout: float = 15) -> int:
        if self.proc.poll() is None:
            try:
                assert self.proc.stdin is not None
                self.proc.stdin.close()
            except OSError:
                pass
            try:
                self.proc.wait(timeout)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(5)
        return self.proc.returncode

    def kill(self) -> None:
        self.proc.kill()
        self.proc.wait(5)

    def wait_line(self, predicate: t.Callable[[str], bool], timeout: float = 10) -> str:
        import time

        end = time.monotonic() + timeout
        while time.monotonic() < end:
            for line in list(self.lines):
                if predicate(line):
                    return line
            time.sleep(0.05)
        raise TimeoutError("no matching line in host output:\n" + "\n".join(self.lines))


def start_host(framework: str, *args: str, wait_ready: bool = True) -> Host:
    """Start ``Sprig.Interop <args>`` for a framework and wait for it to print 'ready'."""
    proc = subprocess.Popen(
        [*run_command(framework), *args],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    )
    host = Host(proc)

    def pump() -> None:
        assert proc.stdout is not None
        for line in proc.stdout:
            line = line.rstrip()
            if line == "ready":
                host.ready.set()
            else:
                host.lines.append(line)
        host.ready.set()

    threading.Thread(target=pump, daemon=True).start()
    if wait_ready and not host.ready.wait(60):
        host.kill()
        raise TimeoutError("interop host did not become ready")
    if proc.poll() is not None and wait_ready:
        raise RuntimeError("interop host exited:\n" + "\n".join(host.lines))
    return host


@dataclass
class FipHost:
    host: Host
    transport: str
    rpc: int
    events: int | None = None

    @property
    def url(self) -> str:
        return f"{self.transport}://localhost:{self.rpc}"


@pytest.fixture(params=["zmq", "http"])
def bonsai_fip(framework: str, request: pytest.FixtureRequest) -> t.Iterator[FipHost]:
    """The FIP server workflow (generated operators + Extensions), built by Bonsai, on free ports, over each transport."""
    if request.param == "zmq":
        rpc, events = free_ports()
        fip = FipHost(start_host(framework, "serve", f"zmq://*:{rpc}?events={events}"), "zmq", rpc, events)
    else:
        port = free_port()
        fip = FipHost(start_host(framework, "serve", f"http://localhost:{port}"), "http", port)
    try:
        yield fip
    finally:
        fip.host.stop()
