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


def outputs(target: Target, root: Path, work: Path) -> dict[Path, str]:
    """Every file a target generates, as {path: text}. bonsai.sgen runs in ``work``."""
    spec = load_spec(target.spec)
    source = _relative(target.spec, root)
    files: dict[Path, str] = {}
    if target.python:
        files[target.python] = render_python(spec, source)
    if target.bonsai:
        if not target.namespace:
            raise SystemExit(f"{target.spec}: a bonsai target needs a namespace")
        stem = spec.class_name
        files[target.bonsai / f"{stem}.Operators.Generated.cs"] = render_bonsai(spec, target.namespace, source)
        files[target.bonsai / f"{stem}.Types.Generated.cs"] = run_sgen(spec, target.namespace, stem, work)
    return files


def run_sgen(spec: object, namespace: str, stem: str, work: Path) -> str:
    """Payload classes from bonsai.sgen (local dotnet tool, see .config/dotnet-tools.json)."""
    schema = work / f"{stem}.Types.json"
    schema.write_text(json.dumps(sgen_schema(spec), indent=2), encoding="utf-8")  # type: ignore[arg-type]
    out = work / f"sgen-{stem}"
    out.mkdir(exist_ok=True)
    command = ["dotnet", "tool", "run", "bonsai.sgen", str(schema), "-o", str(out), "-n", f"{stem}.Types.Generated.cs"]
    command += ["--namespace", namespace, "--serializer", "json"]
    result = subprocess.run(check=False, args=command, capture_output=True, text=True)
    produced = sorted(out.glob("*.cs"))
    if result.returncode != 0 or len(produced) != 1:
        raise SystemExit(f"bonsai.sgen failed for {stem}:\n{result.stdout}{result.stderr}")
    return produced[0].read_text(encoding="utf-8")


def generate(config: Path, check: bool) -> int:
    root = config.parent
    stale: list[str] = []
    with tempfile.TemporaryDirectory() as tmp:
        if any(t.bonsai for t in read_config(config)):
            subprocess.run(["dotnet", "tool", "restore"], cwd=root, check=True, capture_output=True)
        for target in read_config(config):
            for path, text in outputs(target, root, Path(tmp)).items():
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
            if args.check is False and shutil.which("dotnet") is None:
                print("note: the .NET SDK is needed for bonsai targets (bonsai.sgen)", file=sys.stderr)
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
