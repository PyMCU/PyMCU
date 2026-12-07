"""The loop variable of a loop over instances is the element, until its name is rebound.

`for p in objs: p = P(9)` wrote 9 into the elements (the new value was built into the element through
the alias); `for p in objs: pass` then `p = P(7)` wrote the last element. Binding the NAME ends the
alias and only attribute stores go through. After a loop that runs to its end the variable is the
last element, as in Python; after one that can leave early it is a run-time element, and a use of it
is refused with that reason (emulator vs CPython: scratchpad/val14 a{1,2,3}_reassign, x_loopvar_*, l2_lit_after).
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

CLASS = ("from pymcu.types import uint8\nfrom pymcu.hal.console import print\n"
         "class P:\n    def __init__(self, v: uint8):\n        self.v = v\n")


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


def written(tmp_path: Path, source: str, py_parser: bool, value: int) -> set:
    proc = run(tmp_path, source, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    main = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    return {i["dst"].get("name") for i in main
            if i["$t"] == "copy" and i["src"] == {"$t": "const", "value": value}}


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("source, forbidden", [
    ("objs = [P(1), P(2)]\nfor p in objs:\n    p = P(9)\nprint(objs[0].v)\n", {"main.objs__0_v", "main.objs__1_v"}),
    ("a = P(1)\nb = P(2)\nobjs = [a, b]\nfor p in objs:\n    p = P(9)\nprint(a.v)\n", {"a_v", "b_v"}),
    ("a = P(1)\nb = P(2)\nobjs = [a, b]\nfor p in objs:\n    pass\np = P(9)\nprint(a.v, b.v)\n", {"a_v", "b_v"}),
])
def test_rebinding_the_loop_variable_does_not_write_the_element(tmp_path, py_parser, source, forbidden):
    assert not (written(tmp_path, source, py_parser, 9) & forbidden)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_attribute_store_through_the_loop_variable_after_the_loop_reaches_the_last_element(tmp_path, py_parser):
    source = "a = P(1)\nb = P(2)\nobjs = [a, b]\nfor p in objs:\n    pass\np.v = 5\nprint(a.v, b.v)\n"
    assert written(tmp_path, source, py_parser, 5) & {"b_v", "main.objs__1_v"} or \
        any(n and n.startswith("b__slot") for n in written(tmp_path, source, py_parser, 5))


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_loop_variable_after_a_loop_that_can_break_is_refused_with_that_reason(tmp_path, py_parser):
    proc = run(tmp_path, "objs = [P(1), P(2)]\nfor p in objs:\n    if p.v == 1:\n        break\nprint(p.v)\n", py_parser)
    assert proc.returncode != 0
    text = proc.stdout + proc.stderr
    assert "can end early" in text and "declares no type" not in text


AB = "a = P(1)\nb = P(2)\nobjs = [a, b]\n"


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("loop", [
    "for p in objs:\n    if p.v == 1:\n        break\n",
    "for p in objs:\n    if p.v == 1:\n        if True:\n            break\n",
    "k = 0\nwhile k < 1:\n    for p in objs:\n        if p.v == 1:\n            break\n    k += 1\n",
    "for p in objs:\n    if p.v == 5:\n        break\nelse:\n    print(9)\n",
])
@pytest.mark.parametrize("use", ["print(p.v)\n", "p.v = 7\n"])
def test_a_loop_variable_used_after_every_kind_of_early_exit_is_refused(tmp_path, py_parser, loop, use):
    proc = run(tmp_path, AB + loop + use, py_parser)
    assert proc.returncode != 0
    assert "can end early" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_continue_is_not_an_early_exit_and_a_rebound_name_is_ordinary_again(tmp_path, py_parser):
    ok = run(tmp_path, AB + "for p in objs:\n    if p.v == 5:\n        continue\nprint(p.v)\n", py_parser)
    assert ok.returncode == 0, ok.stdout + ok.stderr
    rebound = run(tmp_path, AB + "for p in objs:\n    if p.v == 1:\n        break\np = P(5)\np.v = 7\nprint(p.v)\n", py_parser)
    assert rebound.returncode == 0, rebound.stdout + rebound.stderr
