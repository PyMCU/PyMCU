"""`x in xs` for an annotated array local to a def reads the slots the program wrote.

The array of a def is one variable per element (nothing indexes it at run time). After a store,
an augmented store or a swap, membership was refused ("requires a list, tuple, set or dict
literal") once the written list stopped being a compile-time sequence; it now compares the slots,
as the module-level and unannotated forms do (emulator vs CPython: scratchpad/val13/new/in_*).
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


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("elem", ["uint8", "int8", "int16", "uint16", "uint32"])
@pytest.mark.parametrize("write", ["xs[0] = 9", "xs[1] += 5", "xs[0], xs[3] = xs[3], xs[0]"])
def test_membership_after_a_write_compares_the_slots(tmp_path, py_parser, elem, write):
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8, int8, int16, uint16, uint32\n"
        "from pymcu.hal.console import print\n"
        f"def main():\n    xs: {elem}[4] = [1, 2, 3, 4]\n    {write}\n    print(4 in xs, 9 in xs)\nmain()\n")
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
    body = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    slots = {i[k]["name"] for i in body if i["$t"] == "binary" for k in ("src1", "src2")
             if i[k].get("name", "").startswith("main.xs__")}
    assert slots == {"main.xs__0", "main.xs__1", "main.xs__2", "main.xs__3"}
