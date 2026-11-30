---
type: Playbook
title: Build and run
description: Commands to generate, build, run the demos, set up the Bonsai environment, and run the example workflows in Bonsai against Python.
resource: scripts/
tags: [build, demos, bonsai]
timestamp: 2026-11-30T00:00:00Z
---

Requires uv and the .NET 8 SDK.

```sh
uv sync
uv run python scripts/build.py          # manifests, schemas, sgen types, operators (into examples/bonsai/Extensions)
dotnet build dotnet/ComRx.slnx
uv run python scripts/demo_bonsai.py    # Python client -> Bonsai FIP server; Bonsai client -> Python behavior server
uv run python scripts/demo_python.py    # Python server; dynamic and typed clients; ZeroMQ and HTTP
uv run python scripts/demo_bridge.py    # FIP (Bonsai) + behavior (Python) session
uv run python scripts/demo_checks.py    # protocol definition errors
uv run python scripts/demo_lifecycle.py # started, server_stopped, stopping, lost after a crash, expired
dotnet/BonsaiHost/bin/Debug/net8.0/BonsaiHost checks   # Bonsai workflow errors
```

The demos run workflows through `BonsaiHost`; no Bonsai install needed.

`scripts/regenerate.ps1` does everything after a protocol or runtime change. It runs, in order:

- `uv sync`
- `build.py`
- `dotnet build`
- a ComRx repack, after deleting `dotnet/artifacts`, `~/.nuget/packages/comrx` and `.bonsai/Packages/ComRx.*`
- a build of `Extensions.csproj` (C# 5)
- `BonsaiHost export examples/bonsai`
- a Bonsai package reinstall

## In Bonsai

```sh
.bonsai/setup.cmd                                      # pack ComRx into dotnet/artifacts, download Bonsai 2.9.1, install packages
scripts/demo.ps1                                       # fip_server.bonsai started in the editor + scripts/fip_interactive.py
.bonsai/Bonsai.exe examples/bonsai/fip_server.bonsai   # or: Start, then a scripted client:
uv run python scripts/fip_client.py

uv run python scripts/behavior_server.py               # then start examples/bonsai/behavior_client.bonsai
```

Headless: `.bonsai/Bonsai.exe <workflow> --start --no-editor`, or `scripts/demo.ps1 -Headless`.

The `fip_interactive.py` menu:

- `1` start, which asks for a frame rate
- `2` stop
- `3` led_power, which asks for the LED and power
- `4` describe
- `5` measure, which asks for the LED and duration
- `q` quit

Requests run as background tasks, so several can be in flight. Stdin is read on a daemon thread, and streamed events print above the prompt. State and heartbeat print only when they change; lifecycle (started, stopping, lost) always prints. `BonsaiHost watch-behavior <seconds>` runs a Bonsai client that prints the behavior server's lifecycle. Bonsai.exe relaunches itself with `--no-boot`, so `demo.ps1` stops Bonsai by matching the workflow name in process command lines.

Transcripts are in `generated/transcripts/`.
