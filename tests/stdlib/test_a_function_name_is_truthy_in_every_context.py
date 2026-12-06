"""A function name is truthy wherever a truth value is asked, not only in `if`/`while`.

`print(f and 5)`, `3 if (f and 1) else 4`, `bool(f)`, `not f`, `1 if f else 2`, `5 if not f else 6`
and `cb = None; cb = f; if cb:` answered as if f were 0 (CPython: 5, 3, True, False, 1, 6, true
branch). The truth of a name that stands for a function is decided once, in the lowering every
context shares. An expression that EVALUATES to the function (`f or 5`, `f if f else g`) has no
value to use here and is refused with a located reason. Emulator vs CPython: scratchpad/val13/new
(fn_and_fn, fn_bool_fn, fn_not_fn, fn_tern_fn, fn_noneslot).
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

HEAD = ("from pymcu.chips.atmega328p import GPIOR0\n"
        "def f():\n    GPIOR0.value = 99\ndef g():\n    GPIOR0.value = 98\n")


def run(tmp_path: Path, body: str, py_parser: bool):
    (tmp_path / "main.py").write_text(HEAD + body)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


def stored_constants(tmp_path: Path, body: str, py_parser: bool) -> list:
    proc = run(tmp_path, body, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    main = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    return [i["src"]["value"] for i in main
            if i["$t"] == "copy" and i["src"].get("$t") == "const" and i["dst"].get("$t") == "mem"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("expr, expected", [
    ("1 if f else 2", 1),
    ("5 if not f else 6", 6),
    ("f and 5", 5),
    ("3 if (f and 1) else 4", 3),
    ("bool(f)", 1),
    ("not f", 0),
    ("(f and 9) or 4", 9),
])
def test_a_function_name_has_the_truth_of_true(tmp_path, py_parser, expr, expected):
    assert stored_constants(tmp_path, f"GPIOR0.value = {expr}\n", py_parser) == [expected]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("scope", ["module", "function"])
def test_a_name_rebound_from_none_to_a_function_is_truthy(tmp_path, py_parser, scope):
    inner = "cb = None\nif cb:\n    GPIOR0.value = 1\nelse:\n    GPIOR0.value = 2\ncb = f\nif cb:\n    GPIOR0.value = 3\nelse:\n    GPIOR0.value = 4\n"
    body = inner if scope == "module" else "def main():\n" + "".join("    " + l + "\n" for l in inner.splitlines()) + "main()\n"
    assert stored_constants(tmp_path, body, py_parser) == [2, 3]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("expr", ["f or 5", "5 and f", "f if f else g", "f and g"])
def test_an_expression_that_evaluates_to_a_function_is_refused(tmp_path, py_parser, expr):
    proc = run(tmp_path, f"x = {expr}\n", py_parser)
    assert proc.returncode != 0
    assert "is a function" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("setup, cond", [
    ("", "f or k == 5"),
    ("", "k == 5 or f"),
    ("h = f\n", "h or k == 5"),
    ("h = f\nh2 = h\n", "h2 or k == 5"),
    ("", "not (f and k == 5)"),
])
def test_an_and_or_used_only_as_a_condition_is_not_a_value_use(tmp_path, py_parser, setup, cond):
    # `7 if (g or k == 5) else 8` was refused ("evaluates to it"); the or is only tested.
    body = f"k = 4\n{setup}GPIOR0.value = 7 if ({cond}) else 8\n"
    proc = run(tmp_path, body, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_function_name_is_truthy_in_an_elif(tmp_path, py_parser):
    body = "k = 4\nif k == 1:\n    GPIOR0.value = 5\nelif f:\n    GPIOR0.value = 1\nelse:\n    GPIOR0.value = 2\n"
    assert stored_constants(tmp_path, body, py_parser) == [1]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("expr, expected", [
    ("bool(cb)", 0), ("bool(not cb)", 1), ("3 if (cb and 1) else 4", 4), ("5 if cb else 6", 6),
])
def test_a_name_bound_to_none_is_falsy_in_every_context(tmp_path, py_parser, expr, expected):
    assert stored_constants(tmp_path, f"cb = None\nGPIOR0.value = {expr}\n", py_parser) == [expected]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_global_none_assigned_a_function_from_a_def_is_refused(tmp_path, py_parser):
    # the store was dropped, so `if cb:` after `setit()` took the false branch
    proc = run(tmp_path, "cb = None\ndef setit():\n    global cb\n    cb = f\nsetit()\nif cb:\n    GPIOR0.value = 1\n",
               py_parser)
    assert proc.returncode != 0
    assert "bound to None at the top level" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("scope", ["module", "function"])
def test_a_name_rebound_from_none_to_a_function_is_no_longer_none(tmp_path, py_parser, scope):
    inner = "cb = None\nGPIOR0.value = cb is None\ncb = f\nGPIOR0.value = cb is None\nGPIOR0.value = cb is not None\nGPIOR0.value = cb and 5\n"
    body = inner if scope == "module" else "def main():\n" + "".join("    " + l + "\n" for l in inner.splitlines()) + "main()\n"
    assert stored_constants(tmp_path, body, py_parser) == [1, 0, 1, 5]
