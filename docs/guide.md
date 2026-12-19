# Guide

This page explains how sprig thinks about a rig and how to use it well. It assumes you
have been through [Getting started](getting-started.md).

## Servers own things, clients use them

A **server** owns one device or program: a camera, a task, a valve. It is the authority
on that thing, answers its operations and publishes its channels. A **client** uses it,
and several clients can use one server at once. A rig is usually a few servers and one or
two clients, such as the experiment script and a dashboard.

Decide who is the server by asking who owns the hardware. When Bonsai drives the cameras
and LEDs and a Python script runs the session, the workflow is the server and Python is a
client; the FIP example in the repository works this way. When the task logic lives in
Python and the rig's main workflow records video and shows trials, the Python task is the
server and the workflow is a client, as in the behavior example. A program can be a server
for one protocol and a client of another.

Start order does not matter. Clients never queue requests for a server that is not there,
so a `Start` typed while the rig was rebooting does not fire ten minutes later; `connect`
simply times out, and you can retry it.

## Operations

An operation is a request/reply call, for anything whose outcome the caller must know:
starting, stopping, configuring, measuring. Whatever happens, the caller gets exactly one
answer: the reply, or an error with a code. Declared errors use their type name as the
code (`AlreadyRunning`); the others are `invalid_params` when the request broke the
schema, `method_not_found` when the server has no handler, `internal_error` when the
handler failed, `no_reply` when a Bonsai `Reply` produced nothing, `timeout`, and
`server_stopped` when the server stopped first.

Requests run concurrently, so a slow `Measure` does not hold up a `Stop`. In Python keep
handlers `async` and await slow work (`asyncio.to_thread` for blocking calls); in Bonsai,
`Reply` runs once per call in parallel. Both server and client time out after 10 seconds
by default, so raise both (`Server(..., timeout=60)`, `connect(..., timeout=60)`, or
`Timeout` on the Bonsai operators) for long operations, and bound durations in the spec
(`maximum: 10`) so a request cannot ask for more. When two calls must not overlap, refuse
the second with a declared error such as `Busy` instead of queueing it silently. For a guard
like that to work, the handler must see the state the previous call left: set `Sequential`
on the Bonsai `Reply`, or use `@server.handle(op, sequential=True)` in Python, and that
operation's requests run one at a time in arrival order. The timeout still counts from
arrival; a request that timed out is cancelled so the next can start, and one that timed
out while queued never runs. Without `Sequential` a timed-out request is cancelled too:
its handler (or `Reply` workflow) stops instead of running on with nobody listening. For
something that runs indefinitely, like acquisition, use a `Start` and a `Stop` operation
with a retained `State` channel rather than one call that never returns.

## Errors are values

A failed call does not throw by default. It returns a reply with `error` set, the way an
HTTP response carries a status code, and you decide where failure becomes an exception
with `raise_from_error()` in Python or `RaiseFromError` in Bonsai. On a rig most failures
are expected and have an obvious response, and in a reactive workflow an unhandled
exception stops everything, so values keep the common path readable.

Design the errors callers should handle as types in the spec, list them on the operations
that may return them, and give them the data needed to recover:

```yaml
operations:
  Start: {request: StartRequest, reply: StartReply, errors: [AlreadyRunning]}
types:
  AlreadyRunning:
    properties: {SessionId: {type: string}}
    required: [SessionId]
```

