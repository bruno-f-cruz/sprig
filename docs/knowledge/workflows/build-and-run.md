---
type: Playbook
title: Build and run
description: Commands to sync, generate, build the C# projects, and run each demo, including the Python <-> Bonsai demo in both directions.
resource: scripts/
tags: [build, demos]
timestamp: 2026-11-30T00:00:00Z
---

Requires uv and the .NET 8 SDK.

```sh
uv sync
uv run python scripts/build.py          # manifest, schema, sgen types, operators
dotnet build dotnet/ComRx.slnx
uv run python scripts/demo_bonsai.py    # Python client -> Bonsai FIP server; Bonsai client -> Python behavior server
uv run python scripts/demo_python.py    # Python server; dynamic and typed clients; ZeroMQ and HTTP
uv run python scripts/demo_bridge.py    # FIP (Bonsai) + behavior (Python) session
uv run python scripts/demo_checks.py    # protocol definition errors
dotnet/BonsaiHost/bin/Debug/net8.0/BonsaiHost checks   # Bonsai workflow errors
```

Rerun `build.py` and `dotnet build` after changing a protocol. Transcripts are in `generated/transcripts/`.
