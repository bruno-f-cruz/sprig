"""Protocol classes, as generated from a spec.

A protocol is a class whose annotations are ``Rpc[Request, Reply]`` (request/reply)
or ``Channel[Payload]`` (pub/sub). The class is never instantiated; it is read once,
when it is defined, and checked. Generated classes pass ``spec=`` (the spec text they
were generated from); ``Protocol.spec()`` returns it loaded.
"""

from __future__ import annotations

import enum
import inspect
import re
import typing as t
from dataclasses import dataclass

from pydantic import BaseModel, ConfigDict, PlainSerializer

from .spec import Direction, Spec, load_spec, pascal_case

__all__ = ["Channel", "Direction", "Empty", "Model", "Protocol", "ProtocolError", "Rpc", "channel", "rpc"]

TRequest = t.TypeVar("TRequest", bound=BaseModel)
TReply = t.TypeVar("TReply", bound=BaseModel)
TPayload = t.TypeVar("TPayload", bound=BaseModel)

RESERVED_NAMES = frozenset({"describe"})
_NAME = re.compile(r"^[a-z][a-z0-9_]*$")


class ProtocolError(TypeError):
    """A protocol definition is invalid."""


@dataclass(frozen=True)
class Rpc(t.Generic[TRequest, TReply]):
    """A request/reply operation: ``start: Rpc[StartRequest, StartReply]``.

    On a protocol class, ``FipProtocol.start`` is the operation itself, typed by its annotation.
    ``name`` is the spec's (and the wire's) PascalCase name: ``Start``.
    """

    name: str
    request: type[TRequest]
    reply: type[TReply]
    errors: tuple[type[BaseModel], ...] = ()
    description: str | None = None


@dataclass(frozen=True)
class Channel(t.Generic[TPayload]):
    """A pub/sub channel: ``trial: Channel[TrialOutcome]``. ``FipProtocol.trial`` is the channel itself.

    ``name`` is the spec's (and the wire's) PascalCase name: ``Trial``.
    """

    name: str
    payload: type[TPayload]
    direction: Direction = Direction.SERVER_TO_CLIENT
    retain_last: bool = False
    description: str | None = None


class Model(BaseModel):
    """Base of every payload model. Python fields are snake_case; on the wire they carry the spec's PascalCase
    names (``frame_rate_hz`` <-> ``FrameRateHz``). Either name is accepted when building a model."""

    model_config = ConfigDict(
        alias_generator=pascal_case, validate_by_name=True, validate_by_alias=True, serialize_by_alias=True
    )


class Empty(Model):
    """No parameters or no result."""


@dataclass(frozen=True)
class _RpcOptions:
    errors: tuple[type[BaseModel], ...] = ()
    description: str | None = None


@dataclass(frozen=True)
class _ChannelOptions:
    direction: Direction = Direction.SERVER_TO_CLIENT
    retain_last: bool = False
    description: str | None = None


def rpc(*, errors: t.Sequence[type[BaseModel]] = (), description: str | None = None) -> t.Any:
    """Options for an ``Rpc`` field. ``errors`` lists the typed errors the operation may return."""
    return _RpcOptions(tuple(errors), description)


def channel(
    *,
    direction: Direction = Direction.SERVER_TO_CLIENT,
    retain_last: bool = False,
    description: str | None = None,
) -> t.Any:
    """Options for a ``Channel`` field. ``retain_last`` sends the latest value to new subscribers."""
    return _ChannelOptions(direction, retain_last, description)


