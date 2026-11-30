"""The manifest: the transport-independent description of a protocol.

It is itself a pydantic model, so the runtime client parses it with the same code
that wrote it.
"""

from __future__ import annotations

import typing as t

import yaml
from pydantic import BaseModel, Field

from .jsonschema import shared_defs
from .protocol import Direction, Protocol

MANIFEST_VERSION = 1


class OperationSpec(BaseModel):
    request: str
    reply: str
    errors: list[str] = Field(default_factory=list)
    description: str | None = None
    handled: bool | None = Field(default=None, description="Filled in by a running server")


class ChannelSpec(BaseModel):
    payload: str
    direction: Direction = Direction.SERVER_TO_CLIENT
    retain_last: bool = False
    description: str | None = None


class Manifest(BaseModel):
    manifest_version: t.Literal[1] = MANIFEST_VERSION
    protocol: str
    version: str
    operations: dict[str, OperationSpec]
    channels: dict[str, ChannelSpec]
    types: dict[str, t.Any] = Field(description="JSON Schema $defs shared by every operation and channel")
    endpoints: dict[str, str] = Field(default_factory=dict, description="Filled in by a running server")

    def type_schema(self, name: str) -> dict[str, t.Any]:
        return {"$ref": f"#/$defs/{name}", "$defs": self.types}

    def to_yaml(self) -> str:
        return yaml.safe_dump(self.model_dump(mode="json", exclude_none=True), sort_keys=False, width=100)


def build_manifest(protocol: type[Protocol]) -> Manifest:
    if not protocol.__protocol_name__ or not protocol.__protocol_version__:
        raise ValueError(f"{protocol.__name__} needs name= and version=")
    return Manifest(
        protocol=protocol.__protocol_name__,
        version=protocol.__protocol_version__,
        operations={
            op.name: OperationSpec(
                request=op.request.__name__,
                reply=op.reply.__name__,
                errors=[e.__name__ for e in op.errors],
                description=op.description,
            )
            for op in protocol.__operations__.values()
        },
        channels={
            ch.name: ChannelSpec(
                payload=ch.payload.__name__,
                direction=ch.direction,
                retain_last=ch.retain_last,
                description=ch.description,
            )
            for ch in protocol.__channels__.values()
        },
        types=shared_defs(protocol.models()),
    )
