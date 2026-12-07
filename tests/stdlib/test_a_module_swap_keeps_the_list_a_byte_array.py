"""A swap at module level goes through a temp; it must not widen the list to int32 (a callee reading it as bytes saw `4 0 0 0` for `4 2 3 1`)."""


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
def test_a_module_swap_keeps_the_list_a_byte_array(tmp_path, py_parser):
    body = main_body(ir_of(tmp_path, "xs = [1, 2, 3, 4]\nxs[0], xs[3] = xs[3], xs[0]\nprint(xs[0])\n", py_parser))
    stores = [i for i in body if i["$t"] == "ast" and i["arrayName"] == "xs"]
    assert stores and {i["elemType"] for i in stores} == {0}      # 0 is uint8
