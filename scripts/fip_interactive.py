"""Keyboard-driven client for examples/bonsai/fip_server.bonsai. Launched by demo.ps1.

    uv run python scripts/fip_interactive.py

Events streamed by the workflow (state, frames, heartbeat changes) print as they arrive.
"""

import asyncio
import sys
import threading
import typing as t

from pydantic import ValidationError

from examples.fip.fip import FipProtocol, LedPower, MeasureRequest, StartRequest
from sprig import Client, Empty, Reply, connect

if sys.platform == "win32":
    asyncio.set_event_loop_policy(asyncio.WindowsSelectorEventLoopPolicy())  # pyzmq asyncio needs a selector loop

URL = "zmq://localhost:6555"
MENU = """
  1  start       (asks for a frame rate)
  2  stop
  3  led_power   (asks for LED and power)
  4  describe
  5  measure     (asks for LED and duration; slow, so fire several and watch them overlap)
  q  quit

Requests run in the background: you can send the next one before the last reply arrives.
"""
PROMPT = "> "


def show(line: str) -> None:
    """Print above the prompt without eating what the user is typing."""
    sys.stdout.write(f"\r{line}\n{PROMPT}")
    sys.stdout.flush()


def stdin_lines(loop: asyncio.AbstractEventLoop) -> asyncio.Queue[str | None]:
    """Read stdin on a daemon thread so Ctrl+C and quit never wait on a blocked input()."""
    queue: asyncio.Queue[str | None] = asyncio.Queue()

    def read() -> None:
        for line in sys.stdin:
            loop.call_soon_threadsafe(queue.put_nowait, line.strip())
        loop.call_soon_threadsafe(queue.put_nowait, None)

    threading.Thread(target=read, daemon=True).start()
    return queue


async def watch(fip: Client) -> None:
    async def state() -> None:  # republished every second; print changes
        last = None
        async for e in fip.listen(FipProtocol.state):
            if e.payload.running != last:
                last = e.payload.running
                show(f"[event] state #{e.seq}: running={e.payload.running}")

    async def frames() -> None:
        async for e in fip.listen(FipProtocol.frames):
            show(f"[event] frames #{e.seq}: {e.payload.fps:.1f} fps, {e.payload.frames_acquired} frames")

    async def heartbeat() -> None:  # print changes
        last = None
        async for e in fip.listen(FipProtocol.heartbeat):
            if (e.payload.code, e.payload.message) != last:
                last = (e.payload.code, e.payload.message)
                show(f"[event] heartbeat #{e.seq}: {e.payload.code.name} {e.payload.message}")

    async def lifecycle() -> None:  # started / stopping from the server; lost when its heartbeat stops
        async for e in fip.listen(FipProtocol.lifecycle):
            show(f"[event] lifecycle: {e.payload.state.value} (server instance {e.payload.instance}, from {e.source})")

    await asyncio.gather(state(), frames(), heartbeat(), lifecycle())


async def ask(lines: asyncio.Queue[str | None], question: str, default: str) -> str:
    sys.stdout.write(f"  {question} [{default}]: ")
    sys.stdout.flush()
    answer = await lines.get()
    if answer is None:
        raise EOFError
    return answer or default


async def connect_when_ready() -> Client:
    print(f"connecting to {URL} (waiting for the Bonsai workflow to start)...")
    while True:
        try:
            return await connect(URL, FipProtocol, name="python", timeout=5)
        except TimeoutError:
            print("  still waiting...")


async def report(label: str, request: t.Awaitable[Reply[t.Any]]) -> None:
    """Await one request in the background and print its outcome."""
    reply = await request
    if reply.error is None:
        show(f"{label} -> {reply.payload}")
    else:
        show(f"{label} -> error {reply.error.code}: {reply.error.message}")


async def run(fip: Client, choice: str, lines: asyncio.Queue[str | None], background: set[asyncio.Task[None]]) -> None:
    def send(label: str, request: t.Awaitable[Reply[t.Any]]) -> None:
        task = asyncio.create_task(report(label, request))
        background.add(task)
        task.add_done_callback(background.discard)
        show(f"{label} sent")

    if choice == "1":
        rate = float(await ask(lines, "frame rate (Hz)", "20"))
        send("start", fip.invoke(FipProtocol.start, StartRequest(frame_rate_hz=rate)))
    elif choice == "2":
        send("stop", fip.invoke(FipProtocol.stop, Empty()))
    elif choice == "5":
        led = await ask(lines, "led (green | red | uv)", "green")
        duration = float(await ask(lines, "duration (s)", "3"))
        send(
            f"measure {led} {duration:g} s",
            fip.invoke(FipProtocol.measure, MeasureRequest(led=led, duration_s=duration)),
        )
    elif choice == "3":
        led = await ask(lines, "led (green | red | uv)", "green")
        power = float(await ask(lines, "power %", "50"))
        await fip.send(FipProtocol.led_power, LedPower(led=led, power_percent=power))
        show("led_power sent (the workflow answers with a heartbeat)")
    elif choice == "4":
        m = fip.manifest
        for name, op in m.operations.items():
            show(f"  rpc {name}: handled={op.handled}")
        for name in m.channels:
            show(f"  channel {name}")
    else:
        show(f"unknown choice {choice!r}")


async def main() -> None:
    lines = stdin_lines(asyncio.get_running_loop())
    async with await connect_when_ready() as fip:
        m = fip.manifest
        print(f"connected to {m.protocol} {m.version}")
        print(MENU)
        watcher = asyncio.create_task(watch(fip))
        background: set[asyncio.Task[None]] = set()
        sys.stdout.write(PROMPT)
        sys.stdout.flush()
        try:
            while (choice := await lines.get()) not in (None, "q"):
                if not choice:
                    sys.stdout.write(PROMPT)
                    sys.stdout.flush()
                    continue
                try:
                    await run(fip, choice, lines, background)
                except ValidationError as e:
                    show("invalid input: " + "; ".join(f"{err['loc'][0]}: {err['msg']}" for err in e.errors()))
                except ValueError as e:
                    show(f"invalid input: {e}")
        except EOFError:
            pass
        finally:
            if background:
                await asyncio.wait(background, timeout=15)  # let replies still in flight arrive
            watcher.cancel()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
