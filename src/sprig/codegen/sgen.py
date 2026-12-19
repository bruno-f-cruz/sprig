"""The bonsai.sgen sprig's C# generation is tested with, installed privately on first use."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
from dataclasses import dataclass
from pathlib import Path

from .render import sgen_schema

SGEN_VERSION = "0.9.0"

SGEN_SETUP = "  bonsai.sgen needs the .NET 8 SDK or newer: https://dotnet.microsoft.com/download"

_INSTALL_TIMEOUT = 600

_EXE = "bonsai.sgen.exe" if sys.platform == "win32" else "bonsai.sgen"


@dataclass
class Sgen:
    command: list[str]


def cache_root() -> Path:
    if override := os.environ.get("SPRIG_CACHE_DIR"):
        return Path(override)
    if sys.platform == "win32":
        return Path(os.environ.get("LOCALAPPDATA") or Path.home() / "AppData" / "Local") / "sprig"
    return Path(os.environ.get("XDG_CACHE_HOME") or Path.home() / ".cache") / "sprig"


def tool_dir() -> Path:
    return cache_root() / "bonsai.sgen" / SGEN_VERSION


def _clear_broken(target: Path) -> bool:
    """Move a folder without the executable aside and delete it; True if it turned out to be a good install that just landed."""
    aside = target.with_name(f"{target.name}.broken-{os.getpid()}")
    try:
        os.replace(target, aside)
    except OSError:
        return (target / _EXE).exists()
    if (aside / _EXE).exists():
        try:
            os.replace(aside, target)
            return True
        except OSError:
            pass
    shutil.rmtree(aside, ignore_errors=True)
    return (target / _EXE).exists()


def ensure() -> Sgen | str:
    """The private bonsai.sgen install, installed on first use; or why it is unavailable."""
    target = tool_dir()
    if not (target / _EXE).exists():
        if shutil.which("dotnet") is None:
            return "the .NET 8 SDK (dotnet) is not installed"
        if _clear_broken(target):
            return Sgen([str(target / _EXE)])
        staging = target.with_name(f"{target.name}.tmp-{os.getpid()}")
        shutil.rmtree(staging, ignore_errors=True)
        target.parent.mkdir(parents=True, exist_ok=True)
        try:
            result = subprocess.run(
                check=False,
                args=[
                    "dotnet",
                    "tool",
                    "install",
                    "bonsai.sgen",
                    "--version",
                    SGEN_VERSION,
                    "--tool-path",
                    str(staging),
                ],
                capture_output=True,
                text=True,
                timeout=_INSTALL_TIMEOUT,
            )
        except subprocess.TimeoutExpired:
            shutil.rmtree(staging, ignore_errors=True)
            return f"installing bonsai.sgen {SGEN_VERSION} timed out after {_INSTALL_TIMEOUT} s"
        if result.returncode != 0:
            shutil.rmtree(staging, ignore_errors=True)
            return f"installing bonsai.sgen {SGEN_VERSION} failed:\n{result.stdout}{result.stderr}"
        try:
            os.replace(staging, target)
        except OSError as e:
            shutil.rmtree(staging, ignore_errors=True)
            if not (target / _EXE).exists():
                return f"installing bonsai.sgen {SGEN_VERSION} into {target} failed: {e}"
    return Sgen([str(target / _EXE)])


def run_sgen(sgen: Sgen, spec: object, namespace: str, stem: str, work: Path) -> str:
    """Payload classes from bonsai.sgen."""
    schema = work / f"{stem}.Types.json"
    schema.write_text(json.dumps(sgen_schema(spec), indent=2), encoding="utf-8")  # type: ignore[arg-type]
    out = work / f"sgen-{stem}"
    out.mkdir(exist_ok=True)
    command = [*sgen.command, str(schema), "-o", str(out), "-n", f"{stem}.Types.Generated.cs"]
    command += ["--namespace", namespace, "--serializer", "json"]
    result = subprocess.run(check=False, args=command, capture_output=True, text=True)
    produced = sorted(out.glob("*.cs"))
    if result.returncode != 0 or len(produced) != 1:
        raise SystemExit(f"bonsai.sgen failed for {stem}:\n{result.stdout}{result.stderr}")
    return produced[0].read_text(encoding="utf-8")
