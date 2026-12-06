"""The Optional field of a boxed list element reads and writes the same bytes it was boxed with.

`objs = [P(1), P(2)]` with a class whose `f` is None or a number keeps each element in a boxed slot
(payload bytes plus a tag byte). Three defects, found by an emulator-vs-CPython matrix of 48 programs
on both front ends (scratchpad/lift2/bx):
- the slot was boxed with the tag of "a number" for a field `__init__` left None, so the first read
  `objs[0].f is None` answered False;
- `objs[0].f = 3` and `objs[0].f = None` wrote the flat copy of the field, not the slot, so the store
  was lost;
- `objs[0].f == 4` compared the slot's 4-byte payload as a float with no look at the tag.
A run-time index into a list of instances is refused with a located reason.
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

CLASS = ("from pymcu.types import uint8\nfrom pymcu.chips.atmega328p import GPIOR0\n"
         "from pymcu.hal.console import print\n"
         "class P:\n    def __init__(self, v: uint8):\n        self.v = v\n        self.f = None\n"
         "    def set(self, x: uint8):\n        self.f = x\n")


def run(tmp_path: Path, source: str, py_parser: bool):
    (tmp_path / "main.py").write_text(CLASS + source)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def main_body(tmp_path: Path, source: str, py_parser: bool) -> list:
    proc = run(tmp_path, source, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    return [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]


def slot_stores(body: list, array: str) -> list:
    return [(i["index"].get("value"), i["src"]) for i in body if i["$t"] == "ast" and i["arrayName"] == array]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_field_init_left_none_is_boxed_with_the_none_tag(tmp_path, py_parser):
    body = main_body(tmp_path, "objs = [P(1)]\nprint(objs[0].f is None)\n", py_parser)
    tag = [src for idx, src in slot_stores(body, "main.objs__0__slot") if idx == 5]
    # the tag byte sits after the 4-byte payload at offset 1; None is member 0 of [None, uint8]
    assert tag == [{"$t": "const", "value": 0}]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("write, payload, tag", [("objs[0].f = 3", 3, 1), ("objs[0].f = None", None, 0)])
def test_a_store_through_an_element_index_reaches_the_slot(tmp_path, py_parser, write, payload, tag):
    body = main_body(tmp_path, f"objs = [P(1), P(2)]\n{write}\nprint(objs[0].f is None)\n", py_parser)
    stores = slot_stores(body, "main.objs__0__slot")[2:]      # after the two boxing stores (v, then the tag: None has no payload)
    assert (5, {"$t": "const", "value": tag}) in stores
    if payload is not None:
        assert (1, {"$t": "const", "value": payload}) in stores


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("compare", ["objs[0].f == 4", "objs[0].f != 4"])
def test_an_equality_on_an_indexed_optional_field_looks_at_the_tag(tmp_path, py_parser, compare):
    body = main_body(tmp_path, f"objs = [P(1)]\nobjs[0].set(4)\nx = {compare}\n", py_parser)
    # no payload compare against a float constant, and a jump on the loaded tag decides the None side
    assert not any(i["$t"] == "binary" and i["src2"].get("$t") == "fconst" for i in body)
    assert any(i["$t"] in ("jne", "jeq") for i in body)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_run_time_index_into_a_list_of_instances_is_refused(tmp_path, py_parser):
    proc = run(tmp_path, "objs = [P(1), P(2)]\nj = GPIOR0.value\nprint(objs[j].f is None)\n", py_parser)
    assert proc.returncode != 0
    assert "not addressable at run time" in proc.stdout + proc.stderr
