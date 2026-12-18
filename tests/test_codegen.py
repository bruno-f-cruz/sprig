"""Generated code: golden files for both targets, generated Python behaves, runtime == static.

Golden files live in tests/golden; ``pytest --update-golden`` rewrites them after an intended change.
"""

from __future__ import annotations

import importlib
import json
import re
import shutil
import subprocess
import sys
import textwrap
from pathlib import Path

import pytest
from conftest import GOLDEN, ROOT, SPECS
from pydantic import ValidationError

import sprig
from sprig import load_spec
from sprig.codegen import cli
from sprig.codegen.render import render_bonsai, render_python
from sprig.spec import snake_case

CASES = [
    (SPECS / "kitchen_sink.yml", "Tests.KitchenSink"),
    (ROOT / "examples" / "fip" / "protocol.yml", "Examples.Fip"),
    (ROOT / "examples" / "behavior" / "protocol.yml", "Examples.Behavior"),
]


def _check_golden(path: Path, text: str, update: bool) -> None:
    if update or not path.exists():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8", newline="\n")
        if not update:
            pytest.fail(f"{path.name} did not exist; written. Review it and rerun.")
        return
    expected = path.read_text(encoding="utf-8")
    assert text == expected, f"{path.name} differs from the generator output; run pytest --update-golden if intended"


@pytest.mark.parametrize(("spec_path", "namespace"), CASES, ids=[c[0].parent.name + "/" + c[0].stem for c in CASES])
def test_golden(spec_path: Path, namespace: str, update_golden: bool) -> None:
    spec = load_spec(spec_path)
    source = spec_path.relative_to(ROOT).as_posix()
    _check_golden(GOLDEN / f"{snake_case(spec.protocol)}.py", render_python(spec, source), update_golden)
    _check_golden(
        GOLDEN / f"{spec.class_name}.Operators.Generated.cs", render_bonsai(spec, namespace, source), update_golden
    )


def test_csharp_avoids_newer_syntax() -> None:
    """Bonsai compiles Extensions as C# 5. A quick textual guard; Sprig.Tests compiles the output at C# 5 to prove it."""
    member_arrow = re.compile(r"^\s*(public|protected|internal|private)[^=(]*(\([^)]*\))?\s*=>", re.MULTILINE)
    for spec_path, namespace in CASES:
        code = render_bonsai(load_spec(spec_path), namespace, "x")
        code = re.sub(r'@"(?:[^"]|"")*"', '""', code)  # string literals hold the spec, not code
        assert not member_arrow.search(code), "expression-bodied member"
        for token in ['$"', "nameof(", "?.", "{ get; } ="]:
            assert token not in code, f"{token!r} is not C# 5"


@pytest.fixture(scope="module")
def kitchen():  # type: ignore[no-untyped-def]
    return sprig.load(SPECS / "kitchen_sink.yml")


def test_generated_models_validate(kitchen) -> None:  # type: ignore[no-untyped-def]
    k = kitchen
    c = k.Configuration(name="abc", started="2026-01-01T00:00:00Z", blob=b"\x00\x01", target={"x": 1, "y": 2})
    assert c.mode is k.Mode.IDLE and c.level is k.Level.MEDIUM and c.gains == [1.0, 1.0] and c.count == 3
    assert isinstance(c.target, k.Point)
    wire = c.model_dump(mode="json")
    assert wire["Blob"] == "AAE=" and wire["Mode"] == "idle" and wire["Level"] == 2, "the spec's names on the wire"
    assert k.Configuration.model_validate(wire) == c
    for bad in [{"name": "ABC"}, {"name": ""}, {"count": 100}, {"gains": []}, {"gains": [-1.0]}, {"channel": "c"}]:
        with pytest.raises(ValidationError):
            k.Configuration(**{"name": "abc", "started": "2026-01-01T00:00:00Z", **bad})
    assert k.Command(verb="go").args == []
    assert k.Command(verb="go").args is not k.Command(verb="go").args  # default_factory, not a shared list


