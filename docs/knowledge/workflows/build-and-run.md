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
dotnet/BonsaiHost/bin/Debug/net8.0/BonsaiHost checks   # Bonsai workflow errors
```

The demos run workflows through `BonsaiHost`; no Bonsai install needed.

## In Bonsai

```sh
.bonsai/setup.cmd                                      # pack ComRx into dotnet/artifacts, download Bonsai 2.9.1, install packages
.bonsai/Bonsai.exe examples/bonsai/fip_server.bonsai   # Start, then:
uv run python scripts/fip_client.py

uv run python scripts/behavior_server.py               # then start examples/bonsai/behavior_client.bonsai
```

Headless: `.bonsai/Bonsai.exe <workflow> --start --no-editor`.

After a protocol change: `build.py`, then `BonsaiHost export examples/bonsai`. After a runtime change: bump the ComRx `Version` (Bonsai.config and Extensions.csproj too), or delete `dotnet/artifacts`, `~/.nuget/packages/comrx` and `.bonsai/Packages/ComRx.*`, then run setup.

Transcripts are in `generated/transcripts/`.
