"""Spec -> the data the Python template renders: enums, models (in dependency order), operations, channels.

The same output serves the static module (``sprig generate``) and the runtime one (``sprig.load``).
"""

from __future__ import annotations

import re
import typing as t
from dataclasses import dataclass, field

from ..spec import BASE_CHANNELS, BUILTIN_TYPES, Spec, snake_case

# Types the sprig runtime ships; generated modules import them instead of redefining them.
RUNTIME_TYPES = {
    "Empty": "sprig",
    "Heartbeat": "sprig",
    "HeartbeatCode": "sprig",
    "Lifecycle": "sprig",
    "LifecycleState": "sprig",
}

_CONSTRAINTS = {
    "minimum": "ge",
    "maximum": "le",
    "exclusiveMinimum": "gt",
    "exclusiveMaximum": "lt",
    "minLength": "min_length",
    "maxLength": "max_length",
    "minItems": "min_length",
    "maxItems": "max_length",
    "pattern": "pattern",
}


@dataclass
class EnumMember:
    name: str
    value: str  # Python literal


@dataclass
class EnumClass:
    name: str
    base: str  # enum.StrEnum | enum.IntEnum | enum.Enum
    members: list[EnumMember]
    description: str | None


@dataclass
class ModelField:
    name: str
    annotation: str
    default: str | None  # Python expression after "=", or None when required without Field()


@dataclass
class ModelClass:
    name: str
    description: str | None
    fields: list[ModelField] = field(default_factory=list)


@dataclass
class PythonModule:
    enums: list[EnumClass]
    models: list[ModelClass]
    imports: list[str]


def build(spec: Spec) -> PythonModule:
    types = spec.user_types
    enums: list[EnumClass] = []
    models: list[ModelClass] = []
    for name in _dependency_order(types):
        schema = types[name]
        if "enum" in schema:
            enums.append(_enum(name, schema))
        else:
            models.append(_model(name, schema, types))
    imports = sorted({n for n in _referenced(spec) if n in RUNTIME_TYPES})
    return PythonModule(enums=enums, models=models, imports=imports)


def _referenced(spec: Spec) -> set[str]:
    names: set[str] = set()
    for op in spec.operations.values():
        names.update([op.request, op.reply, *op.errors])
    for name, ch in spec.channels.items():
        if name not in BASE_CHANNELS:  # inherited from BaseProtocol
            names.add(ch.payload)
    for schema in spec.user_types.values():
        names.update(_refs(schema))
    return names


def _refs(schema: t.Any) -> set[str]:
    found: set[str] = set()
    if isinstance(schema, dict):
        ref = schema.get("$ref")
        if isinstance(ref, str):
            found.add(ref.removeprefix("#/$defs/"))
        for value in schema.values():
            found |= _refs(value)
    elif isinstance(schema, list):
        for value in schema:
            found |= _refs(value)
    return found


def _dependency_order(types: dict[str, dict[str, t.Any]]) -> list[str]:
    """Each type after the types it refers to (cycles keep declaration order; pydantic resolves them late)."""
    order: list[str] = []
    state: dict[str, int] = {}

    def visit(name: str) -> None:
        if state.get(name) == 2 or name not in types:
            return
        if state.get(name) == 1:
            return  # cycle
        state[name] = 1
        for dep in sorted(_refs(types[name])):
            visit(dep)
        state[name] = 2
        order.append(name)

    for name in types:
        visit(name)
    return order


def _member_name(value: t.Any) -> str:
    name = re.sub(r"\W+", "_", str(value)).strip("_").upper() or "VALUE"
    return f"V_{name}" if name[0].isdigit() else name


def _enum(name: str, schema: dict[str, t.Any]) -> EnumClass:
    values = schema["enum"]
    names = schema.get("x-enumNames")
    if all(isinstance(v, str) for v in values):
        base = "enum.StrEnum"
    elif all(isinstance(v, int) for v in values):
        base = "enum.IntEnum"
    else:
        base = "enum.Enum"
    members = [
        EnumMember(name=_member_name(names[i]) if names else _member_name(v), value=repr(v))
        for i, v in enumerate(values)
    ]
    return EnumClass(name=name, base=base, members=members, description=schema.get("description"))


