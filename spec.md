# sprig protocol specification

## Abstract

sprig is a request/reply and publish/subscribe protocol between the parts of a rig. One YAML document per protocol (the spec) declares its operations, channels and types; servers and clients in any language are generated from it and speak one JSON wire format over ZeroMQ or HTTP. Every conforming implementation provides lifecycle, heartbeat, timeouts, schema checks, timestamps and recording, so applications never re-implement them.

**Status:** spec format `sprig: 1`, implemented by sprig 0.x (Python `sprig`, C# `Sprig` and `Bonsai.Sprig`). While sprig is pre-1.0, wire fixes such as string heartbeat codes stay within format 1.

**Conventions:** MUST, MUST NOT, SHOULD, SHOULD NOT and MAY are used as in RFC 2119. JSON examples are illustrative; field order is not significant. Times are UTC ISO 8601 unless stated.

## 1. Terminology

| Term | Meaning |
| --- | --- |
| Spec | The YAML document (`protocol.yml`) that defines one protocol. The only hand-written definition. |
| Protocol | The set of operations, channels and types a spec declares, identified by `protocol` and `version`. |
| Server | The endpoint that owns the protocol's state: it answers operations and publishes server-to-client channels. Exactly one per protocol instance. |
| Client | An endpoint that connects to a server, sends requests and client-to-server notifications, and receives events. Zero or more per server. |
| Endpoint | A server or a client. |
| Operation | A named request/reply pair with declared errors. |
| Channel | A named stream of messages in one direction. |
| Message | One JSON object on the wire with the common header (section 5). |
| Manifest | The normalized spec a server returns from `Describe`, plus runtime fields. |
| Instance | One run of a server, identified by a random id that changes on restart. |
| Heartbeat period | The interval at which a server re-sends its heartbeat; the unit for liveness timeouts. |

## 2. Architecture

One server owns a protocol instance; any number of clients connect to it. Both sides are generated from the same spec, and everything listed under each side is done by the runtime, not the application.

```text
                         protocol.yml
                              │  sprig generate / sprig.load
              ┌───────────────┴────────────────┐
              ▼                                ▼
┌──────────────────────────┐        ┌──────────────────────────────┐
│ Server (one per instance)│◄───────│ Clients (zero or more)       │
│ answers each request once│ request, notification, _Alive          │
│ validates against schemas│───────►│ check protocol, major version│
│ publishes, retains       │ reply or error (same id)               │
│ re-sends heartbeat       │  DEALER -> ROUTER, rpc port            │
│ announces started/stop.  │───────►│ never queue for absent server│
│ tracks live clients      │ event (incl. heartbeat, lifecycle)     │
│                          │  XPUB -> SUB, events port              │
└──────────────────────────┘        │ report lost                  │
                                    └──────────────────────────────┘
```

Requests and replies share one bidirectional connection; events flow one way on a second. A process MAY be a server of one protocol and a client of others (a rig's FIP server in Bonsai, a behavior client to a Python task).

## 3. The spec document

A spec is a YAML 1.2 mapping. Unknown keys MUST be refused at every level.

| Key | Required | Meaning |
| --- | --- | --- |
| `sprig` | no, default 1 | Spec format version. A loader MUST refuse a version it does not know. |
| `protocol` | yes | Name (see Names). Default server name, recording folder and code prefix (`Fip` -> `FipProtocol`). |
| `version` | yes | Semantic version of the protocol (section 11). |
| `description` | no | Human text, carried into generated docs. |
| `endpoints.zmq.rpc`, `endpoints.zmq.events` | no | Default ZeroMQ ports, used only when a server or client is given no address (section 10.1). If both are known they MUST be distinct. |
| `endpoints.http.port` | no | Default HTTP port, used the same way. |
| `operations.<name>` | no | `request` and `reply` (type names), `errors` (list of type names), `description`. |
| `channels.<name>` | no | `payload` (type name), `direction` (`server_to_client` default, or `client_to_server`), `retain_last` (default false), `description`. |
| `types.<Name>` | no | A schema (section 4). |

**Names.** The protocol, operations, channels, fields and types are PascalCase, with acronyms written as words (`HttpPort`, not `HTTPPort`). These are the names on the wire and in recordings. Generators convert them to each language's convention: Python uses snake_case for fields and protocol members (`FrameRateHz` -> `frame_rate_hz`, `LedPower` -> `led_power`), C# uses them as written. The conversion is lossless, so a field that would become a keyword (`Class` -> `class`) is refused. `Describe`, `Heartbeat` and `Lifecycle` are reserved. Names starting with `_` cannot be declared and are kept for internal messages such as `_Alive`.

**Built-ins.** Every protocol implicitly contains the types `Empty`, `Heartbeat`, `HeartbeatCode`, `Lifecycle` and `LifecycleState`, the operation `Describe` and the channels `Heartbeat` and `Lifecycle` (section 8). A spec MUST NOT redefine them.

**Validation.** A loader MUST check that every referenced type exists, that request, reply, error and payload types are object types, that defaults validate against their schemas, and that ports are valid. Errors SHOULD name the file, line and key path, for example `protocol.yml:28: channels.frames: unknown key 'about 2 Hz'`.

**Normalization.** Loading fills every default, expands references and adds the built-ins. A normalized spec MUST load back unchanged. Its digest (a hash of the normalized form without runtime fields) identifies generated code built from it.

```yaml
sprig: 1
protocol: Fip
version: 0.3.0
endpoints:
  zmq: {rpc: 6555, events: 6556}
operations:
  Start: {request: StartRequest, reply: StartReply, errors: [AlreadyRunning]}
  Stop: {request: Empty, reply: StopReply, errors: [NotRunning]}
channels:
  State: {payload: State, retain_last: true}
  Frames: {payload: FrameStats}
  LedPower: {payload: LedPower, direction: client_to_server}
types:
  StartRequest:
    properties:
      FrameRateHz: {type: number, default: 20.0, exclusiveMinimum: 0, maximum: 100}
  StartReply:
    properties: {SessionId: {type: string}}
    required: [SessionId]
```

## 4. Type system

Types are a subset of JSON Schema 2020-12. `$ref: Name` is shorthand for `#/$defs/Name`; `properties` implies `type: object`; `{}` is an object with no fields. Inline object schemas MUST be refused: every object is a named type, so every language gets one class per type.

Supported keywords: `type` (including `[T, "null"]`), `properties`, `required`, `items`, `additionalProperties`, `enum` (with `x-enumNames` for integer enums), `$ref`, `oneOf`, `format`, `default`, `description`, `title`, `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `minLength`, `maxLength`, `pattern`, `minItems`, `maxItems`. Other keywords MUST be refused.

| Schema | JSON value | Python | C# |
| --- | --- | --- | --- |
| `string` | string | `str` | `string` |
| `string`, `format: byte` | base64 string | `sprig.Bytes` | `byte[]` |
| `string`, `format: date-time` | ISO 8601 string | `datetime` | `DateTimeOffset` |
| `integer` | number | `int` | `int` or `long` |
| `number` | number | `float` | `double` |
| `boolean` | true or false | `bool` | `bool` |
| `array` with `items` | array | `list[T]` | `List<T>` |
| object type | object | pydantic model | class |
| `enum` | string or integer | `Enum` | `enum` |
| `[T, "null"]` | value or null | `T \| None` | nullable |

A server MUST validate every request and client-to-server notification against its schema and answer an invalid request with `invalid_params` (section 6). A client SHOULD validate replies and events. Fields a schema does not declare MUST be ignored, so a newer peer can add optional fields (section 11). An object type with only `additionalProperties` is a map from string keys to values of that schema.

## 5. Message format

Every message is one UTF-8 JSON object with the same header. Five kinds exist. The header fields and the ErrorInfo fields are lowercase; they belong to the protocol, not to a spec.

| Field | On | Meaning |
| --- | --- | --- |
| `kind` | all | `request`, `reply`, `error`, `event` (server to client) or `notification` (client to server) |
| `name` | all | The operation (request, reply, error) or channel (event, notification) |
| `timestamp` | all | The sender's UTC clock when the message was made, ISO 8601 with at least millisecond precision |
| `source` | all | The sending endpoint's name. Servers default to the protocol name. |
| `id` | request, reply, error | Correlation id chosen by the client, unique among its pending requests |
| `seq` | event, notification | Per-channel counter, starting at 1, increasing by 1 per message the sender publishes |
| `payload` | all | The typed value. For `error`, an ErrorInfo object. |

The payload type follows from `kind` and `name` through the spec: a request carries the operation's `request` type, a reply its `reply` type, an event or notification the channel's `payload` type.

**ErrorInfo** is `{code: string, message: string, data: object | null}`. For a declared error, `code` is the error type's name and `data` is a value of that type.

```json
{"kind": "request", "name": "Start", "id": "7f3a", "source": "clabe-1",
 "timestamp": "2026-11-29T10:02:14.501Z", "payload": {"FrameRateHz": 30}}
{"kind": "error", "name": "Start", "id": "7f3a", "source": "Fip",
 "timestamp": "2026-11-29T10:02:14.503Z",
 "payload": {"code": "AlreadyRunning", "message": "already running", "data": {"SessionId": "s1"}}}
{"kind": "event", "name": "Frames", "seq": 1204, "source": "Fip",
 "timestamp": "2026-11-29T10:02:14.510Z", "payload": {"Fps": 29.9, "FramesAcquired": 1204}}
```

## 6. Operations

A client sends a `request`; the server answers with exactly one `reply` or `error` carrying the same `id` and `name`. That rule is the core guarantee: every request a server receives MUST get one response, whatever happens to the handler, and never two.

**Concurrency.** A server MUST be able to run several requests at once, including several of the same operation, and MAY answer them in any order. Clients match responses by `id`, never by order.

**Server-side outcomes.**

| Code | When |
| --- | --- |
| declared type name (e.g. `AlreadyRunning`) | The handler raised one of the operation's declared errors; `data` holds it. |
| `method_not_found` | Unknown operation, or one with no handler. A server MAY start without every handler; `Describe` reports `handled: false`. |
| `invalid_params` | The payload fails the request schema. |
| `internal_error` | The handler failed with anything else, or raised an error the operation does not declare. |
| `no_reply` | The handler finished without producing a reply. |
| `timeout` | The handler did not finish within the server's timeout (default 10 s). |
| `server_stopped` | The server stopped while the request was running. |

A reply that a handler produces after its request was already answered (for example after `timeout`) MUST be dropped.

**Client-side outcomes.** A client MUST present every response, including errors, as a value: a reply object holding the original request, the received payload or none, and an ErrorInfo or none. A helper (`raise_from_error()`, `RaiseFromError`) turns an error into an exception, the way HTTP clients raise on a status. When no response arrives within the client's timeout, the client MUST produce a reply with code `timeout` itself. Only misuse, such as a payload that fails the schema before sending, MAY raise directly.

**No stale sends.** A client MUST NOT queue a request for a server it is not connected to, and MUST NOT send a request whose caller already gave up. This keeps a reconnecting server from running old commands.

## 7. Channels

A channel carries a stream of values of one type in one direction, with no reply.

| Direction | Kind | Sent by | Delivered to |
| --- | --- | --- | --- |
| `server_to_client` (default) | `event` | the server | every subscribed client |
| `client_to_server` | `notification` | any client | the server |

**Delivery.** Channels are at-most-once and unacknowledged. Messages from one sender on one channel arrive in order. A slow subscriber MAY lose events; it MUST NOT slow the publisher.

**Sequence numbers.** The sender numbers each channel's messages from 1. A client MUST drop a re-sent retained value: an event with the same `seq` and `timestamp` as the last one it delivered on that channel. It SHOULD count gaps as dropped messages and expose the count. A new server instance (section 8) restarts numbering, so a lower `seq`, or the same `seq` with another `timestamp`, is a new event: the client delivers it and counts from there.

**Retained values.** On a channel with `retain_last: true`, the server keeps the last value and MUST deliver it to each client when that client subscribes, so a client that joins late still learns the current state. It MUST deliver the stored event unchanged (the same `seq` and `timestamp`), so clients can tell a re-send from a new event. `Heartbeat` and `Lifecycle` are retained.

**Server-managed channels.** Applications MUST NOT publish on `Lifecycle`; the runtime does. Publishing on `Heartbeat` sets the status the runtime re-sends (section 8).

## 8. Base protocol

Every protocol includes these members. Implementations MUST provide them without application code.

| Member | Type | Behavior |
| --- | --- | --- |
| `Describe` operation | `Empty` -> manifest | Returns the normalized spec plus `handled` per operation and the `bound` addresses. Always handled. |
| `Heartbeat` channel | `Heartbeat{Code, Message}` | Retained. The server re-sends its current status every heartbeat period (default 1 s). `Code` is the string `ok`, `warning`, `error` or `critical`. |
| `Lifecycle` channel | `Lifecycle{State, Instance, HeartbeatPeriodS}` | Retained. The server publishes `started` when it starts and `stopping` before it stops. Clients add `lost` locally. |
| `_Alive` notification | none | Internal. Each client sends it every heartbeat period so the server knows which clients are live. Not declared in specs or recorded. |

**Server start.** Bind, pick a new random `Instance`, publish `Lifecycle: started` and the initial heartbeat, then accept requests.

**Server stop.** Answer every running request with `server_stopped`, publish `Lifecycle: stopping`, then stay connected for the stop flush (500 ms) so clients read the farewell, then close with a linger of up to 500 ms. Requests that arrive during the flush also get `server_stopped`. All transports stop together, so a stop takes up to about 1 s in total.

**Client liveness view.** A client MUST report `Lifecycle: lost` (with itself as `source`) when it hears no heartbeat for 3 heartbeat periods, unless the server said `stopping`. It SHOULD then replace connections that a vanished peer can leave open without data (the HTTP event streams), without abandoning requests already in flight: a slow server may still answer them. When heartbeats resume, it MUST emit the server's lifecycle again. An `Instance` different from the last one seen means the server restarted: its sequence numbers and retained values start over.

**Server liveness view.** A server keeps a table of clients by `source`, marking a client alive when heard within 3 heartbeat periods. The table is internal and not published.

Application state (running, idle) is not part of the base protocol. Protocols declare it, typically as a retained `State` channel.

## 9. Timing

| Quantity | Default | Set by | Used for |
| --- | --- | --- | --- |
| Server timeout | 10 s | server | handler `timeout` |
| Client timeout | 10 s | client | local `timeout`; giving up before sending |
| Heartbeat period | 1 s | server, announced in `Lifecycle` | heartbeat re-send; `_Alive`; liveness |
| Liveness window | 3 heartbeat periods | fixed | client `lost`; server client table |
| Stop flush | 500 ms, then up to 500 ms linger | fixed | delivering `server_stopped` and `stopping` |

`timestamp` is the sender's UTC clock when the message was made. Liveness uses each endpoint's own clock (time since it last heard from the other side), so the protocol never compares two machines' clocks.

## 10. Transport bindings

A transport carries messages unchanged; the semantics above do not depend on it. ZeroMQ is REQUIRED for every implementation; HTTP is OPTIONAL.

### 10.1 ZeroMQ

| Socket pair | Port | Carries | Frames |
| --- | --- | --- | --- |
| client DEALER -> server ROUTER | `endpoints.zmq.rpc` | requests, notifications, `_Alive`; replies and errors back | one frame: the message JSON |
| server XPUB -> client SUB | `endpoints.zmq.events` | events | two frames: `name`, message JSON |

- Servers bind `tcp://*:<port>`; clients connect `tcp://<host>:<port>`.
- **Addresses.** `endpoints` are deployment defaults, not part of the protocol. An address without a port uses the spec's `endpoints`; if the spec declares none, the address is an error. Implementations MUST let every address be overridden. A normalized spec carries only the ports its author declared.
- A client needs only the rpc address: `Describe` returns the addresses the server bound (`bound`), and the client SHOULD take the events address from there.
- Clients MUST set `ZMQ_IMMEDIATE` (NetMQ `DelayAttachOnConnect`) so nothing is queued for an absent server.
- Servers MUST set `ZMQ_XPUB_VERBOSE` and re-send a retained channel's value when they see a subscription to it.
- ZeroMQ subscriptions match topic prefixes, so a receiver MUST check that the message `name` equals the channel it wants.
- Servers run with zero linger, and on stop close with a 500 ms linger after the flush (section 8).

### 10.2 HTTP

| Request | Body | Response |
| --- | --- | --- |
| `GET /describe` | none | the manifest |
| `POST /rpc/{operation}` | request payload | reply or error message |
| `GET /events/{channel}` | none | server-sent events: `id:` is `seq`, `data:` is the event message |
| `POST /events/{channel}` | notification payload | 202 |

The header fields travel as `x-sprig-id`, `x-sprig-source` and `x-sprig-seq`; the server sets `timestamp` on receipt. Error status codes: 404 `method_not_found`, 422 `invalid_params`, 409 declared error, 504 `timeout`, 503 `server_stopped`, 500 `internal_error` and `no_reply`. Stopping ends every event stream. The default port is `endpoints.http.port`.

## 11. Versioning and compatibility

Three versions are independent: the spec format (`sprig: 1`), each protocol's `version`, and the library packages. Library releases 0.x implement spec format 1; a new spec format comes with a new library minor (pre-1.0) or major version.

**On connect.** A client built from a spec MUST call `Describe` and refuse the server if its `protocol` differs or its major version differs. A client with no generated code MAY build its types from the manifest instead.

**Protocol versions.**

| Change | Bump |
| --- | --- |
| Add an operation, channel, type, declared error or optional field | minor |
| Loosen a constraint, add a description | patch |
| Remove or rename anything; change a type; add a required field; tighten a constraint; change a channel's direction | major |

The minor rules hold because receivers ignore undeclared fields (section 4), a client never calls an operation it does not know, and a server answers an unknown operation with `method_not_found`.

**Endpoints.** `endpoints` is not part of the contract: changing it needs no version bump, and `Describe` never compares it.

**Wire format.** The header (section 5) and the base protocol (section 8) belong to spec format 1. Changing either needs a new `sprig` value.

## 12. Recording format

A recording is a folder that carries its own spec, so it can be read without the code that wrote it.

```text
<root>/<folder>/      folder defaults to the protocol name
  protocol.yml        exact spec text the recording endpoint was built from
  session.json        {sprig, protocol, version, recorder, side, name, endpoints, runs: [{started, stopped}]}
  rpc.jsonl           requests, replies and errors, both directions
  <channel>.jsonl     one file per channel
```

Each line is `{"direction": "in" | "out", "message": <the message as on the wire>}`, from the recording endpoint's point of view.

- A recorder MUST refuse an existing folder unless asked to append; appending adds a run and MUST refuse a different spec.
- A server recorder MUST start with the current retained values, so the file opens with the state at that moment.
- `_Alive` is not recorded.
- Writers flush at least every 100 ms. A reader MUST skip a torn last line.
- A client recorder writes the exact spec when it has the generated code, else the server's normalized manifest.

## 13. Conformance

An implementation conforms when every item below holds without application code. The Python and Bonsai interop tests (`pytest -m interop`) check them against each other.

**Server**

1. Answers every received request exactly once (section 6), concurrently.
2. Validates requests and notifications; refuses with `invalid_params`.
3. Answers `Describe`, with `handled` per operation and `bound` addresses.
4. Applies `timeout`, `no_reply` and `server_stopped`.
5. Publishes `Lifecycle` started and stopping, and re-sends the heartbeat every period.
6. Numbers channel messages and delivers retained values to new subscribers.
7. Keeps the internal client table from `_Alive` and other traffic.

**Client**

1. Checks protocol and major version through `Describe` before use.
2. Presents replies and errors as values holding the original request; produces `timeout` locally.
3. Never queues for an absent server; never sends a request whose caller gave up.
4. Drops re-sent retained values (same `seq` and `timestamp`), counts gaps, and accepts a restarted server's new numbering.
5. Reports `lost` after 3 silent heartbeat periods and the server's lifecycle on recovery.
6. Sends `_Alive` every heartbeat period.

**Generator.** Builds the same types, defaults and constraints from one spec for every language. Generated code MUST embed the exact spec text, which recordings copy (section 12).

## 14. Security considerations

sprig assumes a trusted rig network. It has no authentication, authorization or encryption: any host that reaches the ports can call every operation, publish on client-to-server channels and read every event.

- Servers SHOULD bind only the interfaces they need, and rigs SHOULD keep the ports off untrusted networks.
- Schema validation bounds what handlers receive, but handlers MUST still treat payloads as untrusted input.
- `sprig.load` executes code generated from a spec, a manifest or a recording; load only from sources you trust.
