"""An instance bound to a loop variable keeps the fields it owns, an Optional one with its tag.

Two silent defects, found by reading the Optional field of the loop variable against CPython:
- a list literal of existing instances (`[a, b, c]`) copied each handle into an element slot with no
  fields, so `for p in objs: p.f` read a slot nothing wrote (0 for a plain field, `is None` for an
  Optional one); the element now is the instance, as a hoisted `(a, b)` already was;
- the by-value copy of an instance into a loop variable (a list of constructed instances) copied an
  Optional field's payload and not its `$tag`, so every `p.f is None` was decided by an unset byte.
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
         "class P:\n    def __init__(self, v: uint8):\n        self.f = None\n        self.v = v\n"
         "    def set(self, x: uint8):\n        self.f = x\n")


def copies(tmp_path: Path, source: str, py_parser: bool) -> list:
    (tmp_path / "main.py").write_text(CLASS + source)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    body = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    return [(i["src"].get("name"), i["dst"].get("name")) for i in body
            if i["$t"] == "copy" and i["src"].get("$t") == "var" and i["dst"].get("$t") == "var"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("loop", ["for p in objs:\n    print(p.v, p.f)\n",
                                  "for i, p in enumerate(objs):\n    print(i, p.v, p.f)\n"])
def test_a_list_of_named_instances_is_those_instances(tmp_path, py_parser, loop):
    src = ("from pymcu.hal.console import print\na = P(GPIOR0.value + 1)\nb = P(GPIOR0.value + 2)\nb.set(0)\n"
           "objs = [a, b]\n" + loop)
    names = {n for pair in copies(tmp_path, src, py_parser) for n in pair}
    # the element slots own no fields: nothing reads or writes main.objs__0_v / main.objs__0_f
    assert not any(n and n.startswith("main.objs__0_") for n in names)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_loop_variable_over_constructed_instances_reads_the_element_tag(tmp_path, py_parser):
    # The loop variable IS the element (see test_a_loop_variable_over_instances_is_the_element), so the
    # Optional field is read where the element keeps it: no per-field copy, no unset `$tag`.
    src = ("from pymcu.hal.console import print\nobjs = [P(1), P(2)]\nobjs[1].set(0)\n"
           "for p in objs:\n    print(p.f is None)\n")
    pairs = copies(tmp_path, src, py_parser)
    assert not any(d and d.startswith("main.p_") for _, d in pairs)
