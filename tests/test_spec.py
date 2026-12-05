"""The spec loader: checks (with file, line and key in the message) and normalization."""

from __future__ import annotations

import textwrap

import pytest
from conftest import ROOT, SPECS

from sprig import SpecError, load_spec
from sprig.spec import BASE_CHANNELS, BUILTIN_TYPES, Direction, pascal_case, snake_case

HEAD = "sprig: 1\nprotocol: Demo\nversion: 1.0.0\n"


def spec(body: str = "") -> str:
    return HEAD + textwrap.dedent(body)


ERRORS = [
    ("protocol: demo_rig\n", "protocol: 'demo_rig' must be PascalCase, with acronyms written as words"),
    ("protocol: HTTPRig\n", "protocol: 'HTTPRig' must be PascalCase"),
    ("version: one\n", "version: 'one' is not a semantic version"),
    ("sprig: 7\n", "spec format 7 is not supported"),
    (
        "operations:\n  start_task: {request: Empty, reply: Empty}\n",
        "demo.yml:5: operations.start_task: 'start_task' must be PascalCase, "
        + "with acronyms written as words (HttpPort, not HTTPPort); try 'StartTask'",
    ),
    ("operations:\n  Describe: {request: Empty, reply: Empty}\n", "operations.Describe: 'Describe' is reserved"),
    (
        "channels:\n  Heartbeat: {payload: Empty}\n",
        "channels.Heartbeat: 'Heartbeat' is reserved: every protocol carries it",
    ),
    ("operations:\n  Go: {request: Nope, reply: Empty}\n", "operations.Go.request: no type 'Nope'"),
    (
        "operations:\n  Go: {request: Empty, reply: Empty, errors: [Missing]}\n",
        "operations.Go.errors.0: no type 'Missing'",
    ),
    (
        "operations:\n  Go: {request: Empty, reply: Empty}\nchannels:\n  Go: {payload: Empty}\n",
        "'Go' is both an operation and a channel",
    ),
    ("types:\n  bad_name: {}\n", "types.bad_name: type names are PascalCase"),
    (
        "types:\n  Empty: {properties: {X: {type: number}}}\n",
        "types.Empty: 'Empty' is built in and cannot be redefined",
    ),
    (
        "types:\n  A:\n    properties:\n      X: {type: number, multipleOf: 2}\n",
        "types.A.properties.X.multipleOf: 'multipleOf' is not supported",
    ),
    (
        "types:\n  A:\n    properties:\n      X: {type: number, default: 500, maximum: 100}\n",
        "default 500 does not match its schema",
    ),
    ("types:\n  A:\n    properties:\n      X: {properties: {Y: {type: number}}}\n", "inline objects are not supported"),
    ("types:\n  A:\n    properties:\n      X: {$ref: Nope}\n", "types.A.properties.X.$ref: no type 'Nope'"),
    ("types:\n  A:\n    properties:\n      X: {type: string, format: uuid}\n", "format 'uuid' is not supported"),
    ("types:\n  A:\n    properties:\n      Class: {type: string}\n", "'Class' becomes the Python keyword 'class'"),
    ("types:\n  A:\n    properties:\n      frame_rate: {type: number}\n", "try 'FrameRate'"),
    ("types:\n  A:\n    properties: {X: {type: number}}\n    required: [Y]\n", "'Y' is required but not a property"),
    (
        "types:\n  Mode: {enum: [a, b]}\noperations:\n  Go: {request: Mode, reply: Empty}\n",
        "'Mode' must be an object type",
    ),
    ("endpoints:\n  zmq: {rpc: 5555, events: 5555}\n", "endpoints.zmq: rpc and events need different ports"),
    ("endpoints:\n  zmq: {rpc: 70000}\n", "port 70000 is outside 1-65535"),
    (
        "channels:\n  Frames: {payload: Empty, description: rate, about 2 Hz}\n",
        "unknown key 'about 2 Hz' (in {...} flow style",
    ),
    ("operations: [a, b]\n", "operations"),
]


