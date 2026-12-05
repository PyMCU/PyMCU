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


UINT8, UINT16, INT16, UINT32 = 0, 2, 3, 4  # DataType values as the IR serialises them


def slot_type(tmp_path: Path, ma: str, main: str, py_parser: bool):
    (tmp_path / "ma.py").write_text(ma)
    (tmp_path / "main.py").write_text("from pymcu.types import uint16\n" + main)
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
    return {g["name"]: g["type"] for g in ir["globals"]}["ma_x"]


PLAIN = "x = 0\ndef rd():\n    return x\n"


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("store, expected", [
    pytest.param("ma.x = 300", UINT16, id="small-constant"),
    pytest.param("ma.x = -1", INT16, id="negative-constant"),
    pytest.param("ma.x = 100000", UINT32, id="large-constant"),
    pytest.param("v: uint16 = 40000\nma.x = v", UINT16, id="uint16-variable"),
])
def test_an_outside_store_widens_an_unannotated_slot_like_an_inside_store(tmp_path, py_parser, store, expected):
    t = slot_type(tmp_path, PLAIN, f"import ma\n{store}\nz = ma.rd()\n", py_parser)

    assert t == expected


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_annotated_slot_keeps_its_declared_type_from_an_outside_store(tmp_path, py_parser):
    t = slot_type(tmp_path, "x: uint8 = 0\ndef rd():\n    return x\n", "import ma\nma.x = 7\nz = ma.rd()\n", py_parser)

    assert t == UINT8
