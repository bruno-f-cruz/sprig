---
type: Playbook
title: Build and run
description: Commands to sync, generate, build the C# projects, and run each demo script.
resource: scripts/
tags: [build, demos]
timestamp: 2026-11-29T00:00:00Z
---

Requires uv and the .NET 8 SDK.

```sh
uv sync
uv run python scripts/build.py          # manifest, schema, sgen types, operators
dotnet build dotnet/ComRx.slnx
uv run python scripts/demo_checks.py    # definition-time errors
uv run python scripts/demo_python.py    # one client, ZeroMQ and HTTP
uv run python scripts/demo_csharp.py    # Python client <-> generated C# server
uv run python scripts/demo_bridge.py    # FIP (C#) + behavior (Python) session
uv run python scripts/render_page.py    # generated/demo.html
```

Transcripts of runs are in `generated/transcripts/`.
