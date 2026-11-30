"""Generate every artifact from the pydantic protocol classes.

Manifests and schemas go to generated/<protocol>/; C# goes to the Bonsai example's Extensions folder.
"""

from pathlib import Path

from comrx.codegen import generate
from examples.behavior_protocol import BehaviorProtocol
from examples.fip_protocol import FipProtocol

ROOT = Path(__file__).resolve().parents[1]
EXTENSIONS = ROOT / "examples" / "bonsai" / "Extensions"

for protocol, folder, namespace in [
    (FipProtocol, "fip", "Examples.Fip"),
    (BehaviorProtocol, "behavior", "Examples.DynamicForaging"),
]:
    paths = generate(protocol, ROOT / "generated" / folder, namespace, cs_dir=EXTENSIONS)
    for kind, path in paths.items():
        lines = path.read_text(encoding="utf-8").count("\n")
        print(f"{protocol.__name__:<17} {kind:<10} {path.relative_to(ROOT).as_posix():<64} {lines:>5} lines")
