"""A module global that is None on one path and a number on another keeps a tag byte.

`x = None` at module level that a function fills with a number, a number filled with None, and
the declared `x: Optional[...]` that a function assigns used to lower the function's store to
nothing and fold every `is None` test, under both front ends. The global now keeps a one-byte tag
`x$tag` beside its payload that every function shares: the function that assigns writes the tag,
the one that tests reads it. What has no tag slot beside it (a float, str, tuple, list, instance)
and the forms that would skip the tag (`from m import x`, a loop variable) are located errors that
give the reason. Nothing here runs the firmware: the IR lines that carry the tag are pinned.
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


def functions(tmp_path: Path) -> dict:
    import json
    mir = json.loads((tmp_path / "o.mir").read_text())
    return {f["name"]: f["body"] for f in mir["functions"]}


def mentions_tag(operand) -> bool:
    return isinstance(operand, dict) and operand.get("name") == "x$tag"


def writes_tag(body: list, member: int) -> bool:
    return any(i["$t"] == "copy" and mentions_tag(i["dst"]) and i["src"] == {"$t": "const", "value": member}
               for i in body)


def reads_tag(body: list) -> bool:
    return any(i["$t"] in ("jne", "jeq", "jz", "binary") and any(mentions_tag(v) for v in i.values())
               for i in body)


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("store", ["a + 1", "a", "g(a)", "5"])
def test_a_none_global_that_a_function_fills_keeps_a_tag_the_function_writes(tmp_path, py_parser, store):
    proc = build(tmp_path, "def g(a: uint8) -> uint8:\n    return a\nx = None\n"
                 f"def setup(a: uint8):\n    global x\n    x = {store}\n" + USE, py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    fns = functions(tmp_path)
    assert writes_tag(fns["setup"], 0), "the function stores the number member after the payload"
    assert reads_tag(fns["use"]), "`use` decides None from the tag, not from the payload"
    assert writes_tag(fns["main"], 1), "module level writes the None member at startup"


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_number_global_that_a_function_clears_keeps_a_tag(tmp_path, py_parser):
    proc = build(tmp_path, "x = 0\ndef setup(a: uint8):\n    global x\n    x = None\n" + USE, py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    fns = functions(tmp_path)
    assert writes_tag(fns["setup"], 1)
    assert writes_tag(fns["main"], 0), "the module's 0 is the number member, written at startup"
    assert reads_tag(fns["use"])


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_number_global_filled_by_an_imported_none_call_is_refused_at_the_store(tmp_path, py_parser):
    proc = build(tmp_path, "from lib8 import noop\nx = 0\ndef setup(a: uint8):\n    global x\n    x = noop()\n"
                 + USE, py_parser)

    refused(proc, 7, "hands back None")
    assert "x: Optional[uint8] = ..." in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_declared_optional_filled_by_an_imported_none_call_keeps_a_tag(tmp_path, py_parser):
    proc = build(tmp_path, "from lib8 import noop\nx: Optional[uint8] = 0\ndef setup(a: uint8):\n    global x\n    x = noop()\n"
                 + USE, py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert writes_tag(functions(tmp_path)["setup"], 1), "a call that hands back None stores the None member"


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("init", ["None", "0"])
def test_a_declared_optional_global_that_a_function_assigns_keeps_a_tag(tmp_path, py_parser, init):
    proc = build(tmp_path, f"x: Optional[uint8] = {init}\ndef setup(a: uint8):\n    global x\n    x = a\n" + USE,
                 py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    fns = functions(tmp_path)
    assert writes_tag(fns["setup"], 0)
    assert writes_tag(fns["main"], 1 if init == "None" else 0)
    assert reads_tag(fns["use"])


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_declared_width_is_kept_as_it_is_for_a_local(tmp_path, py_parser):
    # `a + 1` is a uint16 here: a declared Optional[uint8] refuses it exactly as a local does.
    proc = build(tmp_path, "x: Optional[uint8] = None\ndef setup(a: uint8):\n    global x\n    x = a + 1\n" + USE,
                 py_parser)

    refused(proc, 6, "is not a member of it")


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("value,line,needle", [
    ("1.5", 7, "only an integer or bool module global can be None"),
    ('"ab"', 7, "this store is a str, which has no tag slot beside it"),
    ("(1, 2)", 7, "a tuple or list here"),
])
def test_what_has_no_tag_slot_is_refused_with_the_reason(tmp_path, py_parser, value, line, needle):
    proc = build(tmp_path, "x = None\ndef setup(a: uint8):\n    global x\n    x = 1\n    x = " + value + "\n" + USE,
                 py_parser)

    refused(proc, line, needle)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_from_import_of_an_optional_global_is_refused_with_the_reason(tmp_path, py_parser):
    lib = ("x = None\ndef put(a: uint8):\n    global x\n    x = a\n")
    (tmp_path / "optlib.py").write_text("from pymcu.types import uint8\n" + lib)
    proc = build(tmp_path, "from optlib import x, put\nput(PORTB.value)\nif x is not None:\n    PORTB.value = x\n", py_parser)

    refused(proc, 3, "CPython binds a copy at import")


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_another_modules_optional_global_is_read_and_stored_through_the_module(tmp_path, py_parser):
    (tmp_path / "optlib.py").write_text(
        "from pymcu.types import uint8\nx = None\ndef put(a: uint8):\n    global x\n    x = a\n")
    proc = build(tmp_path, "import optlib\noptlib.put(PORTB.value)\nif optlib.x is not None:\n    PORTB.value = optlib.x\n"
                 "optlib.x = None\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    import json
    mir = json.loads((tmp_path / "o.mir").read_text())
    assert "optlib_x$tag" in [g["name"] for g in mir["globals"]]


def payload_type(tmp_path: Path, name: str = "x") -> int:
    import json
    mir = json.loads((tmp_path / "o.mir").read_text())
    return next(g["type"] for g in mir["globals"] if g["name"] == name)


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("store", ["PORTB.value", "a + 1", "a * 300", "5", "300"])
def test_an_optional_global_gets_the_width_a_plain_global_with_the_same_stores_gets(tmp_path, py_parser, store):
    body = (f"def setup(a: uint8):\n    global x\n    x = {store}\n"
            "def use():\n    if x is None:\n        PORTB.value = 1\n    else:\n        PORTB.value = x\n"
            "setup(PORTB.value)\nuse()\n")
    proc = build(tmp_path, "x = None\n" + body, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    optional = payload_type(tmp_path)
    proc = build(tmp_path, "x = 0\n" + body, py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert optional == payload_type(tmp_path), "same stores, same slot as an unannotated global"


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_optional_global_stored_a_plus_one_keeps_the_wide_value(tmp_path, py_parser):
    proc = build(tmp_path, "x = None\ndef setup(a: uint8):\n    global x\n    x = a + 1\n"
                 "def use():\n    if x is not None:\n        PORTB.value = x\nsetup(PORTB.value)\nuse()\n", py_parser)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    assert payload_type(tmp_path) == 2, "uint16: 255 + 1 must read 256, not 0"


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_global_that_only_holds_numbers_still_compiles(tmp_path, py_parser):
    proc = build(tmp_path, "x = 0\ndef setup(a: uint8):\n    global x\n    x = a + 1\n"
                 "setup(PORTB.value)\nPORTB.value = x\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
