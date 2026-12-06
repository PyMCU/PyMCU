"""A user function called `b` does not turn a local or parameter `b` into a function.

`w(b)` with `b` a local of the caller followed the alias to `g.b`, stripped the frame and found the
user's `def b()`, so the store inside the callee became a callable binding and vanished. The stdlib's
uart_write_str has a parameter `b`, so any program defining a function `b` printed nothing.
"""

import json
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
UDR0 = 0xC6


def ir_of(tmp_path: Path, source: str, py_parser: bool) -> str:
    (tmp_path / "main.py").write_text(source)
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
    return json.dumps(json.loads((tmp_path / "o.mir").read_text()))


HEAD = ("from pymcu.types import uint8, inline\nfrom pymcu.chips.atmega328p import GPIOR0\n"
        "@inline\ndef w(v: uint8):\n    GPIOR0.value = v\ndef b():\n    pass\n")


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("body", [
    pytest.param("def g(s: uint8):\n    b: uint8 = s + 3\n    w(b)\ng(5)\n", id="local"),
    pytest.param("def g(b: uint8):\n    w(b)\ng(5)\n", id="parameter"),
])
def test_a_local_named_like_a_function_still_stores(tmp_path, py_parser, body):
    assert '"address": 62' in ir_of(tmp_path, HEAD + body, py_parser)   # GPIOR0 = 0x3E


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_print_still_writes_the_uart_when_the_program_defines_b(tmp_path, py_parser):
    ir = ir_of(tmp_path, 'from pymcu.hal.console import print\ndef b():\n    pass\nprint("x")\n', py_parser)
    assert f'"address": {UDR0}' in ir
