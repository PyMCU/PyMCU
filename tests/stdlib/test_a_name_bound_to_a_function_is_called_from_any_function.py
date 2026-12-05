"""`cb = h2` at module level: every function calls h2 through `cb`, nothing re-points it.

The binding was filed under the frame that lowered it, so a call from another function was
refused as "not callable", and `global cb; cb = h2` in a function left every call going to
the first binding (CPython calls h2). The call resolves everywhere; the re-pointing is refused.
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
def test_a_function_that_re_points_the_name_is_refused(tmp_path, py_parser):
    proc = build(tmp_path, "cb = h1\ndef setit():\n    global cb\n    cb = h2\n"
                 "def main():\n    setit()\n    cb()\nmain()\n", py_parser)

    assert proc.returncode != 0
    assert "bound to the function 'h1' at compile time" in proc.stdout + proc.stderr