def _model(name: str, schema: dict[str, t.Any], types: dict[str, dict[str, t.Any]]) -> ModelClass:
    model = ModelClass(name=name, description=schema.get("description"))
    required = set(schema.get("required", []))
    for prop, sub in schema.get("properties", {}).items():
        model.fields.append(_field(snake_case(prop), sub, prop in required, types))
    return model


def annotation(schema: dict[str, t.Any]) -> str:
    """The Python type of a property, item or union member schema."""
    if "$ref" in schema:
        return str(schema["$ref"]).removeprefix("#/$defs/")
    if "oneOf" in schema:
        return " | ".join(dict.fromkeys(_constrained(s) for s in schema["oneOf"]))
    kind = schema.get("type")
    if isinstance(kind, list):
        parts = [annotation({**schema, "type": k}) for k in kind if k != "null"]
        joined = " | ".join(dict.fromkeys(parts)) or "None"
        return f"{joined} | None" if "null" in kind else joined
    if kind == "string":
        if "enum" in schema:
            return "t.Literal[" + ", ".join(repr(v) for v in schema["enum"]) + "]"
        return {"byte": "Bytes", "date-time": "datetime"}.get(schema.get("format", ""), "str")
    if kind == "number":
        return "float"
    if kind == "integer":
        return "int"
    if kind == "boolean":
        return "bool"
    if kind == "null":
        return "None"
    if kind == "array":
        items = schema.get("items")
        return f"list[{_constrained(items)}]" if isinstance(items, dict) else "list[t.Any]"
    if kind == "object":
        extra = schema.get("additionalProperties")
        return f"dict[str, {_constrained(extra)}]" if isinstance(extra, dict) else "dict[str, t.Any]"
    return "t.Any"


def _constraint_args(schema: dict[str, t.Any]) -> list[str]:
    return [f"{arg}={schema[key]!r}" for key, arg in _CONSTRAINTS.items() if key in schema]


def _constrained(schema: dict[str, t.Any]) -> str:
    """An item or map value type, with its own constraints (``list[Annotated[float, Field(ge=0)]]``)."""
    args = _constraint_args(schema)
    inner = annotation(schema)
    return f"t.Annotated[{inner}, Field({', '.join(args)})]" if args else inner


def _default_expr(value: t.Any, schema: dict[str, t.Any], types: dict[str, dict[str, t.Any]]) -> str:
    ref = schema.get("$ref", "").removeprefix("#/$defs/")
    target = types.get(ref) or BUILTIN_TYPES.get(ref)
    if target is not None and "enum" in target:
        return f"{ref}({value!r})"  # a member, not the raw value
    return repr(value)


def _field(name: str, schema: dict[str, t.Any], required: bool, types: dict[str, dict[str, t.Any]]) -> ModelField:
    ann = annotation(schema)
    kwargs: list[str] = []
    has_default = "default" in schema
    if has_default:
        value = schema["default"]
        expr = _default_expr(value, schema, types)
        if isinstance(value, list | dict):
            kwargs.append(f"default_factory=lambda: {expr}")
        else:
            kwargs.append(f"default={expr}")
    elif not required:
        if "None" not in ann:
            ann = f"{ann} | None"
        kwargs.append("default=None")
    kwargs.extend(_constraint_args(schema))
    if schema.get("description"):
        kwargs.append(f"description={schema['description']!r}")
    if not kwargs:
        return ModelField(name=name, annotation=ann, default=None)
    only_default = len(kwargs) == 1 and kwargs[0].startswith("default=")
    return ModelField(
        name=name,
        annotation=ann,
        default=kwargs[0][len("default=") :] if only_default else f"Field({', '.join(kwargs)})",
    )
