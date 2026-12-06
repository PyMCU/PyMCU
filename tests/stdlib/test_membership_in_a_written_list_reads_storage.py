"""`3 in xs` after a store into a module list folded the literal's own elements (`9 in xs` was False)."""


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
@pytest.mark.parametrize("write", ["xs[0] = 9", "xs.reverse()", "xs[1] += 5"])
def test_membership_in_a_written_module_list_reads_storage(tmp_path, py_parser, write):
    body = main_body(ir_of(tmp_path, f"xs = [1, 2, 3, 4]\n{write}\nprint(9 in xs)\n", py_parser))
    loads = [i for i in body if i["$t"] == "ald" and i["arrayName"] == "xs"]
    assert len(loads) >= 4
