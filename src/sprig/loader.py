"""Runtime generation: build a protocol module in memory from a spec, a server's manifest or a recording.

The module is the static generator's output, rendered and executed, so runtime and static modules are
identical by construction. Modules are cached by the spec's content hash.
"""

from __future__ import annotations

import sys
import types
import typing as t
from pathlib import Path

from .spec import Spec, load_spec

_CACHE: dict[str, types.ModuleType] = {}


def load(source: str | Path | Spec | t.Mapping[str, t.Any]) -> types.ModuleType:
    """Return the generated module for a spec: a path, YAML text, a manifest mapping, or a ``Spec``.

    ``fip = sprig.load("protocol.yml")`` gives ``fip.FipProtocol``, ``fip.StartRequest``, ... and ``fip.SPEC``.
    """
    from .codegen.render import render_python  # deferred: jinja is only needed here and in the CLI

    spec = source if isinstance(source, Spec) else load_spec(source)
    key = f"{spec.protocol}_{spec.digest()}"
    module = _CACHE.get(key)
    if module is not None:
        return module
    code = render_python(spec, source=f"<sprig.load {spec.protocol} {spec.version}>")
    name = f"sprig.loaded.{key}"
    module = types.ModuleType(name)
    module.__file__ = f"<{name}>"
    sys.modules[name] = module  # pydantic resolves annotations through the module
    try:
        exec(compile(code, module.__file__, "exec"), module.__dict__)  # noqa: S102 - code rendered from a checked spec
    except BaseException:
        del sys.modules[name]
        raise
    _CACHE[key] = module
    return module
