from __future__ import annotations

import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest
from conftest import ROOT

from sprig.codegen import cli, sgen

EXE = "bonsai.sgen.exe" if sys.platform == "win32" else "bonsai.sgen"


@pytest.fixture
def cache(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    monkeypatch.setenv("SPRIG_CACHE_DIR", str(tmp_path / "cache"))
    monkeypatch.setattr(shutil, "which", lambda name: "dotnet")
    return tmp_path / "cache"


def _staging(args: list[str]) -> Path:
    return Path(args[args.index("--tool-path") + 1])


def _record_runs(
    monkeypatch: pytest.MonkeyPatch, *, returncode: int = 0, output: str = "", winner: bool = False
) -> list[list[str]]:
    calls: list[list[str]] = []

    def run(args: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
        calls.append(list(args))
        staging = _staging(args)
        staging.mkdir(parents=True)
        (staging / "partial.dll").write_text("")
        if returncode == 0:
            (staging / EXE).write_text("")
        if winner:
            sgen.tool_dir().mkdir(parents=True)
            (sgen.tool_dir() / EXE).write_text("")
        return subprocess.CompletedProcess(args, returncode, output, "")

    monkeypatch.setattr(subprocess, "run", run)
    return calls


def _leftovers(cache: Path) -> list[str]:
    return sorted(p.name for p in (cache / "bonsai.sgen").iterdir() if ".tmp-" in p.name)


def test_sgen_installs_into_private_versioned_folder(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    calls = _record_runs(monkeypatch)
    found = sgen.ensure()
    target = cache / "bonsai.sgen" / sgen.SGEN_VERSION
    assert sgen.tool_dir() == target
    assert len(calls) == 1
    assert calls[0][:6] == ["dotnet", "tool", "install", "bonsai.sgen", "--version", "0.9.0"]
    assert calls[0][6] == "--tool-path"
    assert calls[0][7].startswith(f"{target}.tmp-")
    assert isinstance(found, sgen.Sgen)
    assert found.command == [str(target / EXE)]


def test_sgen_reuses_existing_install(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    exe = sgen.tool_dir() / EXE
    exe.parent.mkdir(parents=True)
    exe.write_text("")
    calls = _record_runs(monkeypatch)
    assert isinstance(sgen.ensure(), sgen.Sgen)
    assert calls == []


def test_sgen_ignores_repo_tool_manifest(cache: Path, tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    repo = tmp_path / "repo"
    (repo / ".config").mkdir(parents=True)
    (repo / ".config" / "dotnet-tools.json").write_text(
        '{"version": 1, "tools": {"bonsai.sgen": {"version": "0.8.0", "commands": ["bonsai.sgen"]}}}'
    )
    monkeypatch.chdir(repo)
    calls = _record_runs(monkeypatch)
    found = sgen.ensure()
    assert [c[:3] for c in calls] == [["dotnet", "tool", "install"]]
    assert isinstance(found, sgen.Sgen)
    assert found.command == [str(sgen.tool_dir() / EXE)]


def test_sgen_missing_dotnet_reason(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(shutil, "which", lambda name: None)
    reason = sgen.ensure()
    assert isinstance(reason, str)
    assert ".NET 8 SDK" in reason


def test_sgen_failed_install_reports_dotnet_output_and_cleans_up(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _record_runs(monkeypatch, returncode=1, output="nuget unreachable")
    reason = sgen.ensure()
    assert isinstance(reason, str)
    assert "nuget unreachable" in reason
    assert _leftovers(cache) == []
    assert not sgen.tool_dir().exists()


def test_sgen_lost_race_uses_the_winners_install(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    _record_runs(monkeypatch, winner=True)
    found = sgen.ensure()
    assert isinstance(found, sgen.Sgen)
    assert found.command == [str(sgen.tool_dir() / EXE)]
    assert _leftovers(cache) == []


def test_sgen_recovers_from_a_broken_install_folder(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    broken = sgen.tool_dir()
    broken.mkdir(parents=True)
    (broken / "half.dll").write_text("")
    calls = _record_runs(monkeypatch)
    found = sgen.ensure()
    assert len(calls) == 1
    assert isinstance(found, sgen.Sgen)
    assert (sgen.tool_dir() / EXE).exists()
    assert not (sgen.tool_dir() / "half.dll").exists()
    assert _leftovers(cache) == []


def test_sgen_keeps_a_good_install_that_lands_during_recovery(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    sgen.tool_dir().mkdir(parents=True)
    real_replace = os.replace

    def replace(src: Path, dst: Path) -> None:
        (Path(src) / EXE).write_text("")
        real_replace(src, dst)

    monkeypatch.setattr(os, "replace", replace)
    calls = _record_runs(monkeypatch)
    found = sgen.ensure()
    monkeypatch.setattr(os, "replace", real_replace)
    assert calls == []
    assert isinstance(found, sgen.Sgen)
    assert (sgen.tool_dir() / EXE).exists()
    assert sorted(p.name for p in sgen.tool_dir().parent.iterdir()) == [sgen.SGEN_VERSION]


def test_sgen_install_timeout_returns_reason(cache: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    def run(args: list[str], **kwargs: object) -> subprocess.CompletedProcess[str]:
        _staging(args).mkdir(parents=True)
        raise subprocess.TimeoutExpired(args, 1)

    monkeypatch.setattr(subprocess, "run", run)
    reason = sgen.ensure()
    assert isinstance(reason, str)
    assert "timed out" in reason
    assert _leftovers(cache) == []


@pytest.mark.parametrize(
    ("platform", "env", "expected"),
    [
        ("win32", {"LOCALAPPDATA": "C:/L"}, Path("C:/L") / "sprig"),
        ("linux", {"XDG_CACHE_HOME": "/x"}, Path("/x") / "sprig"),
        ("linux", {}, Path.home() / ".cache" / "sprig"),
        ("linux", {"SPRIG_CACHE_DIR": "/o", "XDG_CACHE_HOME": "/x"}, Path("/o")),
    ],
)
def test_cache_root(platform: str, env: dict[str, str], expected: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    for name in ("SPRIG_CACHE_DIR", "XDG_CACHE_HOME", "LOCALAPPDATA"):
        monkeypatch.delenv(name, raising=False)
    for name, value in env.items():
        monkeypatch.setenv(name, value)
    monkeypatch.setattr(sys, "platform", platform)
    assert sgen.cache_root() == expected


def test_generate_check_fails_when_sgen_unavailable(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]
) -> None:
    shutil.copy(ROOT / "examples" / "fip" / "protocol.yml", tmp_path / "protocol.yml")
    config = tmp_path / "sprig.toml"
    config.write_text(
        '[[protocol]]\nspec = "protocol.yml"\npython = "fip.py"\nbonsai = "Extensions"\nnamespace = "Rig.Fip"\n',
        encoding="utf-8",
    )
    monkeypatch.setattr(sgen, "ensure", lambda: "the .NET 8 SDK is not installed")
    assert cli.generate(config, check=True) == 1
    assert "error: the .NET 8 SDK is not installed" in capsys.readouterr().err
