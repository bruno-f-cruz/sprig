"""The protocol spec: ``protocol.yml`` is where a protocol is written; everything else is generated from it.

``load_spec`` reads a spec (authoring YAML, or the normalized manifest a server returns from ``describe``),
checks it, and returns a ``Spec``. Normalizing fills defaults, implies ``type: object``, expands the
``$ref: Name`` shorthand to ``#/$defs/Name``, and adds what every protocol carries (the ``Heartbeat`` and
``Lifecycle`` channels, ``Empty`` and the base types). A normalized spec loads back unchanged.
"""

from __future__ import annotations

import copy
import enum
import hashlib
import json
import keyword
import re
import typing as t
from pathlib import Path

import jsonschema
import yaml
from pydantic import BaseModel, ConfigDict, Field, PrivateAttr, ValidationError, field_validator

SPEC_FORMAT = 1
DESCRIBE, HEARTBEAT, LIFECYCLE = "Describe", "Heartbeat", "Lifecycle"
ALIVE = "_Alive"  # internal notification: client liveness; never declared, never recorded
RESERVED_NAMES = frozenset({DESCRIBE, HEARTBEAT, LIFECYCLE})

_PASCAL = re.compile(r"^[A-Z][A-Za-z0-9]*$")
_NAME = re.compile(r"^[A-Z][a-z0-9]*(?:[A-Z][a-z0-9]*)*$")  # no runs of capitals: converts to snake_case and back
_SEMVER = re.compile(r"^\d+\.\d+\.\d+([-+][0-9A-Za-z.-]+)?$")

# The JSON Schema subset generated code understands, per schema object.
_KEYWORDS = frozenset(
    {
        "type", "properties", "required", "items", "enum", "$ref", "oneOf", "format", "default", "description",
        "title", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "minLength", "maxLength", "pattern",
        "minItems", "maxItems", "additionalProperties", "x-enumNames", "contentEncoding",
    }
)  # fmt: skip
_TYPES = frozenset({"object", "string", "number", "integer", "boolean", "array", "null"})
_FORMATS = frozenset({"byte", "date-time"})


class Direction(enum.StrEnum):
    SERVER_TO_CLIENT = "server_to_client"
    CLIENT_TO_SERVER = "client_to_server"


class SpecError(ValueError):
    """A spec is invalid. The message names the file, line and key."""


# -- the model ---------------------------------------------------------------------------------------------------


DEFAULT_ZMQ_RPC = 5555
DEFAULT_ZMQ_EVENTS = 5556
DEFAULT_HTTP_PORT = 8080


class ZmqPorts(BaseModel):
    model_config = ConfigDict(extra="forbid")
    rpc: int | None = None
    events: int | None = None


class HttpPorts(BaseModel):
    model_config = ConfigDict(extra="forbid")
    port: int | None = None


class Endpoints(BaseModel):
    """Optional default ports: a deployment hint, not part of the protocol contract.

    An address given to a server or client always wins; then these; then the library defaults (5555, 5556, 8080).
    Only ports the spec declares are kept, so a normalized spec does not pretend to have chosen the library defaults.
    """

    model_config = ConfigDict(extra="forbid")
    zmq: ZmqPorts = Field(default_factory=ZmqPorts)
    http: HttpPorts = Field(default_factory=HttpPorts)

    @property
    def zmq_rpc(self) -> int:
        return self.zmq.rpc if self.zmq.rpc is not None else DEFAULT_ZMQ_RPC

    @property
    def zmq_events(self) -> int:
        return self.zmq.events if self.zmq.events is not None else DEFAULT_ZMQ_EVENTS

    @property
    def http_port(self) -> int:
        return self.http.port if self.http.port is not None else DEFAULT_HTTP_PORT


class OperationSpec(BaseModel):
    model_config = ConfigDict(extra="forbid")
    request: str
    reply: str
    errors: list[str] = Field(default_factory=list)
    description: str | None = None
    handled: bool | None = Field(default=None, description="Filled in by a running server")


class ChannelSpec(BaseModel):
    model_config = ConfigDict(extra="forbid")
    payload: str
    direction: Direction = Direction.SERVER_TO_CLIENT
    retain_last: bool = False
    description: str | None = None


