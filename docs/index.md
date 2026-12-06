---
hide:
  - navigation
  - toc
---

<div class="sprig-hero" markdown>

<div class="sprig-hero-grid" markdown>

<div markdown>

# sprig

<p class="lead">Write a protocol once, as a YAML spec, and get typed servers and clients
for <strong>Python</strong> and <strong>Bonsai</strong>. Lifecycle, heartbeats,
timeouts, schema checks and recording come built in.</p>

[Get started](getting-started.md){ .md-button .md-button--primary }
[Guide](guide.md){ .md-button }
[GitHub](https://github.com/bruno-f-cruz/sprig){ .md-button }

</div>

```yaml title="protocol.yml"
sprig: 1
protocol: Fip
version: 0.3.0

operations:
  Start: {request: StartRequest, reply: StartReply,
          errors: [AlreadyRunning]}
  Stop: {request: Empty, reply: StopReply}

channels:
  Frames: {payload: FrameStats}
  LedPower: {payload: LedPower,
             direction: client_to_server}

types:
  StartRequest:
    properties:
      FrameRateHz: {type: number, default: 20.0,
                    exclusiveMinimum: 0, maximum: 100}
  # ...
```

</div>

</div>

## What sprig does

An experiment is rarely one program. A Python script runs the session, a Bonsai workflow
drives the camera, another process runs the task, and a dashboard watches all of them.
Usually each pair ends up with its own hand-written messages, ports and error handling,
and a typo becomes a silent failure in the middle of a session.

With sprig, each device or program gets one contract: a spec listing the **operations**
it answers (request/reply calls like `Start` or `Measure`) and the **channels** it streams
on (events like `Frames`, or commands like `LedPower`). `sprig generate` turns the spec
into a typed Python module and into Bonsai operators, so both sides agree by
construction. Python checks payloads with pydantic and mypy, Bonsai refuses to build a
workflow whose types do not match, and servers validate every request before your code
sees it.

The runtimes also do the things every rig needs and nobody wants to write: every request
gets exactly one answer, servers announce when they start and stop and send heartbeats,
clients notice when a server disappears, and every message can be recorded next to the
spec that describes it, so the data can be read back years later.

```python
async with await connect("zmq://rig-3", FipProtocol) as fip:
    reply = await fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=30))
    print("session", reply.raise_from_error().session_id)
    async for event in fip.listen(FipProtocol.frames):
        print(event.seq, event.payload.fps)
```

Install it with `pip install sprigpy` for Python, and the `BFC.Bonsai.Sprig` package from
the Bonsai package manager. Then follow [Getting started](getting-started.md).

sprig is released under the MIT license. Report problems on
[GitHub issues](https://github.com/bruno-f-cruz/sprig/issues).
