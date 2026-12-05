"""A module global holds one kind of value; a store of another kind is refused, never dropped.

`x = None` at module level that a function fills with a number, a number filled with None, and
the declared `x: Optional[...]` that a function assigns all lowered the function's store to
nothing and folded every `is None` test, under both front ends. Each is a located error that
names the flag spelling that compiles; a global that only ever holds numbers still compiles.
"""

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

USE = ("def use():\n    if x is None:\n        PORTB.value = 1\n    else:\n        PORTB.value = 2\n"
       "setup(PORTB.value)\nuse()\n")


def build(tmp_path: Path, body: str, py_parser: bool, lib: str = ""):
    (tmp_path / "lib8.py").write_text("def noop():\n    return None\n" + lib)
    (tmp_path / "main.py").write_text(
        "from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8\n" + body)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def refused(proc, line: int, needle: str):
    out = proc.stdout + proc.stderr
    assert proc.returncode != 0, out
    assert f"main.py:{line}" in out, out
    assert needle in out, out


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("store", ["a + 1", "a", "g(a)", "5", "None"])
def test_a_none_global_that_a_function_fills_is_refused(tmp_path, py_parser, store):
    value = "x = None\n" if store != "None" else "x = 0\n"
    proc = build(tmp_path, "def g(a: uint8) -> uint8:\n    return a\n" + value
                 + f"def setup(a: uint8):\n    global x\n    x = {store}\n" + USE, py_parser)

    refused(proc, 8 if store == "None" else 5, "_set = False")


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_number_global_filled_by_an_imported_none_call_is_refused_at_the_store(tmp_path, py_parser):
    proc = build(tmp_path, "from lib8 import noop\nx = 0\ndef setup(a: uint8):\n    global x\n    x = noop()\n"
                 + USE, py_parser)

    refused(proc, 7, "hands back None")


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("init", ["None", "0"])
def test_a_declared_optional_global_that_a_function_assigns_is_refused(tmp_path, py_parser, init):
    proc = build(tmp_path, f"x: Optional[uint8] = {init}\ndef setup(a: uint8):\n    global x\n    x = a + 1\n" + USE,
                 py_parser)

    refused(proc, 6, "declared Optional and assigned inside a function")


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_global_that_only_holds_numbers_still_compiles(tmp_path, py_parser):
    proc = build(tmp_path, "x = 0\ndef setup(a: uint8):\n    global x\n    x = a + 1\n"
                 "setup(PORTB.value)\nPORTB.value = x\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