class Spec(BaseModel):
    """A loaded, checked, normalized protocol spec."""

    model_config = ConfigDict(extra="forbid")
    sprig: int = SPEC_FORMAT
    protocol: str
    version: str
    description: str | None = None
    endpoints: Endpoints = Field(default_factory=Endpoints)
    operations: dict[str, OperationSpec] = Field(default_factory=dict)
    channels: dict[str, ChannelSpec] = Field(default_factory=dict)
    types: dict[str, dict[str, t.Any]] = Field(default_factory=dict)
    bound: dict[str, str] = Field(default_factory=dict, description="Addresses a running server bound")
    _source_text: str | None = PrivateAttr(default=None)

    @field_validator("types", mode="before")
    @classmethod
    def _types_may_be_empty(cls, value: t.Any) -> t.Any:
        return {} if value is None else value

    # -- derived ---------------------------------------------------------------------------------------------
    @property
    def class_name(self) -> str:
        """The generated protocol class: ``Fip`` -> ``FipProtocol``."""
        return self.protocol + "Protocol"

    @property
    def user_types(self) -> dict[str, dict[str, t.Any]]:
        """Types the spec declares (without ``Empty`` and the base types the runtimes ship)."""
        return {n: s for n, s in self.types.items() if n not in BUILTIN_TYPES}

    @property
    def major(self) -> int:
        return int(self.version.split(".")[0])

    def type_schema(self, name: str) -> dict[str, t.Any]:
        """A standalone JSON Schema for one type (for validating values)."""
        return {"$ref": f"#/$defs/{name}", "$defs": self.types}

    def manifest(self) -> dict[str, t.Any]:
        """The normalized form, as JSON-compatible data (what ``describe`` returns)."""
        return self.model_dump(mode="json", exclude_none=True)

    def to_yaml(self) -> str:
        return yaml.safe_dump(self.manifest(), sort_keys=False, width=110, allow_unicode=True)

    def digest(self) -> str:
        """Content hash of the normalized spec, ignoring runtime fields."""
        body = self.model_dump(mode="json", exclude_none=True, exclude={"bound"})
        for op in body["operations"].values():
            op.pop("handled", None)
        return hashlib.sha256(json.dumps(body, sort_keys=True).encode()).hexdigest()[:16]


# -- what every protocol carries -----------------------------------------------------------------------------

BUILTIN_TYPES: dict[str, dict[str, t.Any]] = {
    "Empty": {"type": "object", "description": "No parameters or no result.", "properties": {}},
    "HeartbeatCode": {
        "type": "integer",
        "enum": [0, 1, 2, 3],
        "x-enumNames": ["Ok", "Warning", "Error", "Critical"],
    },
    "Heartbeat": {
        "type": "object",
        "properties": {
            "Code": {"$ref": "#/$defs/HeartbeatCode", "default": 0},
            "Message": {"type": "string", "default": ""},
        },
    },
    "LifecycleState": {"type": "string", "enum": ["started", "stopping", "lost"]},
    "Lifecycle": {
        "type": "object",
        "properties": {
            "State": {"$ref": "#/$defs/LifecycleState"},
            "Instance": {
                "type": "string",
                "description": "Unique per server run; a new value means the server restarted",
            },
            "HeartbeatPeriodS": {
                "type": "number",
                "description": "How often the server sends a heartbeat; 0 for never",
            },
        },
        "required": ["State", "Instance", "HeartbeatPeriodS"],
    },
}

BASE_CHANNELS: dict[str, ChannelSpec] = {
    HEARTBEAT: ChannelSpec(
        payload="Heartbeat", retain_last=True, description="Health code and message, re-sent every heartbeat period"
    ),
    LIFECYCLE: ChannelSpec(
        payload="Lifecycle",
        retain_last=True,
        description="Server started or stopping; clients add 'lost' when heartbeats stop",
    ),
}


# -- names ---------------------------------------------------------------------------------------------------


def snake_case(name: str) -> str:
    """A spec name in a Python identifier's form: ``FrameRateHz`` -> ``frame_rate_hz``, ``Led2Power`` -> ``led2_power``."""
    return re.sub(r"(?<!^)(?=[A-Z])", "_", name).lower()


