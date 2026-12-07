"""A loop variable over a list of instances is the element, not a copy of its fields.

`objs = [P(1), P(2)]; for p in objs: p.v = 9` left both objects at 1 and 2 (CPython: 9 9): the
loop variable was a field copy, so a store, an augmented store, a mutating method and a store to an
Optional field through it were all lost, and a later read of the element saw the old value. Now the
store lands on the element's own storage (checked here in the IR; the emulator comparison against
CPython of 17 shapes, including break, continue and return inside the loop, is the validator program
set `wt`). A store through a loop variable that is only a number was already refused.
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

PLAIN = ("from pymcu.types import uint8\nclass P:\n    def __init__(self, v: uint8):\n        self.v = v\n"
         "    def bump(self):\n        self.v = self.v + 1\n")
OPTIONAL = PLAIN + "    def set(self, x: uint8):\n        self.f = x\n"
OPTIONAL = OPTIONAL.replace("        self.v = v\n", "        self.v = v\n        self.f = None\n", 1)


def run(tmp_path: Path, source: str, py_parser: bool):
    (tmp_path / "main.py").write_text(source)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def nines(tmp_path: Path, source: str, py_parser: bool) -> set:
    """Where the constant 9 is stored in main: the names (or arrays) it is written to."""
    proc = run(tmp_path, source, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    body = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    out = set()
    for i in body:
        if i["$t"] == "copy" and i["src"] == {"$t": "const", "value": 9}:
            out.add(i["dst"].get("name"))
        elif i["$t"] == "ast" and i["src"] == {"$t": "const", "value": 9}:
            out.add(i["arrayName"])
    return out


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("cls", [PLAIN, OPTIONAL], ids=["plain", "optional"])
@pytest.mark.parametrize("loop, expected", [
    ("objs = [P(1), P(2)]\nfor p in objs:\n    p.v = 9\n", {"main.objs__0", "main.objs__1"}),
    ("objs = [P(1), P(2)]\nfor i, p in enumerate(objs):\n    p.v = 9\n", {"main.objs__0", "main.objs__1"}),
    ("objs = [P(1), P(2)]\nfor p in (objs[0], objs[1]):\n    p.v = 9\n", {"main.objs__0", "main.objs__1"}),
    ("a = P(1)\nb = P(2)\nobjs = [a, b]\nfor p in objs:\n    p.v = 9\n", {"a", "b"}),
    ("objs = [P(1), P(2)]\nfor p in objs:\n    p.v = 9\n    break\n", {"main.objs__0"}),
])
def test_a_store_through_the_loop_variable_reaches_the_element(tmp_path, py_parser, cls, loop, expected):
    written = nines(tmp_path, cls + loop, py_parser)
    # the element's own storage: <elem>_v for a flat instance, <elem>__slot for a boxed one
    owners = {n.replace("__slot", "").rsplit("_v", 1)[0] for n in written}
    assert expected <= owners, written
    assert not any(n.startswith("main.p_") or n == "main.p" for n in written)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_store_through_a_loop_variable_that_is_a_number_is_refused(tmp_path, py_parser):
    proc = run(tmp_path, PLAIN + "x = P(1)\nfor n in [1, 2]:\n    n.v = 3\n", py_parser)
    assert proc.returncode != 0
    assert "Unknown member access in assignment" in proc.stdout + proc.stderr
