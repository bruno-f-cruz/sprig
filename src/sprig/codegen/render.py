"""Render a spec to source code. One Jinja environment, one ``Spec``, every target."""

from __future__ import annotations

import json
import typing as t
from functools import cache

import jinja2

from ..spec import BASE_CHANNELS, BUILTIN_TYPES, Direction, Spec, snake_case, spec_text
from . import python

TEMPLATES = jinja2.PackageLoader("sprig.codegen", "templates")


def _pyrepr(value: t.Any) -> str:
    return repr(value)


def _pyblock(value: str) -> str:
    """A multi-line string as a readable raw triple-quoted literal when that is exact, else repr."""
    if '"""' not in value and "\\" not in value and not value.endswith('"') and "\r" not in value:
        return 'r"""' + value + '"""'
    return repr(value)


def _verbatim(value: str) -> str:
    """A C# verbatim string literal."""
    return '@"' + value.replace('"', '""') + '"'


def _docstring(value: str) -> str:
    return value.replace('"""', "'''").replace("\\", "\\\\").strip()


@cache
def environment() -> jinja2.Environment:
    env = jinja2.Environment(
        loader=TEMPLATES,
        undefined=jinja2.StrictUndefined,
        keep_trailing_newline=True,
        trim_blocks=False,
        lstrip_blocks=False,
        autoescape=False,  # source code, not HTML
    )
    env.filters["pyrepr"] = _pyrepr
    env.filters["pyblock"] = _pyblock
    env.filters["verbatim"] = _verbatim
    env.filters["docstring"] = _docstring
    return env


def _user_members(spec: Spec, kind: str) -> list[tuple[str, t.Any]]:
    members = spec.operations if kind == "operations" else spec.channels
    return [(snake_case(n), m) for n, m in members.items() if n not in BASE_CHANNELS]


def render_python(spec: Spec, source: str) -> str:
    """The Python module: models, enums and the protocol class."""
    text = (
        environment()
        .get_template("python/protocol.py.j2")
        .render(
            spec=spec,
            source=source,
            spec_text=spec_text(spec),
            module=python.build(spec),
            operations=_user_members(spec, "operations"),
            channels=_user_members(spec, "channels"),
        )
    )
    return _tidy(text)


def cs_type(spec: Spec, name: str) -> str:
    """C# name of a payload type: runtime types are shipped once in Sprig."""
    return f"global::Sprig.{name}" if name in BUILTIN_TYPES else name


def render_bonsai(spec: Spec, namespace: str, source: str) -> str:
    """The Bonsai operators, call classes, endpoint classes and protocol table (payload types come from sgen)."""
    operations = [
        {
            "name": name,
            "member": name,
            "request": cs_type(spec, op.request),
            "reply": cs_type(spec, op.reply),
            "errors": [cs_type(spec, e) for e in op.errors],
        }
        for name, op in spec.operations.items()
    ]
    channels = [
        {
            "name": name,
            "member": name,
            "payload": cs_type(spec, ch.payload),
            "server_to_client": "true" if ch.direction is Direction.SERVER_TO_CLIENT else "false",
            "retain_last": "true" if ch.retain_last else "false",
        }
        for name, ch in spec.channels.items()
    ]
    # sgen writes a class for each object type that has properties; enums and bare maps are not classes
    payload_types = [
        n for n, schema in spec.user_types.items() if schema.get("type") == "object" and "properties" in schema
    ]
    timeout = {"name": "Timeout", "doc": "How long a request may wait for its reply. Zero waits forever."}
    heartbeat = {
        "name": "HeartbeatPeriod",
        "doc": "How often the heartbeat status is re-sent. Clients report the server lost after 3 missed. Zero: never.",
    }
    sides = [
        {
            "name": "Server",
            "lower": "server",
            "base": "RpcServer",
            "server": True,
            "host": "*",
            "address": "Addresses",
            "address_doc": (
                "Where to listen: zmq://host[:port][?events=port] or http://host[:port], comma-separated for several."
                " * binds every interface. http on anything but localhost needs administrator rights or a netsh http urlacl."
            ),
            "timespans": [timeout, heartbeat],
            "doc": f"Serves {spec.protocol} {spec.version} on the given addresses. Emits the server once; keep it in a ResourceSubject.",
        },
        {
            "name": "Client",
            "lower": "client",
            "base": "RpcClient",
            "server": False,
            "host": "localhost",
            "address": "Address",
            "address_doc": "The server to connect to: zmq://host[:port] or http://host[:port].",
            "timespans": [timeout],
            "doc": f"Connects to a {spec.protocol} server at the given address. Emits the client once; keep it in a ResourceSubject.",
        },
    ]
    text = (
        environment()
        .get_template("bonsai/operators.cs.j2")
        .render(
            spec=spec,
            source=source,
            namespace=namespace,
            cls=spec.class_name,
            manifest_json=json.dumps(spec.manifest(), separators=(", ", ": ")),
            spec_text=spec_text(spec),
            operations=operations,
            channels=channels,
            sides=sides,
            payload_types=payload_types,
        )
    )
    return text.rstrip("\n") + "\n"  # no _tidy: SpecYaml must keep the spec's exact text


def sgen_schema(spec: Spec) -> dict[str, t.Any]:
    """The JSON Schema bonsai.sgen generates C# payload classes from: the spec's own types."""
    return {"$defs": spec.user_types}


def _tidy(text: str) -> str:
    """Collapse runs of blank lines left by template branches; end with one newline."""
    lines: list[str] = []
    blank = 0
    for line in text.splitlines():
        if line.strip():
            blank = 0
            lines.append(line.rstrip())
        else:
            blank += 1
            if blank <= 2:
                lines.append("")
    while lines and not lines[-1]:
        lines.pop()
    return "\n".join(lines) + "\n"
