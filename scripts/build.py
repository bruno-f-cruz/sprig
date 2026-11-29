"""Generate every artifact from the pydantic protocol classes."""

from pathlib import Path

from aind_rpc.codegen import generate
from examples.behavior_protocol import BehaviorProtocol
from examples.fip_protocol import FipProtocol

ROOT = Path(__file__).resolve().parents[1] / "generated"

for protocol, folder, namespace in [
    (FipProtocol, "fip", "AindPhysiologyFip.Rpc"),
    (BehaviorProtocol, "behavior", "AindDynamicForaging.Rpc"),
]:
    paths = generate(protocol, ROOT / folder, namespace)
    for kind, path in paths.items():
        lines = path.read_text(encoding="utf-8").count("\n")
        print(f"{protocol.__name__:<17} {kind:<10} {path.relative_to(ROOT.parent).as_posix():<52} {lines:>5} lines")
