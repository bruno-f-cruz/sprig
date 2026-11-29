"""Fill page_template.html with the real sources, generated files and transcripts."""

import datetime
import html
import re
from pathlib import Path

import pydantic

ROOT = Path(__file__).resolve().parents[1]
GEN = ROOT / "generated"
T = GEN / "transcripts"


def read(p: Path) -> str:
    return p.read_text(encoding="utf-8").rstrip() + "\n"


def code(p: Path) -> str:
    return html.escape(read(p))


def log(p: Path) -> str:
    out = []
    for raw in read(p).splitlines():
        line = html.escape(raw)
        m = re.match(r"^(\s*\d+\.\d\ds)(.*)$", line)
        ts, rest = (m.group(1), m.group(2)) if m else ("", line)
        cls = ""
        if "---" in rest[:6]:
            cls = "sec"
        elif re.search(r"Error|\[caught\]", rest) and "isinstance" not in rest:
            cls = "err"
        elif "[bonsai]" in rest:
            cls = "cs"
        elif "Build succeeded" in rest:
            cls = "ok"
        body = f'<span class="{cls}">{rest}</span>' if cls else rest
        out.append('<span class="ln">' + (f'<span class="ts">{ts}</span>' if ts else "") + f"{body}</span>")
    return "".join(out)


def between(text: str, start: str, end: str | None) -> str:
    i = text.index(start)
    j = text.index(end, i) if end else len(text)
    return text[i:j]


manifest = read(GEN / "fip" / "protocol.yml")
head, types = manifest.split("types:\n", 1)

ops = read(GEN / "fip" / "FipProtocol.Operators.Generated.cs")
rows = []
for m in re.finditer(
    r"WorkflowElementCategory\(ElementCategory\.(\w+)\)\]\n\s+public class (\w+) : (\w+)<(.+)>\n", ops
):
    category, name, base, element = m.groups()
    kind = "source" if base == "Source" else "sink"
    rows.append(
        f"<tr><td><code>{name}</code></td><td><span class='kind'>{kind}</span></td><td><code>{html.escape(element)}</code></td></tr>"
    )
ops_excerpt = between(ops, "    public class CreateFipProtocolServer", '    [Description("Stop acquisition')
ops_excerpt = re.sub(
    r'public const string Json = @".*?";',
    'public const string Json = @"{...manifest...}";',
    ops_excerpt,
    flags=re.DOTALL,
)
program = read(ROOT / "dotnet" / "FipServer" / "Program.cs")
program_excerpt = between(program, "// CreateFipProtocolServer", 'Console.WriteLine("ready");')

values = {
    "date": datetime.date.today().isoformat(),
    "pydantic": pydantic.VERSION,
    "src_fip": code(ROOT / "examples" / "fip_protocol.py"),
    "src_beh": code(ROOT / "examples" / "behavior_protocol.py"),
    "src_base": code(ROOT / "src" / "aind_rpc" / "base.py"),
    "t_build": log(T / "build.txt"),
    "manifest_head": html.escape(head.rstrip() + "\ntypes: ..."),
    "manifest_types": html.escape("types:\n" + types),
    "manifest_types_lines": str(types.count("\n")),
    "t_checks": log(T / "demo_checks.txt"),
    "operator_rows": "".join(rows),
    "ops_excerpt": html.escape(ops_excerpt.rstrip()),
    "program_excerpt": html.escape(program_excerpt.rstrip()),
    "t_dotnet": log(T / "dotnet_build.txt"),
    "src_demo_cs": code(ROOT / "scripts" / "demo_csharp.py"),
    "t_cs": log(T / "demo_csharp.txt"),
    "src_bridge": code(ROOT / "scripts" / "demo_bridge.py"),
    "t_bridge": log(T / "demo_bridge.txt"),
    "src_demo_py": code(ROOT / "scripts" / "demo_python.py"),
    "t_py": log(T / "demo_python.txt"),
}

page = read(ROOT / "scripts" / "page_template.html")
for key, value in values.items():
    page = page.replace(f"<!--@{key}-->", value)
missing = re.findall(r"<!--@(\w+)-->", page)
assert not missing, missing
(GEN / "demo.html").write_text(page, encoding="utf-8")
print(f"wrote {GEN / 'demo.html'} ({len(page) // 1024} KB, {len(rows)} operators)")
