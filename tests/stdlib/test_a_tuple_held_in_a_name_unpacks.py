"""`a, b = t` where `t` holds a tuple of known length unpacks like `a, b = t[0], t[1]`.

`t = f()` (a tuple return), `t = (g, g + 1)` (run-time elements) and a fixed array were all
refused by the unpack ("RHS must be a tuple literal ..."), though `t[0]` read them fine. The
compiled `main` of the unpack form equals that of the explicit-index form, which is what CPython
means, on both front ends.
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

HEAD = ("from pymcu.types import uint8, ptr\n"
        "P: ptr[uint8] = ptr(0x25)\nQ: ptr[uint8] = ptr(0x28)\nR: ptr[uint8] = ptr(0x29)\n")
TAIL = "    P.value = a\n    Q.value = b\nmain()\n"

SHAPES = {
    "call-result": "def f(p: uint8):\n    if p > 3:\n        return p, p + 1\n    return p + 10, p\n"
                   "def main():\n    t = f(R.value)\n",
    "runtime-tuple": "def main():\n    g = R.value\n    t = (g, g + 1)\n",
    "fixed-array": "def main():\n    t: uint8[2] = [R.value, 7]\n",
}


def main_body(tmp_path: Path, src: str, py_parser: bool, tag: str):
    d = tmp_path / tag
    d.mkdir()
    (d / "main.py").write_text(src)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(d / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(d), "-I", str(STDLIB), "--emit-ir", str(d / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    ir = json.loads((d / "o.mir").read_text())
    return [{k: v for k, v in i.items() if k not in ("line", "text")}
            for f in ir["functions"] if f["name"] == "main" for i in f["body"] if i["$t"] != "dbg"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("shape", SHAPES)
def test_a_tuple_held_in_a_name_unpacks(tmp_path, py_parser, shape):
    by_name = main_body(tmp_path, HEAD + SHAPES[shape] + "    a, b = t\n" + TAIL, py_parser, "name")
    by_index = main_body(tmp_path, HEAD + SHAPES[shape] + "    a, b = t[0], t[1]\n" + TAIL, py_parser, "index")

    assert by_name == by_index
    assert [i for i in by_name if i["$t"] == "copy"]
