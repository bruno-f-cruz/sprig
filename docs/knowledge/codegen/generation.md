---
type: Component
title: Code generation
description: The two pipelines from one Spec - static (comrx generate, comrx.toml, --check) and runtime (comrx.load) - the shared Jinja templates and type mapping, and what each target writes.
resource: src/comrx/codegen/
tags: [codegen, jinja, cli, sgen]
timestamp: 2026-11-30T00:00:00Z
---

Every target reads one checked `Spec` ([spec](../concepts/spec.md)).

| Piece | File | Used by |
|---|---|---|
| loader, checks, normalization | `src/comrx/spec.py` | everything |
| Spec -> Python enums/models (dependency order, annotations, `Field` constraints, enum defaults) | `codegen/python.py` | Python template |
| Jinja environment, filters, C# context | `codegen/render.py` | both templates |
| templates | `codegen/templates/python/protocol.py.j2`, `codegen/templates/bonsai/operators.cs.j2` | static, runtime, C# |
| CLI | `codegen/cli.py` (`comrx` entry point) | users, CI |
| runtime loader | `src/comrx/loader.py` | `comrx.load`, `client.module`, recordings |

## Static: `comrx generate`

`comrx.toml` lists specs and targets (`spec`, `python`, `bonsai` folder, `namespace`). `comrx generate` writes them; `--check` writes nothing and exits 1 with a diff when any file is stale. `comrx check SPEC...` validates; `comrx manifest SPEC` prints the normalized form.

- Python: one module with `SPEC` (the exact text), enums, models and `<P>Protocol(BaseProtocol, spec=SPEC)`. Base types are imported from `comrx`.
- Bonsai: `<P>Protocol.Operators.Generated.cs` (C# 5: protocol table with `ManifestJson` and `SpecYaml`, call classes with declared errors, endpoint classes and `Create` sources with spec ports, `Parse`, `Request`, `Publish`) and `<P>Protocol.Types.Generated.cs` from bonsai.sgen 0.9.0 on the spec's own types.

## bonsai.sgen

Needed only for Bonsai targets; Python targets need nothing but `comrx`. `comrx generate` looks for it in the repository's tool manifest (`.config/dotnet-tools.json`, restored first), then as a global tool. Not found: a warning with the install steps, the Bonsai files are skipped and the Python files are still written; with `--check`, an error and exit 1. Another version than 0.9.0: a warning, since the C# may differ.

```sh
# .NET 8 SDK or newer, then per repository (pinned for everyone who clones it):
dotnet new tool-manifest
dotnet tool install bonsai.sgen --version 0.9.0
# or once per machine:
dotnet tool install --global bonsai.sgen --version 0.9.0
```

## Runtime: `comrx.load(source)`

Renders the same Python template and executes it into `comrx.loaded.<protocol>_<digest>` (registered in `sys.modules`, cached by digest). Sources: a path, YAML text, a manifest mapping, or a `Spec`. Spec checks restrict names to identifiers and free text is rendered as data, so specs cannot inject code.

# Examples
```toml
[[protocol]]
spec = "examples/fip/protocol.yml"
python = "examples/fip/fip.py"
bonsai = "examples/bonsai/Extensions"
namespace = "Examples.Fip"
```
