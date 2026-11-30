---
type: Playbook
title: Build and run
description: Commands to generate code, build, test, run the demos, set up the Bonsai environment, and run the example workflows in Bonsai against Python.
resource: scripts/
tags: [build, demos, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

Requires uv and the .NET 8 SDK.

```sh
uv sync --all-extras
dotnet tool restore                      # bonsai.sgen
uv run comrx generate                    # every target in comrx.toml (Python modules, C# types and operators)
dotnet build dotnet/ComRx.slnx
uv run pytest                            # Python; add -m interop for Python <-> Bonsai
dotnet test dotnet/ComRx.slnx            # C#, net472 and net8.0
uv run python scripts/demo_bonsai.py     # Python client -> Bonsai FIP server; Bonsai client -> Python behavior server
uv run python scripts/demo_python.py     # Python server; client from the manifest and from generated code; ZeroMQ and HTTP
uv run python scripts/demo_bridge.py     # FIP (Bonsai) + behavior (Python) session
uv run python scripts/demo_checks.py     # spec errors
uv run python scripts/demo_lifecycle.py  # started, server_stopped, stopping, lost after a crash, expired
```

The demos and tests run workflows through `dotnet/tests/ComRx.Interop`; no Bonsai install needed.

`scripts/regenerate.ps1` does everything after a spec or runtime change: `uv sync`, `comrx generate`, build, repack ComRx and Bonsai.ComRx (after deleting `dotnet/artifacts`, the NuGet cache copies and `.bonsai/Packages/*ComRx.*`), build `Extensions.csproj` (C# 5), export the workflows, reinstall the Bonsai packages.

## In Bonsai

```sh
.bonsai/setup.cmd                                      # pack the packages into dotnet/artifacts, download Bonsai 2.9.1, install
scripts/demo.ps1                                       # fip_server.bonsai started in the editor + scripts/fip_interactive.py
.bonsai/Bonsai.exe examples/bonsai/fip_server.bonsai   # or: Start, then a scripted client:
uv run python scripts/fip_client.py

uv run python scripts/behavior_server.py               # then start examples/bonsai/behavior_client.bonsai
```

Headless: `.bonsai/Bonsai.exe <workflow> --start --no-editor`, or `scripts/demo.ps1 -Headless`. Ports come from the specs (FIP 6555/6556, behavior 7555/7556).

`fip_interactive.py` menu: `1` start, `2` stop, `3` led_power, `4` describe, `5` measure, `q` quit. Requests run in the background, so several can be in flight; replies print with their error, if any. Lifecycle (started, stopping, lost) always prints. Bonsai.exe relaunches itself with `--no-boot`, so `demo.ps1` stops Bonsai by matching the workflow name in process command lines.
