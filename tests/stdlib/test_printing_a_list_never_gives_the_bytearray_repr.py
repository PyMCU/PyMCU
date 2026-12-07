"""`print(xs)` of a list written into printed `bytearray(b'..')` or one element instead of `[1, 7, 3, 4]`; a real bytearray keeps its repr."""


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


def has_text(ir: dict, text: str) -> bool:
    """Whether any flash text of the program contains `text` (texts are stored as byte lists)."""
    needle = list(text.encode())
    for f in ir["functions"]:
        for i in f["body"]:
            data = i.get("bytes") if i["$t"] == "fdata" else None
            if data and any(data[k:k + len(needle)] == needle for k in range(len(data))):
                return True
    return False


def main_body(ir: dict) -> list:
    return [f for f in ir["functions"] if f["name"] == "main"][0]["body"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("source", [
    "xs = [1, 2, 3, 4]\nxs[1] = 7\nprint(xs)\n",
    "xs = [-1, 2, 300]\nxs.reverse()\nprint(xs)\n",
    "xs = [4]\nxs[0] = 5\nprint(xs)\n",
    "xs: uint8[3] = [1, 2, 3]\nprint(xs)\n",
])
def test_printing_a_list_never_gives_the_bytearray_repr(tmp_path, py_parser, source):
    ir = ir_of(tmp_path, "from pymcu.types import uint8\n" + source, py_parser)
    assert not has_text(ir, "bytearray(b")
    assert has_text(ir, ", ") or "[4]" in source or "[5]" in source


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_bytearray_still_prints_as_a_bytearray(tmp_path, py_parser):
    assert has_text(ir_of(tmp_path, "b = bytearray(3)\nb[0] = 65\nprint(b)\n", py_parser), "bytearray(b")