A Python server raises `RpcFault(AlreadyRunning(session_id=current))`; a Bonsai server
routes the refused case to `Raise` inside its `Reply`. The client reads it typed with
`reply.error.as_(AlreadyRunning)` (in C#, `Reply.Error.As<AlreadyRunning>()`). Keep bugs
and hardware faults as `internal_error` rather than a catch-all declared error. Mistakes
in your own code, such as a request that breaks the schema, still raise immediately.

## Channels and state

A channel is a stream with one payload type. By default it carries **events** from the
server to its clients, for data and things that happen: frames, trials, licks. Each event
has a per-channel `seq`, so a client can tell when it missed some. Events are not stored,
so a client only receives what is published after it subscribes.

With `retain_last: true`, the server keeps the last value and sends it to each new
subscriber at once. That is the right way to publish **state**: whether acquisition is
running, the active settings, the total delivered. If a client could ask "what is X
now?", publish X on a retained channel, publish the whole state rather than a change, and
publish an initial value right after the server starts. Operations change state; retained
channels tell everyone about it.

With `direction: client_to_server`, clients send **notifications** and the server
receives them with `server.receive(channel)` in Python or `Subscribe` in Bonsai. There is no
reply, which suits frequent updates where only the latest value matters, like LED power
from a slider. If the client needs to know the outcome, use an operation instead.

On ZeroMQ each channel is a topic. When one server publishes the same kind of data for
several sources, put the source in the payload (`Fiber: 0`) or declare one channel per
source.

## Health and restarts

Every protocol carries two retained channels the runtime manages. `Lifecycle` says
whether the program is up: the server publishes `started` with a new `Instance` id on
every start, and `stopping` before it stops, after answering any running request with
`server_stopped`. Stopping is server-wide: all transports stop together, and a request that
arrives during the 500 ms stop flush also gets `server_stopped`. A client that hears no heartbeat for three periods (one second each by
default) reports `lost` on its own `Lifecycle` stream, and reports the server again when
heartbeats resume; a new `Instance` means the server restarted and its state is new.
`client.alive` gives the same answer as a boolean.

`Heartbeat` says whether the program is working well. The server re-sends its current
status every period, and you set it by publishing, for example
`Heartbeat(code=HeartbeatCode.WARNING, message="frames dropped")`, then `Heartbeat()` when
it clears. The code travels as a string: `ok`, `warning`, `error` or `critical`
(`HeartbeatCode.Warning` and so on in C#). Clients listen to it like any channel. Application state, such as whether a task
is running, is not part of either; declare it yourself.

## Addresses and several instances

Where a server runs is a deployment decision, not part of the protocol. Each address is
the one you pass, else the spec's optional `endpoints`; an address with no port and no
spec port is an error. Changing `endpoints` needs no version bump, and clients never compare it.
Give each protocol its own ports in its spec so two protocols can share a machine.

To run two copies of one protocol on a machine, start each server with its own ports and
name, for example `Server(FipProtocol, name="fip-left")` behind
`ZmqServerTransport(rpc="tcp://*:6555", events="tcp://*:6556")`. Clients only need the rpc
address, such as `connect("zmq://localhost:6555", FipProtocol)`, because the server's
answer to `Describe` tells them where its events are. In Bonsai, set `Addresses`
(servers) or `Address` (clients) and `Name` on each `Create...` operator.

Python servers take `tcp://` endpoints (the ZeroMQ bind addresses), while Bonsai `Create...`
server operators take `zmq://` and `http://` addresses. Python's `connect()` and Bonsai
clients use `zmq://host[:port]` or `http://host[:port]`.

A Bonsai server's `Addresses` defaults to `zmq://*` and is a comma-separated list of
`zmq://<bind>[:<rpc>][?events=<port>]` and `http://<bind>[:<port>]`, such as
`zmq://*:6555?events=6556, http://localhost:6557`; a missing port is the spec's, and with
none there either the address is an error (sprig has no default ports). A client's `Address`
defaults to `zmq://localhost` and is `zmq://<host>[:<rpc>]` or `http://<host>[:<port>]`; over
ZeroMQ it learns the events port from the server's `Describe`. The scheme is
case-insensitive, and any other scheme is an error at build time. One server can listen on
ZeroMQ and HTTP together; both see the same replies, events and retained state.

### HTTP on Windows

The .NET HTTP server uses HTTP.sys, which only lets an ordinary user listen on loopback.
`http://localhost:6557` and `http://127.0.0.1:6557` both work without administrator rights:
the server binds the two names together, so a client may use either. If Windows refuses the
pair, the server falls back to `localhost` alone, and clients must then say `localhost`.
Binding anything else (`http://*:6557`, a host name or a LAN address) needs administrator
rights, or a one-time reservation made by an administrator:

```text
netsh http add urlacl url=http://+:6557/ user=DOMAIN\user
```

Use `url=http://+:6557/` for `*` and `http://<host>:6557/` for a specific host, and delete
it with `netsh http delete urlacl url=...`. When the bind is refused, the error message
prints this command with the prefix filled in. A firewall rule for the port is a separate
step. Python's `HttpServerTransport` binds `127.0.0.1` by default and needs none of this;
pass `host="0.0.0.0"` to listen on the network.

## Naming

Operations are verbs (`Deliver`, `Start`), and their types are `<Operation>Request` and
`<Operation>Reply`. Channels are nouns (`Frames`). The generated Python and C#
classes and the Bonsai operators use these names as written, so pick them once in the spec.

## Versioning

A protocol's `version` is semantic. Adding an operation, a channel, a declared error or an
optional field is a minor change that older peers tolerate, because receivers ignore
unknown fields and servers answer unknown operations with `method_not_found`. Loosening a
constraint is a patch. Removing or renaming anything, changing a type, adding a required
field, tightening a constraint or changing a channel's direction is a major change. On
connect, clients refuse a server with another protocol name or major version, so a
mismatched rig fails at the start of a session instead of in the middle of it.

To evolve a protocol, prefer additive changes: add the new field with a default, or the
new operation next to the old one, and remove the old one in the next major version.
Regenerate and commit with the spec, and let CI's `sprig generate --check` catch anyone who
forgets. To regenerate from a script, call `sprig.generate()` (see the reference). The
libraries are versioned separately: sprig 0.x implements spec format 1.

## Recording

Attach a recorder to the endpoint whose view you want to keep. A server's recording holds
every client's requests and everything it published, starting with the current retained
values; a client's holds what that client asked and saw, which is what you need to
reproduce an experiment script's view. Recording both sides is cheap. Use one folder per
session, with the subject and date in the path, and `folder=` to keep several protocols or
instances apart.

Each line of a recording is `{"direction": "in" | "out", "message": ...}` with the message
exactly as sent, so pandas can read it directly with `pd.read_json(path, lines=True)`.
`open_recording` gives typed events built from the recording's own `protocol.yml`. When a
session looks wrong, check `Heartbeat.jsonl` and `Lifecycle.jsonl` first.

In Bonsai, `Record` has a second form that takes a (server or client, folder) tuple, such
as a generated server node zipped with a string. The string is the root folder, so the
folder can be decided at run time (from the session path, for example). When a new folder
arrives, the previous recording is closed and a new one opens.
Put `Record` with the workflow's other loggers. If it sits inside a logging gate that opens
after the start request, the start message itself is not recorded.

## Watching traffic in Bonsai

To see the messages a server or client sends and receives, add `BFC.Bonsai.Sprig.Design`
and use `MonitorVisualizer`. Its first input is an ImGui frame tick and its second is the
generated server or client node, for example `CreateFipProtocolServer`; it runs its own
`Monitor`, so do not put a `Monitor` node in front of it. The tick comes from an
`ImGuiPanel`, which is in the AllenNeuralDynamics.Core.Design package, not in Bonsai.ImGui.
With only Bonsai.ImGui, add the Bonsai.ImGui.Visualizers.Design package and take the tick
from its `ImGuiVisualizer` (or `ImPlotVisualizer`) node. (`Monitor`, in `BFC.Bonsai.Sprig`, is
the operator underneath: one entry per message, useful for your own logging.) The panel shows a table of messages (time, direction, kind,
name, id or sequence, and latency for requests answered by a reply or error), a search box,
kind and name filters, Live/Paused (paused freezes the table and keeps recording), Clear,
Follow, and the JSON of the selected message with Copy. It keeps the last `Capacity`
messages (1000 by default) and takes its colors from the panel's ImGui style.

## HTTP and clients without generated code

A Python server can sit behind ZeroMQ and HTTP at once:
`server.start(ZmqServerTransport(), HttpServerTransport(port=6580))`, with
`sprigpy[http]` installed. Over HTTP, `GET /describe` returns the manifest,
`POST /rpc/Start` calls an operation, `GET /events/Frames` streams events as server-sent
events (usable from a browser's `EventSource`), and `POST /events/LedPower` sends a
notification. Python and Bonsai clients accept `http://` addresses with the same API, and
Bonsai servers serve them (see [HTTP on Windows](#http-on-windows)). An HTTP client keeps its
event streams open and reopens them when they break, so a server that restarts does not need
the client restarted. After `lost` it replaces its connections, while requests already in
flight may still finish. A client drops a re-sent retained value (same `seq` and `timestamp`)
and delivers an event with a lower `seq` as new, which is how it follows a restarted server.
sprig has no authentication, so keep its ports on a trusted network.

Every server describes itself, so a client can work without generated code:
`sprig.connect("zmq://rig-3:6555")` with no protocol gives `client.manifest`, the server's
spec, and `client.module`, a module with the same classes `sprig generate` would write.
That suits notebooks and generic tools; use generated modules for experiments, where a type
checker and `--check` help.
