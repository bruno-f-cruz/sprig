"""JSON Schema in the shape bonsai.sgen expects.

Differences from pydantic's default generator:
- ``T | None`` becomes ``oneOf: [T, {type: null}]`` instead of ``anyOf``.
- Unions become a flat ``oneOf``.
- Non-string enums carry ``x-enumNames`` so C# members get names instead of numbers.
"""

from __future__ import annotations

import typing as t

from pydantic import BaseModel, PydanticInvalidForJsonSchema
from pydantic.json_schema import GenerateJsonSchema, JsonSchemaValue, models_json_schema
from pydantic_core import PydanticOmit, core_schema, to_jsonable_python

_ENUM_TYPES = {str: "string", int: "integer", float: "number", bool: "boolean"}


def pascal_case(name: str) -> str:
    """``frame_rate`` and ``FRAME_RATE`` -> ``FrameRate``."""
    return "".join(part[:1].upper() + part[1:].lower() for part in name.split("_") if part)


class SgenJsonSchema(GenerateJsonSchema):
    def nullable_schema(self, schema: core_schema.NullableSchema) -> JsonSchemaValue:
        inner = self.generate_inner(schema["schema"])
        null = {"type": "null"}
        return null if inner == null else self._one_of([inner, null])

    def union_schema(self, schema: core_schema.UnionSchema) -> JsonSchemaValue:
        generated: list[JsonSchemaValue] = []
        for choice in schema["choices"]:
            choice_schema = choice[0] if isinstance(choice, tuple) else choice
            try:
                generated.append(self.generate_inner(choice_schema))
            except PydanticOmit:
                continue
            except PydanticInvalidForJsonSchema as exc:
                self.emit_warning("skipped-choice", exc.message)
        return generated[0] if len(generated) == 1 else self._one_of(generated)

    def enum_schema(self, schema: core_schema.EnumSchema) -> JsonSchemaValue:
        result = super().enum_schema(schema)
        values = [to_jsonable_python(m.value) for m in schema["members"]]
        kinds = {type(v) for v in values}
        if len(kinds) == 1 and (kind := next(iter(kinds))) in _ENUM_TYPES:
            result["type"] = _ENUM_TYPES[kind]
        if result.get("type") != "string":
            result["x-enumNames"] = [pascal_case(m.name) for m in schema["members"]]
        return result

    @staticmethod
    def _one_of(schemas: list[JsonSchemaValue]) -> JsonSchemaValue:
        members: list[JsonSchemaValue] = []
        for s in schemas:
            for m in s["oneOf"] if set(s) == {"oneOf"} else [s]:
                if m not in members:
                    members.append(m)
        return members[0] if len(members) == 1 else {"oneOf": members}


def shared_defs(models: t.Sequence[type[BaseModel]]) -> dict[str, t.Any]:
    """One ``$defs`` for all models, so a type shared by two operations is one C# class."""
    _, top = models_json_schema(
        [(m, "serialization") for m in models],
        ref_template="#/$defs/{model}",
        schema_generator=SgenJsonSchema,
    )
    return top.get("$defs", {})
