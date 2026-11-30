"""The spec loader: checks (with file, line and key in the message) and normalization."""

from __future__ import annotations

import textwrap

import pytest
from conftest import ROOT, SPECS

from comrx import SpecError, load_spec
from comrx.spec import BASE_CHANNELS, BUILTIN_TYPES, Direction

HEAD = "comrx: 1\nprotocol: demo\nversion: 1.0.0\n"


def spec(body: str = "") -> str:
    return HEAD + textwrap.dedent(body)


ERRORS = [
    ("protocol: Demo\n", "protocol: 'Demo' must be snake_case"),
    ("version: one\n", "version: 'one' is not a semantic version"),
    ("comrx: 7\n", "spec format 7 is not supported"),
    (
        "operations:\n  startTask: {request: Empty, reply: Empty}\n",
        "demo.yml:5: operations.startTask: 'startTask' must be snake_case",
    ),
    ("operations:\n  describe: {request: Empty, reply: Empty}\n", "operations.describe: 'describe' is reserved"),
    (
        "channels:\n  heartbeat: {payload: Empty}\n",
        "channels.heartbeat: 'heartbeat' is reserved: every protocol carries it",
    ),
    ("operations:\n  go: {request: Nope, reply: Empty}\n", "operations.go.request: no type 'Nope'"),
    (
        "operations:\n  go: {request: Empty, reply: Empty, errors: [Missing]}\n",
        "operations.go.errors.0: no type 'Missing'",
    ),
    (
        "operations:\n  go: {request: Empty, reply: Empty}\nchannels:\n  go: {payload: Empty}\n",
        "'go' is both an operation and a channel",
    ),
    ("types:\n  bad_name: {}\n", "types.bad_name: type names are PascalCase"),
    (
        "types:\n  Empty: {properties: {x: {type: number}}}\n",
        "types.Empty: 'Empty' is built in and cannot be redefined",
    ),
    (
        "types:\n  A:\n    properties:\n      x: {type: number, multipleOf: 2}\n",
        "types.A.properties.x.multipleOf: 'multipleOf' is not supported",
    ),
    (
        "types:\n  A:\n    properties:\n      x: {type: number, default: 500, maximum: 100}\n",
        "default 500 does not match its schema",
    ),
    ("types:\n  A:\n    properties:\n      x: {properties: {y: {type: number}}}\n", "inline objects are not supported"),
    ("types:\n  A:\n    properties:\n      x: {$ref: Nope}\n", "types.A.properties.x.$ref: no type 'Nope'"),
    ("types:\n  A:\n    properties:\n      x: {type: string, format: uuid}\n", "format 'uuid' is not supported"),
    ("types:\n  A:\n    properties:\n      class: {type: string}\n", "'class' is not a valid field name"),
    ("types:\n  A:\n    properties: {x: {type: number}}\n    required: [y]\n", "'y' is required but not a property"),
    (
        "types:\n  Mode: {enum: [a, b]}\noperations:\n  go: {request: Mode, reply: Empty}\n",
        "'Mode' must be an object type",
    ),
    ("endpoints:\n  zmq: {rpc: 5555, events: 5555}\n", "endpoints.zmq: rpc and events need different ports"),
    ("endpoints:\n  zmq: {rpc: 70000}\n", "port 70000 is outside 1-65535"),
    (
        "channels:\n  frames: {payload: Empty, description: rate, about 2 Hz}\n",
        "unknown key 'about 2 Hz' (in {...} flow style",
    ),
    ("operations: [a, b]\n", "operations"),
]


@pytest.mark.parametrize(("body", "message"), ERRORS, ids=[m[:40] for _, m in ERRORS])
def test_errors_name_the_problem(body: str, message: str) -> None:
    text = spec(body) if not body.startswith(("protocol:", "version:", "comrx:")) else _replace_head(body)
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
              go: {request: Thing, reply: Empty}
            types:
              Thing:
                properties:
                  mode: {$ref: Mode}
              Mode: {enum: [a, b]}
              Bare: {}
            """
        )
    )
    assert s.types["Thing"]["type"] == "object"
    assert s.types["Thing"]["properties"]["mode"] == {"$ref": "#/$defs/Mode"}
    assert s.types["Mode"]["type"] == "string"
    assert s.types["Bare"] == {"type": "object", "properties": {}}
    assert set(BUILTIN_TYPES) <= set(s.types)
    assert list(s.channels)[:2] == list(BASE_CHANNELS)
    assert s.channels["heartbeat"].retain_last
    assert s.endpoints.zmq.rpc == 5555 and s.endpoints.zmq.events == 5556 and s.endpoints.http.port == 8080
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
    served.operations["start"].handled = True
    served.bound["zmq.rpc"] = "tcp://*:1"
    assert served.digest() == s.digest()


def test_manifest_from_another_version_keeps_our_base_types() -> None:
    s = load_spec(ROOT / "examples" / "fip" / "protocol.yml").manifest()
    s["types"]["Empty"] = {"type": "object", "title": "Empty", "properties": {}}  # an older server's Empty
    assert load_spec(s).types["Empty"] == BUILTIN_TYPES["Empty"]


def test_directions_and_defaults_of_examples() -> None:
    fip = load_spec(ROOT / "examples" / "fip" / "protocol.yml")
    assert fip.endpoints.zmq.rpc == 6555
    assert fip.channels["led_power"].direction is Direction.CLIENT_TO_SERVER
    assert fip.operations["start"].errors == ["AlreadyRunning"]