def test_generated_protocol_class(kitchen) -> None:  # type: ignore[no-untyped-def]
    P = kitchen.KitchenSinkProtocol
    assert P.configure.request is kitchen.Configuration
    assert P.configure.errors == (kitchen.Rejected, kitchen.Busy)
    assert P.command.direction is sprig.Direction.CLIENT_TO_SERVER
    assert set(P.__channels__) == {"Heartbeat", "Lifecycle", "Readings", "Status", "Command"}
    assert P.spec().endpoints.zmq.rpc == 9100


def test_runtime_module_equals_static_module() -> None:
    """sprig.load renders the same template the static generator writes, so both describe the same protocol."""
    static = importlib.import_module("examples.fip.fip")
    loaded = sprig.load(ROOT / "examples" / "fip" / "protocol.yml")
    assert static.FipProtocol.spec().manifest() == loaded.FipProtocol.spec().manifest()
    for name in ["StartRequest", "MeasureRequest", "LedPower", "FrameStats"]:
        assert getattr(static, name).model_json_schema() == getattr(loaded, name).model_json_schema()
    assert sprig.load(ROOT / "examples" / "fip" / "protocol.yml") is loaded  # cached by content


def test_loading_a_manifest_builds_the_same_module() -> None:
    fip = load_spec(ROOT / "examples" / "fip" / "protocol.yml")
    from_manifest = sprig.load(fip.manifest())
    assert from_manifest.FipProtocol.spec().digest() == fip.digest()


def test_hostile_text_cannot_inject_code() -> None:
    """Names are identifiers by the spec's checks; free text is rendered as data."""
    evil = '""" + __import__("os").system("exit 1") + """\\\n\'\'\' ; import sys'
    text = textwrap.dedent(
        f"""\
        sprig: 1
        protocol: Evil
        version: 1.0.0
        description: {json.dumps(evil)}
        operations:
          Go: {{request: Thing, reply: Empty, description: {json.dumps(evil)}}}
        types:
          Thing:
            description: {json.dumps(evil)}
            properties:
              X: {{type: string, default: {json.dumps(evil)}, description: {json.dumps(evil)}}}
        """
    )
    module = sprig.load(text)
    assert module.Thing().x == evil
    assert module.EvilProtocol.go.description == evil


def test_examples_are_up_to_date() -> None:
    """What `sprig generate --check` does in CI, for the Python targets (C# needs .NET; CI covers it)."""
    for spec_path, module in [
        (ROOT / "examples" / "fip" / "protocol.yml", "examples/fip/fip.py"),
        (ROOT / "examples" / "behavior" / "protocol.yml", "examples/behavior/behavior.py"),
    ]:
        expected = render_python(load_spec(spec_path), spec_path.relative_to(ROOT).as_posix())
        assert (ROOT / module).read_text(encoding="utf-8") == expected, f"{module} is stale: run sprig generate"


@pytest.mark.skipif(shutil.which("dotnet") is None, reason="no .NET SDK")
def test_generate_check_passes_for_the_repo() -> None:
    result = subprocess.run(
        check=False,
        args=[sys.executable, "-m", "sprig.codegen.cli", "generate", "--check"],
        cwd=ROOT,
        capture_output=True,
        text=True,
    )
    assert result.returncode == 0, result.stdout + result.stderr


def _two_target_config(tmp_path: Path) -> Path:
    shutil.copy(ROOT / "examples" / "fip" / "protocol.yml", tmp_path / "protocol.yml")
    config = tmp_path / "sprig.toml"
    config.write_text(
        '[[protocol]]\nspec = "protocol.yml"\npython = "fip.py"\nbonsai = "Extensions"\nnamespace = "Rig.Fip"\n',
        encoding="utf-8",
    )
    return config


