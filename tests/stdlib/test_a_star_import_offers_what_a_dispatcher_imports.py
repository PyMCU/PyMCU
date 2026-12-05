"""`from fac import *` binds what `fac` imports inside a compile-time branch.

The star was expanded from what the exporter DEFINES, so a dispatcher whose surface is the
names it imports under `if __CHIP__.name == ...` (the PIC UART facades) offered nothing, and
the importing module had to keep the table of every file's imports to find them. It offers
them now, and the importer is held to its own table like any other module: a name only
another module imported is undefined in it.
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


def build(tmp_path: Path, user: str, py_parser: bool):
    (tmp_path / "impl_a.py").write_text("def f() -> int:\n    return 5\n")
    (tmp_path / "impl_b.py").write_text("def f() -> int:\n    return 6\n")
    (tmp_path / "other.py").write_text("def g() -> int:\n    return 7\n")
    (tmp_path / "fac.py").write_text(
        "from pymcu.chips import __CHIP__\n"
        'if __CHIP__.name == "atmega328p":\n    from impl_a import f\n'
        "else:\n    from impl_b import f\n")
    (tmp_path / "user.py").write_text("from fac import *\n" + user)
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8\nfrom other import g\nimport user\nx: uint8 = user.h() + g()\n")
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    return subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_importer_calls_the_name_the_dispatcher_selected(tmp_path, py_parser):
    proc = build(tmp_path, "def h() -> int:\n    return f()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    ir = json.loads((tmp_path / "o.mir").read_text())
    calls = {i["functionName"] for fn in ir["functions"] if fn["name"] == "user_h"
             for i in fn["body"] if i["$t"] == "call"}
    assert calls <= {"impl_a_f"}


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_importer_cannot_call_a_name_only_another_module_imported(tmp_path, py_parser):
    proc = build(tmp_path, "def h() -> int:\n    return g()\n", py_parser)

    assert proc.returncode != 0
    assert "user.py:3" in proc.stdout + proc.stderr
    assert "'g'" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_importers_own_def_wins_over_a_name_the_star_only_re_exports(tmp_path, py_parser):
    proc = build(tmp_path, "def f() -> int:\n    return 9\ndef h() -> int:\n    return f()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr
    ir = json.loads((tmp_path / "o.mir").read_text())
    calls = {i["functionName"] for fn in ir["functions"] if fn["name"] == "user_h"
             for i in fn["body"] if i["$t"] == "call"}
    assert calls <= {"user_f"}


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_def_written_before_the_star_loses_to_it(tmp_path, py_parser):
    (tmp_path / "impl_a.py").write_text("def f() -> int:\n    return 5\n")
    (tmp_path / "mb.py").write_text("from impl_a import f\n")
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8\ndef f() -> int:\n    return 9\nfrom mb import *\nx: uint8 = f()\n")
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
    calls = {i["functionName"] for fn in ir["functions"] if fn["name"] == "main"
             for i in fn["body"] if i["$t"] == "call"}
    assert "impl_a_f" in calls and "f" not in calls