class Protocol:
    """Base class for protocol declarations.

    Subclass with ``name=`` and ``version=`` keywords; subclasses inherit the
    operations and channels of their bases.
    """

    __protocol_name__: t.ClassVar[str | None] = None
    __protocol_version__: t.ClassVar[str | None] = None
    __protocol_spec__: t.ClassVar[Spec | None] = None
    __operations__: t.ClassVar[dict[str, Rpc[t.Any, t.Any]]] = {}
    __channels__: t.ClassVar[dict[str, Channel[t.Any]]] = {}

    def __init_subclass__(
        cls, *, name: str | None = None, version: str | None = None, spec: str | None = None, **kwargs: t.Any
    ) -> None:
        super().__init_subclass__(**kwargs)
        if spec is not None:
            loaded = load_spec(spec, name=f"{cls.__name__} spec")
            cls.__protocol_spec__ = loaded
            name, version = loaded.protocol, loaded.version
        operations = dict(cls.__operations__)
        channels = dict(cls.__channels__)
        hints = t.get_type_hints(cls)
        for field in inspect.get_annotations(cls):
            hint = hints[field]
            origin = t.get_origin(hint)
            if origin is t.ClassVar:
                continue
            default = cls.__dict__.get(field)
            _check_name(cls, field)
            wire = pascal_case(field)
            if wire in operations or wire in channels:
                raise ProtocolError(f"{cls.__name__}.{field}: already defined by a base protocol")
            member: Rpc[t.Any, t.Any] | Channel[t.Any]
            if origin is Rpc:
                request, reply = t.get_args(hint)
                ropts = default if isinstance(default, _RpcOptions) else _RpcOptions()
                for m in (request, reply, *ropts.errors):
                    _check_model(cls, field, m)
                member = operations[wire] = Rpc(wire, request, reply, ropts.errors, ropts.description)
            elif origin is Channel:
                (payload,) = t.get_args(hint)
                _check_model(cls, field, payload)
                copts = default if isinstance(default, _ChannelOptions) else _ChannelOptions()
                member = channels[wire] = Channel(wire, payload, copts.direction, copts.retain_last, copts.description)
            else:
                raise ProtocolError(
                    f"{cls.__name__}.{field}: annotation must be Rpc[Request, Reply] or Channel[Payload], got {hint!r}"
                )
            setattr(cls, field, member)
        cls.__operations__ = operations
        cls.__channels__ = channels
        if name is not None:
            cls.__protocol_name__ = name
        if version is not None:
            cls.__protocol_version__ = version
        _check_unique_type_names(cls)
        loaded_spec = cls.__protocol_spec__
        if spec is not None and loaded_spec is not None:
            declared = set(loaded_spec.operations) | set(loaded_spec.channels)
            defined = set(operations) | set(channels)
            if declared != defined:
                raise ProtocolError(f"{cls.__name__} does not match its spec: {sorted(declared ^ defined)}")

    @classmethod
    def spec(cls) -> Spec:
        """The spec this protocol was generated from."""
        if cls.__protocol_spec__ is None:
            raise ProtocolError(f"{cls.__name__} has no spec: protocols are generated from protocol.yml")
        return cls.__protocol_spec__

    @classmethod
    def models(cls) -> list[type[BaseModel]]:
        """Every model the protocol references directly, in declaration order."""
        seen: dict[type[BaseModel], None] = {}
        for op in cls.__operations__.values():
            for m in (op.request, op.reply, *op.errors):
                seen.setdefault(m)
        for ch in cls.__channels__.values():
            seen.setdefault(ch.payload)
        return list(seen)


def _check_name(cls: type, field: str) -> None:
    if not _NAME.match(field):
        raise ProtocolError(f"{cls.__name__}.{field}: names must be snake_case")
    if field in RESERVED_NAMES:
        raise ProtocolError(f"{cls.__name__}.{field}: '{field}' is reserved")


def _check_model(cls: type, field: str, model: t.Any) -> None:
    if not (isinstance(model, type) and issubclass(model, BaseModel)):
        raise ProtocolError(f"{cls.__name__}.{field}: {model!r} is not a pydantic model")


def _walk_models(model: type[BaseModel], found: dict[type[BaseModel], None]) -> None:
    if model in found:
        return
    found[model] = None
    for name, f in model.model_fields.items():
        if f.annotation is bytes and not any(isinstance(m, PlainSerializer) for m in f.metadata):
            raise ProtocolError(f"{model.__name__}.{name}: use sprig.Bytes for binary data (base64 on the wire)")
        _walk_annotation(f.annotation, found)


def _walk_annotation(annotation: t.Any, found: dict[type[BaseModel], None]) -> None:
    if isinstance(annotation, type) and issubclass(annotation, BaseModel):
        _walk_models(annotation, found)
    elif isinstance(annotation, type) and issubclass(annotation, enum.Enum):
        found[annotation] = None  # type: ignore[index]
    for arg in t.get_args(annotation):
        _walk_annotation(arg, found)


def _check_unique_type_names(cls: type[Protocol]) -> None:
    """Two different classes with one name would become ``module__Name`` in C#. Refuse instead."""
    found: dict[type[BaseModel], None] = {}
    for m in cls.models():
        _walk_models(m, found)
    by_name: dict[str, list[type]] = {}
    for m in found:
        by_name.setdefault(m.__name__, []).append(m)
    clashes = {n: ms for n, ms in by_name.items() if len(ms) > 1}
    if clashes:
        detail = "; ".join(
            f"{n}: " + ", ".join(f"{m.__module__}.{m.__qualname__}" for m in ms) for n, ms in clashes.items()
        )
        raise ProtocolError(f"{cls.__name__}: type names must be unique across the protocol ({detail})")