def test_generate_without_sgen_warns_and_still_writes_python(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    monkeypatch.setattr(cli, "find_sgen", lambda root: "bonsai.sgen is not installed")
    assert cli.generate(_two_target_config(tmp_path), check=False) == 0
    err = capsys.readouterr().err
    assert "warning: bonsai.sgen is not installed; skipped the Bonsai code for protocol.yml" in err
    assert f"dotnet tool install bonsai.sgen --version {cli.SGEN_VERSION}" in err
    assert (tmp_path / "fip.py").exists()
    assert not (tmp_path / "Extensions").exists()


def test_generate_check_without_sgen_fails(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    monkeypatch.setattr(cli, "find_sgen", lambda root: "the .NET SDK (dotnet) is not installed")
    assert cli.generate(_two_target_config(tmp_path), check=True) == 1
    assert "error: the .NET SDK (dotnet) is not installed" in capsys.readouterr().err


def test_find_sgen_without_dotnet(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(shutil, "which", lambda name: None)
    assert cli.find_sgen(tmp_path) == "the .NET SDK (dotnet) is not installed"


@pytest.mark.skipif(shutil.which("dotnet") is None, reason="no .NET SDK")
def test_find_sgen_uses_the_repository_manifest() -> None:
    found = cli.find_sgen(ROOT)
    assert isinstance(found, cli.Sgen)
    assert found.command == ["dotnet", "tool", "run", "bonsai.sgen"]
    assert found.version == cli.SGEN_VERSION


def test_golden_python_passes_mypy() -> None:
    result = subprocess.run(
        check=False,
        args=[
            sys.executable,
            "-m",
            "mypy",
            "--strict",
            "--no-error-summary",
            str(GOLDEN / "kitchen_sink.py"),
            str(GOLDEN / "fip.py"),
        ],
        cwd=ROOT,
        capture_output=True,
        text=True,
    )
    assert result.returncode == 0, result.stdout + result.stderr


def test_generated_python_is_marked_generated() -> None:
    lines = render_python(load_spec(SPECS / "kitchen_sink.yml"), "kitchen_sink.yml").splitlines()
    assert lines[0].startswith("# Generated by sprig")
    assert lines[1:3] == ["# ruff: noqa", "# fmt: off"]


def test_generated_python_passes_any_ruff_config(tmp_path: Path) -> None:
    out = tmp_path / "kitchen_sink.py"
    out.write_text(render_python(load_spec(SPECS / "kitchen_sink.yml"), "kitchen_sink.yml"), encoding="utf-8")
    check = [sys.executable, "-m", "ruff", "check", "--isolated", "--select", "ALL", "--ignore", "PGH004", str(out)]
    fmt = [sys.executable, "-m", "ruff", "format", "--isolated", "--check", "--line-length", "60", str(out)]
    for cmd in (check, fmt):
        done = subprocess.run(cmd, capture_output=True, text=True, check=False)
        assert done.returncode == 0, done.stdout + done.stderr


def _reward_config(tmp_path: Path) -> Path:
    shutil.copy(ROOT / "examples" / "reward" / "protocol.yml", tmp_path / "protocol.yml")
    config = tmp_path / "sprig.toml"
    config.write_text('[[protocol]]\nspec = "protocol.yml"\npython = "reward.py"\n', encoding="utf-8")
    return config


def test_public_generate_writes_and_checks(tmp_path: Path) -> None:
    config = _reward_config(tmp_path)
    assert sprig.generate(config) == 0
    assert (tmp_path / "reward.py").exists()
    assert sprig.generate(config, check=True) == 0
    with (tmp_path / "reward.py").open("a", encoding="utf-8") as f:
        f.write("# edited\n")
    assert sprig.generate(config, check=True) == 1


def test_public_generate_raises_on_bad_spec(tmp_path: Path) -> None:
    config = _reward_config(tmp_path)
    (tmp_path / "protocol.yml").write_text("protocol: [\n", encoding="utf-8")
    with pytest.raises(sprig.SpecError):
        sprig.generate(config)
