"""`sum([v + 1 for v in xs])` and the other reductions take the bracketed comprehension they consume.

The call was refused ("sum() requires a list literal or fixed-size array") even for a list nothing
writes, while the generator-expression spelling compiled. Over a list the program writes into, the
generator form also compared the loop variable with itself in max()/min() (the first best was the
variable, overwritten by the next pass), so `max(v for v in xs)` answered the last element.
"""

import os
import subprocess
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
PYMCUC = REPO / "build" / "bin" / "pymcuc"
STDLIB = REPO / "lib" / "src"

pytestmark = pytest.mark.skipif(
    not PYMCUC.exists(), reason="compiler binary not built (run `just build`)")

FRONTENDS = [pytest.param(False, id="csharp"), pytest.param(True, id="python")]


def compile_ir(tmp_path: Path, source: str, py_parser: bool) -> str:
    (tmp_path / "main.py").write_text("from pymcu.hal.console import print\n" + source)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    return (tmp_path / "o.mir").read_text()


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("write", ["", "xs[0] = 9", "xs.reverse()", "xs[0], xs[3] = xs[3], xs[0]"])
@pytest.mark.parametrize("reduction", [
    "sum([v + 1 for v in xs])", "min([v for v in xs])", "max([v for v in xs])",
    "any([v > 8 for v in xs])", "all([v > 0 for v in xs])", "max(v for v in xs)",
])
def test_a_reduction_over_a_comprehension_compiles(tmp_path, py_parser, write, reduction):
    compile_ir(tmp_path, f"def f():\n    xs = [1, 2, 3, 4]\n    {write or 'pass'}\n    print({reduction})\nf()\n", py_parser)
