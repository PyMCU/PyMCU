"""`cb = h2` at module level: every function calls h2 through `cb`, nothing re-points it.

The binding was filed under the frame that lowered it, so a call from another function was
refused as "not callable", and `global cb; cb = h2` in a function left every call going to
the first binding (CPython calls h2). The call resolves everywhere; a name a function re-points
becomes a function-pointer slot and the call through it is an indirect call.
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

FNS = ("from pymcu.types import uint8\nn: uint8 = 0\n"
       "def h1():\n    global n\n    n = 1\ndef h2():\n    global n\n    n = 2\n")


def build(tmp_path: Path, main: str, py_parser: bool):
    (tmp_path / "main.py").write_text(FNS + main)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_call_from_another_function_reaches_the_bound_function(tmp_path, py_parser):
    proc = build(tmp_path, "cb = h2\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    ir = json.loads((tmp_path / "o.mir").read_text())
    calls = [i["functionName"] for f in ir["functions"] if f["name"] == "other"
             for i in f["body"] if i["$t"] == "call"]
    assert calls == ["h2"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_function_that_re_points_the_name_makes_it_a_function_pointer(tmp_path, py_parser):
    proc = build(tmp_path, "cb = h1\ndef setit():\n    global cb\n    cb = h2\n"
                 "def main():\n    cb()\n    setit()\n    cb()\nmain()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    ir = json.loads((tmp_path / "o.mir").read_text())
    body = {f["name"]: f["body"] for f in ir["functions"]}
    assert sum(i["$t"] == "icall" for i in body["main"]) == 2, "each call goes through the slot"
    assert not [i for i in body["main"] if i["$t"] == "call" and i["functionName"] in ("h1", "h2")]
    stores = [i["src"]["functionName"] for i in body["setit"]
              if i["$t"] == "copy" and i["dst"].get("name") == "cb" and i["src"].get("$t") == "fref"]
    assert stores == ["h2"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_rebinding_with_something_that_is_not_a_plain_function_is_refused(tmp_path, py_parser):
    proc = build(tmp_path, "cb = h1\ndef setit():\n    global cb\n    cb = 5\n"
                 "def main():\n    setit()\n    cb()\nmain()\n", py_parser)

    assert proc.returncode != 0
    assert "plain module-level function" in proc.stdout + proc.stderr

