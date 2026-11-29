"""Run bonsai.sgen (a local dotnet tool, see .config/dotnet-tools.json)."""

from __future__ import annotations

import subprocess
from pathlib import Path


def run_sgen(schema: Path, output: Path, namespace: str, serializers: tuple[str, ...] = ("json",)) -> None:
    subprocess.run(["dotnet", "tool", "restore"], check=True, capture_output=True)
    subprocess.run(
        [
            "dotnet",
            "tool",
            "run",
            "bonsai.sgen",
            str(schema),
            "-o",
            str(output.parent),
            "-n",
            output.name,
            "--namespace",
            namespace,
            "--serializer",
            *serializers,
        ],
        check=True,
        capture_output=True,
    )
