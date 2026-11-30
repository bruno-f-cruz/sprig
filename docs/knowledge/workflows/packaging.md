---
type: Playbook
title: Packaging, CI and releases
description: What is published (comrx on PyPI, ComRx and Bonsai.ComRx on NuGet), versions from git tags, the ci.yml jobs, and the one-time setup and steps to release.
resource: .github/workflows/
tags: [packaging, pypi, nuget, ci, release]
timestamp: 2026-11-30T00:00:00Z
---

| Package | Registry | Contains |
|---|---|---|
| `comrx` | PyPI | spec loader, generator and `comrx` CLI, templates, runtime, ZeroMQ, recording; `py.typed` |
| `comrx[http]` | PyPI extra | HTTP transport (fastapi, uvicorn, httpx) |
| `ComRx` | NuGet (net472; net8.0) | C# runtime, no Bonsai dependency |
| `Bonsai.ComRx` | NuGet (net472; net8.0), tag `Bonsai Rx` | operators; depends on ComRx and Bonsai.Core |

Generated per-protocol C# is not a package: it goes in the rig's `Extensions` folder. bonsai.sgen is a local dotnet tool. Examples are not in the wheel; editable installs put the repository root on `sys.path` (`dev-mode-dirs`).

Versions: one version for all three, from the git tag `vX.Y.Z` (Python: hatch-vcs; .NET: `-p:Version`, default in `dotnet/Directory.Build.props`). License MIT.

## CI (`.github/workflows/ci.yml`)

- `python` (ubuntu, windows x py3.11, 3.13): ruff, ruff format, mypy --strict, pytest.
- `dotnet-and-interop` (windows): `comrx generate --check`, build, `dotnet test` on net472 and net8.0, `pytest -m interop`, exported workflows up to date, `dotnet pack` + `uv build` as artifacts.

## Release (`.github/workflows/release.yml`)

On a published GitHub release: check the tag, run generate --check, the C# tests and every pytest test, pack with the tag's version, check the wheel version, publish PyPI (trusted publishing, environment `pypi`) and NuGet (`NUGET_API_KEY`).

One-time setup: a PyPI trusted publisher for the repository and workflow; the repository secret `NUGET_API_KEY`.
