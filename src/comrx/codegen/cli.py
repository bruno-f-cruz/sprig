"""``comrx`` command line: generate code from specs, check specs.

comrx generate [--check] [--config comrx.toml]
comrx check SPEC...
comrx manifest SPEC          # print the normalized manifest
"""

from __future__ import annotations

import argparse
import difflib
import json
import shutil
import subprocess
import sys
import tempfile
import tomllib
from dataclasses import dataclass
from pathlib import Path

from ..spec import SpecError, load_spec
from .render import render_bonsai, render_python, sgen_schema


@dataclass
class Target:
    spec: Path
    python: Path | None
    bonsai: Path | None
    namespace: str | None


def read_config(path: Path) -> list[Target]:
    data = tomllib.loads(path.read_text(encoding="utf-8"))
    root = path.parent
    targets = []
    for entry in data.get("protocol", []):
        targets.append(
            Target(
                spec=root / entry["spec"],
                python=root / entry["python"] if "python" in entry else None,
                bonsai=root / entry["bonsai"] if "bonsai" in entry else None,
                namespace=entry.get("namespace"),
            )
        )
    return targets


def _relative(path: Path, root: Path) -> str:
    try:
        return path.resolve().relative_to(root.resolve()).as_posix()
    except ValueError:
        return path.as_posix()


SGEN_VERSION = "0.9.0"
"""The bonsai.sgen version comrx's generated C# is tested with."""

SGEN_SETUP = f"""\
  bonsai.sgen writes the C# payload classes. To install it:
    1. Install the .NET 8 SDK or newer: https://dotnet.microsoft.com/download
    2. Then, in this repository (pins the version for everyone who clones it):
         dotnet new tool-manifest
         dotnet tool install bonsai.sgen --version {SGEN_VERSION}
       or once per machine:
         dotnet tool install --global bonsai.sgen --version {SGEN_VERSION}"""


@dataclass
class Sgen:
    command: list[str]
    version: str


def _listed_sgen_version(args: list[str], cwd: Path) -> str | None:
    """bonsai.sgen's version in a ``dotnet tool list`` table, or None."""
    result = subprocess.run(
        check=False, args=["dotnet", "tool", "list", *args], cwd=cwd, capture_output=True, text=True
    )
    for line in result.stdout.splitlines():
        cells = line.split()
        if len(cells) >= 2 and cells[0].lower() == "bonsai.sgen":
            return cells[1]
    return None


def find_sgen(root: Path) -> Sgen | str:
    """bonsai.sgen from the repository's tool manifest, else a global install; or why it is missing."""
    if shutil.which("dotnet") is None:
        return "the .NET SDK (dotnet) is not installed"
    if (root / ".config" / "dotnet-tools.json").exists() or (root / "dotnet-tools.json").exists():
        subprocess.run(check=False, args=["dotnet", "tool", "restore"], cwd=root, capture_output=True)
        version = _listed_sgen_version([], root)
        if version:
            return Sgen(["dotnet", "tool", "run", "bonsai.sgen"], version)
    version = _listed_sgen_version(["--global"], root)
    if version:
        return Sgen([shutil.which("bonsai.sgen") or "bonsai.sgen"], version)
    return "bonsai.sgen is not installed"


def outputs(target: Target, root: Path, work: Path, sgen: Sgen | None) -> dict[Path, str]:
    """Every file a target generates, as {path: text}; Bonsai files only with ``sgen``. sgen runs in ``work``."""
    spec = load_spec(target.spec)
    source = _relative(target.spec, root)
    files: dict[Path, str] = {}
    if target.python:
        files[target.python] = render_python(spec, source)
    if target.bonsai and sgen:
        if not target.namespace:
            raise SystemExit(f"{target.spec}: a bonsai target needs a namespace")
        stem = spec.class_name
        files[target.bonsai / f"{stem}.Operators.Generated.cs"] = render_bonsai(spec, target.namespace, source)
        files[target.bonsai / f"{stem}.Types.Generated.cs"] = run_sgen(sgen, spec, target.namespace, stem, work)
    return files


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


def generate(config: Path, check: bool) -> int:
    root = config.parent
    targets = read_config(config)
    stale: list[str] = []
    sgen: Sgen | None = None
    bonsai = [t for t in targets if t.bonsai]
    if bonsai:
        found = find_sgen(root)
        if isinstance(found, str):
            names = ", ".join(_relative(t.spec, root) for t in bonsai)
            level = "error" if check else "warning"
            print(f"{level}: {found}; skipped the Bonsai code for {names}.\n{SGEN_SETUP}", file=sys.stderr)
            if check:
                return 1  # cannot tell whether the C# is up to date
        else:
            sgen = found
            if sgen.version.split("+")[0] != SGEN_VERSION:
                print(
                    f"warning: bonsai.sgen {sgen.version} found; comrx is tested with {SGEN_VERSION}, "
                    f"so the generated C# may differ. To pin it: dotnet tool install bonsai.sgen --version {SGEN_VERSION}",
                    file=sys.stderr,
                )
    with tempfile.TemporaryDirectory() as tmp:
        for target in targets:
            for path, text in outputs(target, root, Path(tmp), sgen).items():
                current = path.read_text(encoding="utf-8") if path.exists() else None
                if current == text:
                    continue
                rel = _relative(path, root)
                if check:
                    stale.append(rel)
                    diff = difflib.unified_diff(
                        (current or "").splitlines(keepends=True),
                        text.splitlines(keepends=True),
                        rel,
                        rel + " (generated)",
                        n=1,
                    )
                    sys.stdout.writelines(list(diff)[:60])
                else:
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text(text, encoding="utf-8", newline="\n")
                    print(f"wrote {rel}")
    if stale:
        print(f"\n{len(stale)} generated file(s) out of date; run `comrx generate`:", *stale, sep="\n  ")
        return 1
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="comrx", description="Generate code from comrx protocol specs.")
    sub = parser.add_subparsers(dest="command", required=True)
    gen = sub.add_parser("generate", help="write every target listed in comrx.toml")
    gen.add_argument("--config", type=Path, default=Path("comrx.toml"))
    gen.add_argument("--check", action="store_true", help="write nothing; exit 1 if generated files are stale")
    chk = sub.add_parser("check", help="load and check specs")
    chk.add_argument("specs", nargs="+", type=Path)
    man = sub.add_parser("manifest", help="print a spec's normalized manifest as YAML")
    man.add_argument("spec", type=Path)
    args = parser.parse_args(argv)

    try:
        if args.command == "generate":
            return generate(args.config, args.check)
        if args.command == "check":
            for path in args.specs:
                spec = load_spec(path)
                print(
                    f"{path}: {spec.protocol} {spec.version}, {len(spec.operations)} operations, {len(spec.channels)} channels"
                )
            return 0
        print(load_spec(args.spec).to_yaml(), end="")
        return 0
    except SpecError as e:
        print(f"error: {e}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
