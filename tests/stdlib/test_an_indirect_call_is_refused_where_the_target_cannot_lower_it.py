"""An indirect call is refused with a located message on a target that cannot lower it.

`def run(f: Callable): f()` called with two different functions emits an `icall`. The AVR and
RISC-V backends lower it; the others failed with "Backend codegen failed (exit code 1)" and no line.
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

PROGRAM = (
    "from pymcu.types import uint8, Callable\n"
    "n: uint8 = 0\n"
    "def h1():\n    global n\n    n = 1\n"
    "def h2():\n    global n\n    n = 2\n"
    "def run(f: Callable):\n    f()\n"
    "run(h1)\nrun(h2)\n"
)


def build(tmp_path: Path, target: str, py_parser: bool):
    (tmp_path / "main.py").write_text(PROGRAM)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", target, "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("target", ["rp2040", "pic16f877a"])
def test_a_target_without_indirect_calls_refuses_at_the_call(tmp_path, py_parser, target):
    proc = build(tmp_path, target, py_parser)
    out = proc.stdout + proc.stderr
    assert proc.returncode != 0
    assert "main.py:10:" in out and "indirect call" in out, out


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("target", ["atmega328p", "ch32v003"])
def test_avr_and_riscv_still_lower_it(tmp_path, py_parser, target):
    proc = build(tmp_path, target, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
