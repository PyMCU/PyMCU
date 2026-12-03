"""A refusal raised in a run whose width seeds grew is swallowed and the run repeated.

The widened run is the one that decides, so a refusal that is real must come back from it
unchanged: the same single diagnostic, at the same line, that the program prints when no slot
needs widening. `f` below widens `e` (uint8 to int16) before `g` is lowered and refused, so the
first run raises with a seed already filed. Both front ends.
"""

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

# The two programs differ in one character-for-character line, so the refusal's line agrees.
TEMPLATE = (
    "def f(d: uint8) -> int:\n"
    "    e = d\n"
    "    {widen}\n"
    "    return e\n"
    "\n"
    "def g(d: uint8) -> int:\n"
    "    return eval(\"1\")\n"
    "\n"
    "r: int = f(7)\n"
    "s: int = g(7)\n"
)


def _compile(tmp_path: Path, widen: str, py_parser: bool):
    src = tmp_path / "main.py"
    src.write_text(TEMPLATE.format(widen=widen))
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
        env["PYMCU_PY_PARSER_SCRIPT"] = str(TRANSLATOR)
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(src), "--target", "atmega328p", "--emit-ir", os.devnull,
         "-o", os.devnull, "-v", "-I", str(STDLIB), "-I", str(tmp_path)],
        capture_output=True, text=True, env=env,
    )
    return proc.returncode, proc.stdout + proc.stderr


def _diagnostic(out: str) -> str:
    return "\n".join(
        line for line in out.splitlines() if "error:" in line or re.match(r"^\s*\d+ \|", line)
    )


@pytest.mark.parametrize("py_parser", [False, True], ids=["hand", "python"])
def test_the_refusal_is_the_one_a_single_run_prints(tmp_path, py_parser):
    code_wide, out_wide = _compile(tmp_path, "e = d - 1", py_parser)
    code_plain, out_plain = _compile(tmp_path, "e = d", py_parser)

    assert "compiling again with it wider" in out_wide, "the program did rerun"
    assert "compiling again" not in out_plain
    assert code_wide == code_plain != 0
    assert out_wide.count("error:") == 1
    assert _diagnostic(out_wide) == _diagnostic(out_plain)