def pascal_case(name: str) -> str:
    """The inverse of ``snake_case``: ``frame_rate_hz`` -> ``FrameRateHz``."""
    return "".join(part[:1].upper() + part[1:] for part in name.split("_") if part)


def _name_problem(name: str) -> str | None:
    if _NAME.match(name) and not re.search(r"[A-Z]{2}", name):
        return None
    hint = f"; try '{pascal_case(name.lower())}'" if re.match(r"^[A-Za-z][A-Za-z0-9_]*$", name) else ""
    return f"'{name}' must be PascalCase, with acronyms written as words (HttpPort, not HTTPPort){hint}"


# -- loading -------------------------------------------------------------------------------------------------


class _Lines:
    """Maps key paths to line numbers in the YAML source, for error messages."""

    def __init__(self, source: str, text: str) -> None:
        self.source = source
        self._lines: dict[tuple[str | int, ...], int] = {}
        try:
            node = yaml.compose(text, Loader=yaml.SafeLoader)
        except yaml.YAMLError:
            node = None
        if node is not None:
            self._walk(node, ())

    def _walk(self, node: yaml.Node, path: tuple[str | int, ...]) -> None:
        self._lines[path] = node.start_mark.line + 1
        if isinstance(node, yaml.MappingNode):
            for key, value in node.value:
                self._lines[(*path, key.value)] = key.start_mark.line + 1
                self._walk(value, (*path, key.value))
        elif isinstance(node, yaml.SequenceNode):
            for i, value in enumerate(node.value):
                self._walk(value, (*path, i))

    def error(self, path: t.Sequence[str | int], message: str) -> SpecError:
        key = tuple(path)
        while key and key not in self._lines:
            key = key[:-1]
        line = self._lines.get(key)
        where = f"{self.source}:{line}" if line else self.source
        dotted = ".".join(str(p) for p in path)
        return SpecError(f"{where}: {dotted}: {message}" if dotted else f"{where}: {message}")


def load_spec(source: str | Path | t.Mapping[str, t.Any], *, name: str | None = None) -> Spec:
    """Load and check a spec from a path, YAML/JSON text, or already-parsed data (a manifest)."""
    text: str | None = None
    if isinstance(source, Path) or (
        isinstance(source, str) and "\n" not in source and source.endswith((".yml", ".yaml", ".json"))
    ):
        path = Path(source)
        text = path.read_text(encoding="utf-8")
        label = name or str(path)
        data = _parse(text, label)
    elif isinstance(source, str):
        text = source
        label = name or "<spec>"
        data = _parse(text, label)
    else:
        label = name or "<manifest>"
        data = copy.deepcopy(dict(source))
    lines = _Lines(label, text) if text is not None else _Lines(label, "")
    if text is None:
        # A manifest from a server: the base types are the runtimes' own; take ours whatever version sent them.
        for builtin in BUILTIN_TYPES:
            (data.get("types") or {}).pop(builtin, None)
    spec = _build(data, lines)
    _check(spec, lines)
    spec._source_text = text
    return spec


def spec_text(spec: Spec) -> str:
    """The text a spec was loaded from, or its normalized YAML when it came from data."""
    return spec._source_text or spec.to_yaml()


def _parse(text: str, label: str) -> dict[str, t.Any]:
    try:
        data = yaml.safe_load(text)
    except yaml.YAMLError as e:
        raise SpecError(f"{label}: not valid YAML: {e}") from None
    if not isinstance(data, dict):
        raise SpecError(f"{label}: a spec is a mapping with protocol, version, operations, channels and types")
    return data


