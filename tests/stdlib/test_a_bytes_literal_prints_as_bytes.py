"""A bytes literal prints `b'..'` with CPython's escapes; it printed the list `[65, 66]`."""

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
    "bs = b\"AB\"\nprint(bs)\n",
    "def f():\n    bs = b\"hi\"\n    print(bs)\nf()\n",
    "MOD = b\"xyz\"\ndef f():\n    print(MOD)\nf()\n",
])
def test_a_bytes_literal_prints_as_bytes(tmp_path, py_parser, source):
    ir = ir_of(tmp_path, source, py_parser)
    assert has_text(ir, "b'") and not has_text(ir, "[") and not has_text(ir, "bytearray(b")


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_list_still_prints_as_a_list(tmp_path, py_parser):
    ir = ir_of(tmp_path, "xs = [65, 66]\nprint(xs)\n", py_parser)
    assert has_text(ir, "[") and not has_text(ir, "b'")
