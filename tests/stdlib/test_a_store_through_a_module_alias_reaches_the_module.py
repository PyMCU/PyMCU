"""`import ma as q` then `q.L[1] = 5` / `q.x = 3` writes the module's own storage.

The list store was refused as an unknown module member and the global store compiled to
nothing, so `ma.getx()` answered the old value (CPython answers 3). A compile-time constant of
the module cannot hold a store from outside and is refused by name instead of dropped.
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

MODULE = ("L = [1, 2, 3]\nx = 0\nX = 5\n"
          "def getx():\n    return x\ndef getl():\n    return L[1]\n")


def build(tmp_path: Path, main: str, py_parser: bool):
    (tmp_path / "main.py").write_text("from pymcu.types import uint16\n" + main)
    (tmp_path / "ma.py").write_text(MODULE)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def main_body(tmp_path: Path):
    ir = json.loads((tmp_path / "o.mir").read_text())
    return [i for f in ir["functions"] if f["name"] == "main" for i in f["body"]]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("imp, q", [("import ma as q", "q"), ("import ma", "ma")])
def test_a_list_store_lands_in_the_modules_array(tmp_path, py_parser, imp, q):
    proc = build(tmp_path, f"{imp}\n{q}.L[1] = 5\nz: uint16 = {q}.getl()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    stores = [i for i in main_body(tmp_path) if i["$t"] == "ast" and i["arrayName"] == "ma_L"]
    assert [(s["index"]["value"], s["src"]["value"]) for s in stores] == [(1, 5)]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("imp, q", [("import ma as q", "q"), ("import ma", "ma")])
def test_a_global_store_is_emitted(tmp_path, py_parser, imp, q):
    proc = build(tmp_path, f"{imp}\n{q}.x = 3\nz: uint16 = {q}.getx()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    copies = [i for i in main_body(tmp_path) if i["$t"] == "copy" and i["dst"]["name"] == "ma_x"]
    assert [c["src"]["value"] for c in copies] == [3]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_store_into_a_module_constant_is_refused(tmp_path, py_parser):
    proc = build(tmp_path, "import ma as q\nq.X = 3\n", py_parser)

    assert proc.returncode != 0
    assert "compile-time constant of module 'ma'" in proc.stdout + proc.stderr
