---
type: Playbook
title: Packaging, CI and releases
description: What is published (pysprig on PyPI, BFC.Sprig and BFC.Sprig.Bonsai on NuGet), versions from release tags (vX.Y.Z, vX.Y.Z-devW), the ci.yml jobs, and trusted publishing to both registries.
resource: .github/workflows/
tags: [packaging, pypi, nuget, ci, release]
timestamp: 2026-11-30T00:00:00Z
---

| Package | Registry | Import / namespace | Contains |
|---|---|---|---|
| `pysprig` | PyPI | `import sprig`, command `sprig` | spec loader, generator and CLI, templates, runtime, ZeroMQ, recording; `py.typed` |
| `pysprig[http]` | PyPI extra | `sprig.transports` | HTTP transport (fastapi, uvicorn, httpx) |
| `BFC.Sprig` | NuGet (net472; net8.0) | `Sprig` (assembly `Sprig`) | C# runtime, no Bonsai dependency |
| `BFC.Sprig.Bonsai` | NuGet (net472; net8.0), tag `Bonsai Rx` | `Bonsai.Sprig` (assembly `Bonsai.Sprig`) | operators; depends on BFC.Sprig and Bonsai.Core |

The operators' namespace is `Bonsai.Sprig`, not `BFC.Sprig.Bonsai`: inside `BFC.Sprig.*`, C# would resolve every `Bonsai.X` to `BFC.Sprig.Bonsai.X`.

Generated per-protocol C# is not a package: it goes in the rig's `Extensions` folder. bonsai.sgen is a local dotnet tool. Examples are not in the wheel; editable installs put the repository root on `sys.path` (`dev-mode-dirs`).

## Versions

One version for all three packages, from the release tag:

| Tag | PyPI | NuGet |
|---|---|---|
| `v0.1.0` | `0.1.0` | `0.1.0` |
| `v0.1.0-dev3` | `0.1.0.dev3` | `0.1.0-dev3` |

Python takes it from git (hatch-vcs); .NET from `-p:Version` (default in `dotnet/Directory.Build.props`). Other tags are refused. License MIT.

## CI (`.github/workflows/ci.yml`)

- `python` (ubuntu, windows x py3.11, 3.13): ruff, ruff format, mypy --strict, pytest.
- `dotnet-and-interop` (windows): `sprig generate --check`, build, `dotnet test` on net472 and net8.0, `pytest -m interop`, exported workflows up to date, `dotnet pack` + `uv build` as artifacts.

## Release (`.github/workflows/release.yml`)

On a published GitHub release: check the tag, run generate --check, the C# tests and every pytest test, pack with the tag's versions, check the wheel and both nupkg names carry them, then publish. Both registries use trusted publishing (GitHub OIDC), so no API key is stored.

| Job | Environment | How |
|---|---|---|
| `pypi` | `pypi` | `pypa/gh-action-pypi-publish` |
| `nuget` | `nuget` | `NuGet/login` exchanges the OIDC token for a short-lived key, then `dotnet nuget push` |

One-time setup:

1. PyPI: add a pending trusted publisher for project `pysprig` (this repository, workflow `release.yml`, environment `pypi`).
2. nuget.org: add a trusted publishing policy (this repository, workflow `release.yml`, environment `nuget`), and the repository secret `NUGET_USER` = the nuget.org profile name.
3. GitHub: create the environments `pypi` and `nuget`.
