---
type: Test Suite
title: Testing
description: The three test layers - pytest (spec, golden files, runtime, recording), MSTest (generated code compiled as C# 5, operators, runtime), and pytest-driven Python<->Bonsai interop on net472 and net8.0 - and how to run them.
resource: tests/
tags: [tests, pytest, mstest, interop, golden]
timestamp: 2026-11-30T00:00:00Z
---

| Layer | Where | Covers |
|---|---|---|
| spec | `tests/test_spec.py` | every loader check with its message and line; normalization; manifest round trip; digests |
| golden | `tests/test_codegen.py`, `tests/golden/`, `tests/specs/kitchen_sink.yml` | rendered Python and C# vs golden files; generated models validate; mypy --strict on golden Python; `comrx.load` == static; hostile specs; examples up to date; `comrx generate --check` |
| Python runtime | `tests/test_runtime.py` | calls, declared errors, replies as values, timeouts, ports from the spec, `client.module`, lifecycle, lost, server_stopped (ZeroMQ, HTTP), expired, unhandled operations, received_at, clock offset, client table |
| recording | `tests/test_recording.py` | server and client recordings read back typed; append; torn last line |
| C# | `dotnet/tests/ComRx.Tests` (MSTest) | generated code compiles as C# 5 (Roslyn); operator build/start errors; Reply copy; runtime: Send, lifecycle, heartbeat status, server_stopped, client table, clock offset, recorder, disposed endpoints, schema validator |
| interop | `tests/test_interop.py` (`-m interop`) | per framework (net472, net8.0): Python client <-> Bonsai FIP server (describe, errors, events, concurrency, constraints, invalid notifications, expired, server_stopped, lost, recording read in Python); Bonsai client <-> Python server (call sequence, RaiseFromError, lifecycle, version mismatch, client table) |

The interop harness follows bonsai.sgen's: `tests/conftest.py` asks MSBuild for the host's run command per target framework and parametrizes over them; tests skip without the .NET SDK. Tests use free ports from the OS.

# Examples
```sh
uv run pytest                    # everything but interop
uv run pytest -m interop         # Python <-> Bonsai, builds dotnet/tests/ComRx.Interop
uv run pytest --update-golden    # after an intended generator change
dotnet test dotnet/ComRx.slnx    # C#, both frameworks
```
