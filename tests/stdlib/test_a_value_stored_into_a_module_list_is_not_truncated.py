"""A value stored into a module's list literal fits the array the store promotes it to.

`L = [1, 2, 3]` becomes real storage once something stores into it, and the element type has
to hold what is stored. A local bound to 70000 and stored (`v = 70000; L[0] = v`) used to get
an int16 element: the store truncated it in silence. Read off the element type the array
instructions carry, under both front ends.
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
UINT32, INT32 = 4, 5  # DataType values as the IR serialises them


def element_type(tmp_path: Path, body: str, py_parser: bool):
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8, uint16, uint32\nL = [1, 2, 3]\n" + body
        + "def main():\n    f(70000)\n    x: uint32 = L[0]\nmain()\n")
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
    ir = json.loads((tmp_path / "o.mir").read_text())
    return {i["elemType"] for f in ir["functions"] for i in f["body"]
            if i["$t"] in ("ast", "ald") and i["arrayName"] == "L"}


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("body, wide", [
    pytest.param("def f(p: uint32):\n    v = 70000\n    L[0] = v\n", True, id="unannotated-local"),
    pytest.param("def f(p: uint32):\n    w: uint32 = p\n    L[0] = w\n", True, id="annotated-local"),
    pytest.param("def f(p: uint32):\n    L[0] = p\n", True, id="parameter"),
    pytest.param("def g():\n    return 70000\ndef f(p: uint32):\n    L[0] = g()\n", True,
                 id="call-of-an-unannotated-function"),
    pytest.param("def f(p: uint32):\n    v = 5\n    L[0] = v\n", False, id="small-local"),
    pytest.param("M = [4, 5, 6]\ndef f(p: uint32):\n    L[0] = M[1]\n    M[2] = 70000\n", True,
                 id="copy-of-a-list-stored-wide-later"),
    pytest.param("M = [4, 5, 6]\ndef f(p: uint32):\n    L[0] = M[1]\n    M[2] = 7\n", False,
                 id="copy-of-a-list-stored-small"),
])
def test_a_value_stored_into_a_module_list_is_not_truncated(tmp_path, py_parser, body, wide):
    types = element_type(tmp_path, body, py_parser)

    assert len(types) == 1
    (t,) = types
    assert (t in (UINT32, INT32)) == wide
