---
type: Component
title: Recording
description: The recording layout both runtimes write (protocol.yml, session.json, rpc.jsonl, a JSONL file per channel), the line format, append rules, and reading recordings typed from their own spec.
resource: src/sprig/recording.py
tags: [recording, jsonl, data]
timestamp: 2026-11-30T00:00:00Z
---

# Schema

```text
<root>/<folder>/          folder: the protocol name unless given
  protocol.yml            exact spec text the recording endpoint's code was generated from
  session.json            {sprig, protocol, version, recorder: "python x" | "bonsai x", side, name, endpoints?, runs: [{started, stopped}]}
  rpc.jsonl               requests, replies, errors (both directions)
  <channel>.jsonl         events / notifications per channel
```

Line: `{"direction": "in" | "out", "received_at": <local ISO time>, "message": <message as on the wire>}`. Lines are written line-buffered (Python) or flushed every 100 ms (C#); a torn last line is skipped by the reader. An existing folder is refused unless `append` (a new run is added; a different spec is refused). A server recorder starts with the current retained values; `_alive` is not recorded.

| | Python | Bonsai / C# |
|---|---|---|
| write | `async with Recorder(root, folder=None, append=False) as rec: rec.attach(server_or_client)` | `Record` sink (`Path`, `Folder`, `Append`) after a server or client; `Recorder.Attach(server, root)` |
| read | `rec = open_recording(path)`: `rec.channel("frames")` -> typed `Event[FrameStats]` with `received_at`; `rec.rpc()` -> `(direction, message)`; `rec.session`, `rec.runs()`, `rec.module` | read with Python |

A client recorder copies the exact spec when the client has the generated protocol class, else the server's normalized manifest.
