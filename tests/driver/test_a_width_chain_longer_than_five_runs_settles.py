"""A chain of unannotated slots, each widened only through the one before it, settles.

`v0 = d - 1` makes v0 signed; `v1 = v0` only finds v1 too narrow once v0 is declared wide, which
is the next run; and so on. Eight links take nine runs. The loop used to stop at five and keep
the IR of the last one, so `v4 = v3` was emitted into a uint8 slot from an int16 one: a silent
truncation of a value the compiler had itself just found it could not hold. Both front ends.
"""

import json
import os
import re
import subprocess
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
PYMCUC = REPO / "build" / "bin" / "pymcuc"
STDLIB = REPO / "lib" / "src"
TRANSLATOR = REPO / "src" / "compiler" / "Frontend" / "PyParser" / "pymcu_translate.py"

pytestmark = pytest.mark.skipif(
    not PYMCUC.exists(), reason="compiler not built at build/bin/pymcuc"
)

LINKS = 8


def _program() -> str:
    names = [f"v{i}" for i in range(LINKS)]
    lines = ["def f(d: uint8) -> int:"]
    lines += [f"    {n} = d" for n in names]
    lines.append("    v0 = d - 1")
    lines += [f"    {names[i]} = {names[i - 1]}" for i in range(1, LINKS)]
    lines += [f"    return {names[-1]}", "", "r: int = f(7)", ""]
    return "\n".join(lines)


def _compile(tmp_path: Path, py_parser: bool):
    src = tmp_path / "main.py"
    src.write_text(_program())
    mir = tmp_path / "out.mir"
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
        env["PYMCU_PY_PARSER_SCRIPT"] = str(TRANSLATOR)
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(src), "--target", "atmega328p", "--emit-ir", str(mir),
         "-o", os.devnull, "-I", str(STDLIB), "-I", str(tmp_path)],
        capture_output=True, text=True, env=env,
    )
    return proc, mir


def _types_of_chain(mir: Path) -> dict:
    types: dict = {}

    def walk(node):
        if isinstance(node, dict):
            if node.get("$t") == "var" and re.fullmatch(r"f\.v\d", node.get("name", "")):
                types.setdefault(node["name"], set()).add(node["type"])
            for v in node.values():
                walk(v)
        elif isinstance(node, list):
            for v in node:
                walk(v)

    walk(json.loads(mir.read_text()))
    return types


@pytest.mark.parametrize("py_parser", [False, True], ids=["hand", "python"])
def test_a_chain_of_eight_links_is_declared_at_one_width(tmp_path, py_parser, unwrapped):
    proc, mir = _compile(tmp_path, py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert "compiled 9 times" in unwrapped(proc.stdout + proc.stderr), "the chain needs more than five runs"
    types = _types_of_chain(mir)
    assert types, "the chain's slots are in the IR"
    assert len({t for ts in types.values() for t in ts}) == 1, types
    assert 0 not in {t for ts in types.values() for t in ts}, "v4 was a uint8 holding an int16"
