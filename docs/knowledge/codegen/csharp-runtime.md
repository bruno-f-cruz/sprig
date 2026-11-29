---
type: Component
title: C# runtime and FipServer host
description: dotnet/ComRx (net472 + net8.0, NetMQ) server runtime and the .NET 8 FipServer host that wires generated operators like a workflow.
resource: dotnet/ComRx/RpcServer.cs
tags: [csharp, netmq, bonsai]
timestamp: 2026-11-29T00:00:00Z
---

- `dotnet/ComRx`: targets net472 and net8.0; Bonsai.Core 2.9.1, NetMQ 4.0.1.12. Uses the same [ZeroMQ framing](../transports/zmq.md) as Python. Contains `RpcServerRegistry`.
- `dotnet/FipServer`: .NET 8 console host that chains the generated FIP operators the way a `.bonsai` workflow would. Used by `demo_csharp.py` and `demo_bridge.py`.
- Request deserialization is Newtonsoft only; JSON Schema constraints are not enforced server-side.
