"""`x = None` then `if x == n` (n a run-time value) decides the condition at compile time.

None equals nothing but None. The condition path folded only a constant on the other side and
otherwise compared the name's slot, which nothing writes: AVR answered right by luck and rp2040
did not. The lowered function must not mention the slot at all.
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

HEAD = "from pymcu.types import uint8\nfrom pymcu.chips.atmega328p import PORTB\n"


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("cond", [
    "if x == n:\n        PORTB.value = 1",
    "if x != n:\n        PORTB.value = 1",
    "if n == x:\n        PORTB.value = 1",
    "while x == n:\n        PORTB.value = 1",
    "PORTB.value = 1 if x == n else 2",
    "if n > 3 and x != n:\n        PORTB.value = 1",
    "if x == n or n == 9:\n        PORTB.value = 1",
])
def test_no_condition_reads_the_slot_of_a_name_bound_to_none(tmp_path, py_parser, cond):
    (tmp_path / "main.py").write_text(
        HEAD + "def f(n: uint8):\n    x = None\n    " + cond + "\nf(PORTB.value)\n")
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    body = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "f"][0]["body"]
    assert "f.x" not in json.dumps(body)