def _build(data: dict[str, t.Any], lines: _Lines) -> Spec:
    data.pop("manifest_version", None)  # older manifests
    fmt = data.get("sprig", SPEC_FORMAT)
    if fmt != SPEC_FORMAT:
        raise lines.error(["sprig"], f"spec format {fmt} is not supported (this sprig reads {SPEC_FORMAT})")
    raw_types = data.get("types") or {}
    if not isinstance(raw_types, dict):
        raise lines.error(["types"], "must be a mapping of type names to JSON Schemas")
    for builtin, schema in BUILTIN_TYPES.items():
        given = raw_types.get(builtin)
        if given is not None and _normalize_schema(given) != schema:
            raise lines.error(["types", builtin], f"'{builtin}' is built in and cannot be redefined")
    data["types"] = {
        **{n: copy.deepcopy(s) for n, s in BUILTIN_TYPES.items()},
        **{n: _normalize_schema(s) for n, s in raw_types.items() if n not in BUILTIN_TYPES},
    }
    channels = data.get("channels") or {}
    if not isinstance(channels, dict):
        raise lines.error(["channels"], "must be a mapping of channel names to channels")
    for base, base_spec in BASE_CHANNELS.items():
        if base in channels and ChannelSpec.model_validate(channels[base]) != base_spec:
            raise lines.error(["channels", base], f"'{base}' is reserved: every protocol carries it")
    data["channels"] = {
        **{n: c.model_dump() for n, c in BASE_CHANNELS.items()},
        **{n: c for n, c in channels.items() if n not in BASE_CHANNELS},
    }
    data["operations"] = data.get("operations") or {}
    data.setdefault("endpoints", {})
    for key in ("zmq", "http"):
        if data["endpoints"].get(key) is None:
            data["endpoints"][key] = {}
    try:
        return Spec.model_validate(data)
    except ValidationError as e:
        err = e.errors()[0]
        loc = [str(p) for p in err["loc"]]
        message = err["msg"]
        if err["type"] == "extra_forbidden":
            message = f"unknown key '{loc[-1]}'" + (
                " (in {...} flow style, quote values that contain commas)" if " " in loc[-1] else ""
            )
        raise lines.error(loc, message) from None


def _normalize_schema(schema: t.Any) -> dict[str, t.Any]:
    """``{}`` and ``properties`` imply ``type: object``; ``$ref: Name`` becomes ``#/$defs/Name``."""
    if schema is None:
        schema = {}
    if not isinstance(schema, dict):
        return t.cast(dict[str, t.Any], schema)  # not a mapping: reported by _check
    out = {k: _normalize_value(k, v) for k, v in schema.items()}
    if "type" not in out and "$ref" not in out and "enum" not in out and "oneOf" not in out:
        out["type"] = "object"
    if out.get("type") == "object" and "properties" not in out and "additionalProperties" not in out:
        out["properties"] = {}
    if "enum" in out and "type" not in out:
        kinds = {type(v) for v in out["enum"]}
        out["type"] = "integer" if kinds == {int} else "number" if kinds <= {int, float} else "string"
    # order: type first, then the rest as written (stable, readable output)
    return {k: out[k] for k in sorted(out, key=lambda k: (k != "type", k != "$ref"))}


def _normalize_value(key: str, value: t.Any) -> t.Any:
    if key == "$ref" and isinstance(value, str) and not value.startswith("#"):
        return f"#/$defs/{value}"
    if key == "properties" and isinstance(value, dict):
        return {name: _normalize_inline(s) for name, s in value.items()}
    if key in ("items", "additionalProperties") and isinstance(value, dict):
        return _normalize_inline(value)
    if key == "oneOf" and isinstance(value, list):
        return [_normalize_inline(s) for s in value]
    return value


def _normalize_inline(schema: t.Any) -> t.Any:
    """Property, item and union schemas: only expand refs (an inline object is reported by _check)."""
    if not isinstance(schema, dict):
        return schema
    return {k: _normalize_value(k, v) for k, v in schema.items()}


# -- checks --------------------------------------------------------------------------------------------------


