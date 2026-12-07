"""Two shapes that main compiles correctly and that must stay so.

R1: `c = a + b` with `__add__ -> Vec` (and a method or function returning a constructed instance) binds c
to a produced instance; `c.x`, `c.mag()` read it. A refusal meant for a bare handle ('c' is a number here)
fired on it (AVR integration FidelityProbeTests.OperatorOverloadResultMethod).
R2: a module-level run-time needle compared with `in` and `not in`: `not in` is the negation of the one
`in` chain, and a constant is always the right operand of a compare (the AVR backend takes the compare
width from a constant on the left), so `-128 != q` with q = -129 no longer compares one byte.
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

VEC = ("from pymcu.types import uint8, uint16\nfrom pymcu.hal.console import print\n"
       "class Vec:\n    def __init__(self, x: uint8, y: uint8):\n        self.x = x\n        self.y = y\n"
       "    def __add__(self, other: Vec) -> Vec:\n        return Vec(self.x + other.x, self.y + other.y)\n"
       "    def scaled(self, k: uint8) -> Vec:\n        return Vec(self.x * k, self.y * k)\n"
       "    def mag(self) -> uint16:\n        return uint16(self.x) + uint16(self.y)\n"
       "def make(a: uint8, b: uint8) -> Vec:\n    return Vec(a, b)\n")


def run(tmp_path: Path, source: str, py_parser: bool, no_opt: bool = False):
    (tmp_path / "main.py").write_text(source)
    env = dict(os.environ)
    if no_opt:
        env["PYMCU_NO_OPT"] = "1"
    else:
        env.pop("PYMCU_NO_OPT", None)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("place", ["module", "function"])
@pytest.mark.parametrize("body", [
    "a = Vec(S, S + 1)\nb = Vec(S + 2, S + 3)\nc = a + b\nprint(c.x)\nprint(c.mag())\n",
    "a = Vec(S, S + 1)\nc = a.scaled(2)\nprint(c.x, c.y, c.mag())\n",
    "c = make(S, S + 1)\nprint(c.x, c.y, c.mag())\n",
    "a = Vec(S, 1)\nb = Vec(2, 2)\nc = a + b\nc.x = 9\nprint(c.x, a.x)\n",
    "a = Vec(S, 1)\nb = Vec(2, 2)\nprint((a + b).x)\n",
])
def test_the_result_of_an_operator_or_a_method_returning_an_instance_compiles(tmp_path, py_parser, place, body):
    text = body.replace("S", "3") if place == "module" else "def run(S: uint8):\n" + "".join(
        "    " + l + "\n" for l in body.splitlines()) + "run(3)\n"
    proc = run(tmp_path, VEC + text, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_not_in_is_the_negation_of_the_in_chain_and_constants_are_on_the_right(tmp_path, py_parser):
    src = ("from pymcu.types import int8, int16\nxs: int8[4] = [-128, -1, 0, 127]\nq: int16 = -129\n"
           "a = q in xs\nb = q not in xs\n")
    proc = run(tmp_path, src, py_parser, no_opt=True)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    main = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    compares = [i for i in main if i["$t"] == "binary" and i["op"] in (7, 8)]
    assert not any(i["op"] == 8 and i["src2"].get("value") != 0 for i in compares)      # no NotEqual chain
    assert not any(i["src1"]["$t"] == "const" and i["src2"].get("name") == "q" for i in compares)


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("decl", ["int16", "int32", "uint16"])
def test_a_module_name_reassigned_after_its_declaration_keeps_the_declared_width(tmp_path, py_parser, decl):
    # `q: int32 = 258` then `q = 2` stored through the scan's byte-wide slot: the verifier said
    # "'q' is written at UINT8 but used at INT32"
    src = ("from pymcu.types import int16, int32, uint16\nfrom pymcu.hal.console import print\n"
           f"q: {decl} = 258\nprint(q)\nq = 2\nprint(q)\nq = 3\nprint(q)\n")
    (tmp_path / "main.py").write_text(src)
    env = dict(os.environ, PYMCU_VERIFY_IR="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert "ir-verify" not in proc.stdout + proc.stderr
