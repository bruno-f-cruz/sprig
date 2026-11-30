---
type: Playbook
title: Build and run
description: Commands to generate code, build, test, set up the Bonsai environment, and run the example workflows in Bonsai against Python.
resource: scripts/
tags: [build, demos, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

Requires uv and the .NET 8 SDK.

```sh
uv sync --all-extras
dotnet tool restore                      # bonsai.sgen
uv run sprig generate                    # every target in sprig.toml (Python modules, C# types and operators)
dotnet build dotnet/Sprig.slnx
uv run pytest                            # Python; add -m interop for Python <-> Bonsai
dotnet test dotnet/Sprig.slnx            # C#, net472 and net8.0
```

`scripts/regenerate.ps1` does everything after a spec or runtime change: `uv sync`, `sprig generate`, build, repack Sprig and Bonsai.Sprig (after deleting `dotnet/artifacts`, the NuGet cache copies and `.bonsai/Packages/*Sprig.*`), build `Extensions.csproj` (C# 5), export the workflows, reinstall the Bonsai packages.

## In Bonsai

```sh
.bonsai/setup.cmd                                      # pack the packages into dotnet/artifacts, download Bonsai 2.9.1, install
scripts/demo.ps1                                       # fip_server.bonsai started in the editor + scripts/fip_interactive.py
uv run python -m examples.behavior.task                # Python behavior server; then start examples/bonsai/behavior_client.bonsai
```

Headless: `.bonsai/Bonsai.exe <workflow> --start --no-editor`, or `scripts/demo.ps1 -Headless`. Ports come from the specs (FIP 6555/6556, behavior 7555/7556).

`fip_interactive.py` menu: `1` start, `2` stop, `3` led_power, `4` describe, `5` measure, `q` quit. Requests run in the background, so several can be in flight; replies print with their error, if any. Lifecycle (started, stopping, lost) always prints. Bonsai.exe relaunches itself with `--no-boot`, so `demo.ps1` stops Bonsai by matching the workflow name in process command lines.
