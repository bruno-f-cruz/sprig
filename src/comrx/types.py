"""Field types with a fixed wire form."""

from __future__ import annotations

import base64
import typing as t

from pydantic import BeforeValidator, PlainSerializer, SerializationInfo, WithJsonSchema


def _to_bytes(value: t.Any) -> t.Any:
    if isinstance(value, str):
        return base64.b64decode(value, validate=True)
    if isinstance(value, bytearray | memoryview):
        return bytes(value)
    return value


def _from_bytes(value: bytes, info: SerializationInfo) -> t.Any:
    return base64.b64encode(value).decode("ascii") if info.mode_is_json() else value


Bytes = t.Annotated[
    bytes,
    BeforeValidator(_to_bytes),
    PlainSerializer(_from_bytes),
    WithJsonSchema({"type": "string", "format": "byte", "contentEncoding": "base64"}),
]
"""Binary data. ``bytes`` in Python, a base64 string on the wire, ``byte[]`` in C#."""
