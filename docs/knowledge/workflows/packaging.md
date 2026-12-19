---
type: Playbook
title: Packaging, CI and releases
description: What is published (sprigpy on PyPI; BFC.Sprig, BFC.Sprig.ZeroMQ, BFC.Sprig.Http, BFC.Bonsai.Sprig and BFC.Bonsai.Sprig.Design on NuGet), versions from release tags (vX.Y.Z, vX.Y.Z-devW), the ci.yml jobs, and trusted publishing to both registries.
resource: .github/workflows/
tags: [packaging, pypi, nuget, ci, release]
timestamp: 2026-12-19T00:00:00Z
---

| Package | Registry | Import / namespace | Contains |
|---|---|---|---|
| `sprigpy` | PyPI | `import sprig`, command `sprig` | spec loader, generator and CLI, templates, runtime, ZeroMQ, recording; `py.typed` |
| `sprigpy[http]` | PyPI extra | `sprig.transports` | HTTP transport (fastapi, uvicorn, httpx) |
| `BFC.Sprig` | NuGet (net472; net8.0) | `Sprig` (assembly `Sprig`) | C# runtime and transport interfaces; no Bonsai or socket dependency |
| `BFC.Sprig.ZeroMQ` | NuGet (net472; net8.0) | `Sprig.ZeroMQ` (assembly `Sprig.ZeroMQ`) | ZeroMQ transports over NetMQ; depends on BFC.Sprig |
| `BFC.Sprig.Http` | NuGet (net472; net8.0) | `Sprig.Http` (assembly `Sprig.Http`) | HTTP server (HttpListener) and client transports; depends on BFC.Sprig |
| `BFC.Bonsai.Sprig` | NuGet (net472; net8.0), tag `Bonsai Rx` | `Bonsai.Sprig` (assembly `Bonsai.Sprig`) | operators (including `Monitor`) and the address factory; depends on BFC.Sprig, BFC.Sprig.ZeroMQ, BFC.Sprig.Http and Bonsai.Core |
| `BFC.Bonsai.Sprig.Design` | NuGet (net472 only), tag `Bonsai Rx` | `Bonsai.Sprig.Design` | `MonitorVisualizer`, the ImGui traffic panel; depends on BFC.Bonsai.Sprig and Bonsai.ImGui.Design. net472 only, like Bonsai.ImGui.Design |

The operators' namespace is `Bonsai.Sprig` (the Bonsai convention), not the package id `BFC.Bonsai.Sprig`.

The Bonsai node icon is `dotnet/Bonsai.Sprig.svg`, embedded as `Bonsai.Sprig.Bonsai.Sprig.svg`; generated nodes point at it with `[WorkflowElementIcon]`. `dotnet/icon.png` is the NuGet package icon.

Generated per-protocol C# is not a package: it goes in the rig's `Extensions` folder. bonsai.sgen is installed privately by sprig on first use. Examples are not in the wheel; editable installs put the repository root on `sys.path` (`dev-mode-dirs`).

## Versions

One version for all six packages (PyPI plus five NuGet ids), from the release tag:

| Tag | PyPI | NuGet |
|---|---|---|
| `v0.1.0` | `0.1.0` | `0.1.0` |
| `v0.1.0-dev3` | `0.1.0.dev3` | `0.1.0-dev3` |

Python takes it from git (hatch-vcs); .NET from `-p:Version` (default in `dotnet/Directory.Build.props`). Other tags are refused. License MIT.

## CI (`.github/workflows/ci.yml`)

- `python` (ubuntu, windows x py3.11, 3.13): ruff, ruff format, mypy --strict, pytest.
- `dotnet-and-interop` (windows): `sprig generate --check`, build, `dotnet test` on net472 and net8.0, `pytest -m interop`, exported workflows up to date, `dotnet pack` + `uv build` as artifacts.

## Release (`.github/workflows/release.yml`)

On a published GitHub release: check the tag, run generate --check, the C# tests and every pytest test, pack with the tag's versions, check the wheel, the sdist and the five nupkg names carry them (each has an icon and a net472 build; every one but Design also has net8.0), then publish. Run the workflow by hand (`workflow_dispatch` with a tag such as `v0.2.0`) for the same steps without publishing. Both registries use trusted publishing (GitHub OIDC), so no API key is stored.

| Job | Environment | How |
|---|---|---|
| `pypi` | `pypi` | `pypa/gh-action-pypi-publish` |
| `nuget` | `nuget` | `NuGet/login` exchanges the OIDC token for a short-lived key, then `dotnet nuget push` |

One-time setup:

1. PyPI: add a pending trusted publisher for project `sprigpy` (this repository, workflow `release.yml`, environment `pypi`).
2. nuget.org: add a trusted publishing policy (this repository, workflow `release.yml`, environment `nuget`), and the repository secret `NUGET_USER` = the nuget.org profile name.
3. GitHub: create the environments `pypi` and `nuget`.

nuget.org trusted publishing is per package id. When a release adds a package, add the new id to the policy before publishing: for 0.2.0 that is `BFC.Sprig.Http` and `BFC.Bonsai.Sprig.Design`. Until then the `nuget` job fails for those packages (`--skip-duplicate` does not help).