def _check(spec: Spec, lines: _Lines) -> None:
    if problem := _name_problem(spec.protocol):
        raise lines.error(["protocol"], problem)
    if not _SEMVER.match(spec.version):
        raise lines.error(["version"], f"'{spec.version}' is not a semantic version like 1.2.0")
    for key, port in (
        ("zmq.rpc", spec.endpoints.zmq.rpc),
        ("zmq.events", spec.endpoints.zmq.events),
        ("http.port", spec.endpoints.http.port),
    ):
        if port is not None and not 1 <= port <= 65535:
            raise lines.error(["endpoints", *key.split(".")], f"port {port} is outside 1-65535")
    if spec.endpoints.zmq_rpc == spec.endpoints.zmq_events:
        raise lines.error(["endpoints", "zmq"], "rpc and events need different ports")

    for name, s in spec.types.items():
        if not _PASCAL.match(name):
            raise lines.error(["types", name], f"type names are PascalCase, not '{name}'")
        _check_schema(spec, s, ["types", name], lines, top=True)

    seen: set[str] = set()
    for kind, members in (("operations", spec.operations), ("channels", spec.channels)):
        for name in members:
            if name in BASE_CHANNELS and kind == "channels":
                continue
            if problem := _name_problem(name):
                raise lines.error([kind, name], problem)
            if name in RESERVED_NAMES:
                raise lines.error([kind, name], f"'{name}' is reserved")
            if name in seen:
                raise lines.error([kind, name], f"'{name}' is both an operation and a channel")
            seen.add(name)
    for name, op in spec.operations.items():
        for field in ("request", "reply"):
            _check_type_ref(spec, getattr(op, field), ["operations", name, field], lines)
        for i, err in enumerate(op.errors):
            _check_type_ref(spec, err, ["operations", name, "errors", i], lines)
    for name, ch in spec.channels.items():
        _check_type_ref(spec, ch.payload, ["channels", name, "payload"], lines)


def _check_type_ref(spec: Spec, type_name: str, path: list[str | int], lines: _Lines) -> None:
    schema = spec.types.get(type_name)
    if schema is None:
        known = ", ".join(sorted(spec.user_types)) or "none"
        raise lines.error(path, f"no type '{type_name}' (types: {known})")
    if schema.get("type") != "object":
        raise lines.error(path, f"'{type_name}' must be an object type to be a payload")


def _check_schema(spec: Spec, schema: t.Any, path: list[str | int], lines: _Lines, top: bool = False) -> None:
    if not isinstance(schema, dict):
        raise lines.error(path, "a schema is a mapping")
    unknown = sorted(set(schema) - _KEYWORDS)
    if unknown:
        raise lines.error([*path, unknown[0]], f"'{unknown[0]}' is not supported in sprig schemas")
    kind = schema.get("type")
    kinds = kind if isinstance(kind, list) else [kind] if kind else []
    for k in kinds:
        if k not in _TYPES:
            raise lines.error([*path, "type"], f"unknown type '{k}'")
    if "$ref" in schema:
        ref = schema["$ref"]
        target = ref.removeprefix("#/$defs/")
        if not ref.startswith("#/$defs/") or target not in spec.types:
            raise lines.error([*path, "$ref"], f"no type '{target}'")
    if "format" in schema and schema["format"] not in _FORMATS:
        raise lines.error([*path, "format"], f"format '{schema['format']}' is not supported (byte, date-time)")
    if "properties" in schema:
        if not top:
            raise lines.error(path, "inline objects are not supported: declare the object under types and $ref it")
        for prop, sub in schema["properties"].items():
            if problem := _name_problem(prop):
                raise lines.error([*path, "properties", prop], problem)
            if keyword.iskeyword(snake_case(prop)):
                raise lines.error(
                    [*path, "properties", prop], f"'{prop}' becomes the Python keyword '{snake_case(prop)}'"
                )
            _check_schema(spec, sub, [*path, "properties", prop], lines)
        for req in schema.get("required", []):
            if req not in schema["properties"]:
                raise lines.error([*path, "required"], f"'{req}' is required but not a property")
    if "enum" in schema and not top:
        values = schema["enum"]
        if not all(isinstance(v, str) for v in values):
            raise lines.error([*path, "enum"], "inline enums must be strings; declare others under types")
    if isinstance(schema.get("items"), dict):
        _check_schema(spec, schema["items"], [*path, "items"], lines)
    if isinstance(schema.get("additionalProperties"), dict):
        _check_schema(spec, schema["additionalProperties"], [*path, "additionalProperties"], lines)
    for i, sub in enumerate(schema.get("oneOf", [])):
        _check_schema(spec, sub, [*path, "oneOf", i], lines)
    if "default" in schema:
        try:
            jsonschema.validate(
                schema["default"], {**{k: v for k, v in schema.items() if k != "default"}, "$defs": spec.types}
            )
        except jsonschema.ValidationError as e:
            raise lines.error(
                [*path, "default"], f"default {schema['default']!r} does not match its schema: {e.message}"
            ) from None
