---
type: Component
title: Code generation
description: The two pipelines from one Spec - static (sprig generate, sprig.toml, --check) and runtime (sprig.load) - the shared Jinja templates and type mapping, and what each target writes.
resource: src/sprig/codegen/
tags: [codegen, jinja, cli, sgen]
timestamp: 2026-12-19T00:00:00Z
---

Every target reads one checked `Spec` ([spec](../concepts/spec.md)).

| Piece | File | Used by |
|---|---|---|
| loader, checks, normalization | `src/sprig/spec.py` | everything |
| Spec -> Python enums/models (dependency order, annotations, `Field` constraints, enum defaults) | `codegen/python.py` | Python template |
| Jinja environment, filters, C# context | `codegen/render.py` | both templates |
| templates | `codegen/templates/python/protocol.py.j2`, `codegen/templates/bonsai/operators.cs.j2` | static, runtime, C# |
| CLI | `codegen/cli.py` (`sprig` entry point) | users, CI |
| runtime loader | `src/sprig/loader.py` | `sprig.load`, `client.module`, recordings |

## Static: `sprig generate`

`sprig.toml` lists specs and targets (`spec`, `python`, `bonsai` folder, `namespace`). `sprig generate` writes them; `--check` writes nothing and exits 1 with a diff when any file is stale. `sprig check SPEC...` validates; `sprig manifest SPEC` prints the normalized form. `sprig.generate(config, *, check=False)` is the same generate step as a public function (defined in `sprig/__init__.py`, imports `codegen.cli` lazily; returns the exit status, raises `SpecError` for a bad spec); the CLI calls `cli.generate` too.

- Python: one module with `SPEC` (the exact text), enums, models and `<P>Protocol(BaseProtocol, spec=SPEC)`. Base types are imported from `sprig`. The file starts with `# ruff: noqa` and `# fmt: off`, so ruff neither lints nor reformats it under any project config.
- Bonsai: `<P>Protocol.Operators.Generated.cs` (C# 5: protocol table with `ManifestJson` and `SpecYaml`, call classes with declared errors, endpoint classes and `Create` sources with spec ports, `Subscribe`, `Request`, `Publish`) and `<P>Protocol.Types.Generated.cs` from bonsai.sgen 0.9.0 on the spec's own types.

## bonsai.sgen

Needed only for Bonsai targets, which need the .NET 8 SDK; Python targets need nothing but `sprig`. `sprig generate` installs the pinned 0.9.0 with `dotnet tool install --tool-path` into a private folder, `<cache>/bonsai.sgen/0.9.0` (`$SPRIG_CACHE_DIR`, else `%LOCALAPPDATA%\sprig` on Windows, else `${XDG_CACHE_HOME:-~/.cache}/sprig`), on first use and always uses that install; the repository's tool manifest and any global install are never consulted. The install goes to a temporary folder and is renamed into place, so concurrent runs are safe. dotnet missing or the install failed: a warning with the reason, the Bonsai files are skipped and the Python files are still written; with `--check`, an error and exit 1.

## Runtime: `sprig.load(source)`

Renders the same Python template and executes it into `sprig.loaded.<protocol>_<digest>` (registered in `sys.modules`, cached by digest). Sources: a path, YAML text, a manifest mapping, or a `Spec`. Spec checks restrict names to identifiers and free text is rendered as data, so specs cannot inject code.

# Examples
```toml
[[protocol]]
spec = "examples/fip/protocol.yml"
python = "examples/fip/fip.py"
bonsai = "examples/bonsai/Extensions"
namespace = "Examples.Fip"
```