@pytest.mark.parametrize(("body", "message"), ERRORS, ids=[m[:40] for _, m in ERRORS])
def test_errors_name_the_problem(body: str, message: str) -> None:
    text = spec(body) if not body.startswith(("protocol:", "version:", "sprig:")) else _replace_head(body)
    with pytest.raises(SpecError) as info:
        load_spec(text, name="demo.yml")
    assert message in str(info.value)
    assert str(info.value).startswith("demo.yml")


def _replace_head(line: str) -> str:
    key = line.split(":")[0]
    return "\n".join(line.rstrip() if l.startswith(key) else l for l in HEAD.splitlines()) + "\n"


def test_not_yaml() -> None:
    with pytest.raises(SpecError, match="not valid YAML"):
        load_spec("protocol: [unclosed\n", name="x.yml")


def test_normalization() -> None:
    s = load_spec(
        spec(
            """
            operations:
              Go: {request: Thing, reply: Empty}
            types:
              Thing:
                properties:
                  Mode: {$ref: Mode}
              Mode: {enum: [a, b]}
              Bare: {}
            """
        )
    )
    assert s.types["Thing"]["type"] == "object"
    assert s.types["Thing"]["properties"]["Mode"] == {"$ref": "#/$defs/Mode"}
    assert s.types["Mode"]["type"] == "string"
    assert s.types["Bare"] == {"type": "object", "properties": {}}
    assert set(BUILTIN_TYPES) <= set(s.types)
    assert list(s.channels)[:2] == list(BASE_CHANNELS)
    assert s.channels["Heartbeat"].retain_last
    assert s.endpoints.zmq.rpc is None and s.endpoints.http.port is None  # undeclared ports stay out of the spec
    assert s.endpoints.zmq_rpc == 5555 and s.endpoints.zmq_events == 5556 and s.endpoints.http_port == 8080
    assert s.class_name == "DemoProtocol"
    assert set(s.user_types) == {"Thing", "Mode", "Bare"}


def test_normalized_spec_loads_back_unchanged() -> None:
    for path in [
        ROOT / "examples" / "fip" / "protocol.yml",
        ROOT / "examples" / "behavior" / "protocol.yml",
        SPECS / "kitchen_sink.yml",
    ]:
        first = load_spec(path)
        again = load_spec(first.manifest())
        assert again.manifest() == first.manifest()
        assert again.digest() == first.digest()
        assert load_spec(first.to_yaml()).manifest() == first.manifest()


def test_runtime_fields_do_not_change_the_digest() -> None:
    s = load_spec(ROOT / "examples" / "fip" / "protocol.yml")
    served = s.model_copy(deep=True)
    served.operations["Start"].handled = True
    served.bound["zmq.rpc"] = "tcp://*:1"
    assert served.digest() == s.digest()


def test_manifest_from_another_version_keeps_our_base_types() -> None:
    s = load_spec(ROOT / "examples" / "fip" / "protocol.yml").manifest()
    s["types"]["Empty"] = {"type": "object", "title": "Empty", "properties": {}}  # an older server's Empty
    assert load_spec(s).types["Empty"] == BUILTIN_TYPES["Empty"]


def test_directions_and_defaults_of_examples() -> None:
    fip = load_spec(ROOT / "examples" / "fip" / "protocol.yml")
    assert fip.endpoints.zmq_rpc == 6555
    assert fip.channels["LedPower"].direction is Direction.CLIENT_TO_SERVER
    assert fip.operations["Start"].errors == ["AlreadyRunning"]


@pytest.mark.parametrize("name", ["FrameRateHz", "Led2Power", "X", "SessionId", "Fps"])
def test_names_convert_to_snake_case_and_back(name: str) -> None:
    assert pascal_case(snake_case(name)) == name
