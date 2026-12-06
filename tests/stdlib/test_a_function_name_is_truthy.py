"""`if a:` where `a` is a function name dropped its true branch; a function is always truthy."""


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
HEAD = "from pymcu.hal.console import print\n"


def ir_of(tmp_path: Path, source: str, py_parser: bool) -> dict:
    (tmp_path / "main.py").write_text(HEAD + source)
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
    return json.loads((tmp_path / "o.mir").read_text())


def main_body(ir: dict) -> list:
    return [f for f in ir["functions"] if f["name"] == "main"][0]["body"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("cond", ["if a:", "while a:", "if a and b:", "if not b or a:"])
def test_a_function_name_is_truthy(tmp_path, py_parser, cond):
    brk = "    break\n" if cond.startswith("while") else ""
    ir = ir_of(tmp_path,
               "def a():\n    print('a')\ndef b():\n    print('b')\nal = a\n" + cond + "\n    print('t')\n" + brk,
               py_parser)
    body = main_body(ir)
    # print('t') puts the one-character text 't' (116) in flash; the dropped branch left nothing.
    assert any(i["$t"] == "fdata" and i["bytes"] == [116, 0] for i in body)
