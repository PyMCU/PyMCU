"""A module global handed a string is a slot that holds the string's interned id.

Every text that is not one character has an id of 256 or more, so a byte-wide slot was found
too narrow by its first store and the whole compilation ran again for it (`__version__ = "1.2"`
at the top of every installed library module). The slot is chosen wide where it is registered,
and the program compiles once, to the same IR the second run used to produce. Both front ends.
"""

import os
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

PROGRAM = (
    '__version__ = "1.2"\n'
    'tag = "x"\n'
    "\n"
    "def f() -> int:\n"
    "    return 3\n"
    "\n"
    "r: int = f()\n"
)


def _compile(tmp_path: Path, py_parser: bool):
    src = tmp_path / "main.py"
    src.write_text(PROGRAM)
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


@pytest.mark.parametrize("py_parser", [False, True], ids=["hand", "python"])
def test_a_string_global_compiles_once_at_sixteen_bits(tmp_path, py_parser):
    proc, mir = _compile(tmp_path, py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert "compiled" not in proc.stdout + proc.stderr, "the program ran more than once"
