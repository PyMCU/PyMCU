"""A name a module did not import is undefined in it, whatever another module imported.

`mb` does `from mc import helper`; `ma` calls `helper()` without importing it. CPython raises
NameError. The compiler used to answer from one table of every file's imports and compiled the
call; it must refuse it with a located error, under both front ends. The module that imports
the name itself still compiles.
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


def build(tmp_path: Path, ma_imports: str, py_parser: bool):
    (tmp_path / "mc.py").write_text("def helper() -> int:\n    return 5\n")
    (tmp_path / "mb.py").write_text("from mc import helper\ndef bb() -> int:\n    return helper()\n")
    (tmp_path / "ma.py").write_text(ma_imports + "def aa() -> int:\n    return helper()\n")
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8\nimport ma\nimport mb\nx: uint8 = ma.aa() + mb.bb()\n")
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
def test_a_module_cannot_call_a_function_only_another_module_imported(tmp_path, py_parser):
    proc = build(tmp_path, "", py_parser)

    assert proc.returncode != 0
    assert "ma.py:2" in proc.stdout + proc.stderr
    assert "helper" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_module_can_call_a_function_it_imported_itself(tmp_path, py_parser):
    proc = build(tmp_path, "from mc import helper\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_an_inherited_constructor_sees_the_imports_of_the_module_that_wrote_it(tmp_path, py_parser):
    (tmp_path / "dev.py").write_text(
        "from pymcu.types import uint8\nclass Dev:\n    def __init__(self, a: uint8):\n        self.a = a\n")
    (tmp_path / "base.py").write_text(
        "from pymcu.types import uint8\nfrom dev import Dev\nclass Base:\n"
        "    def __init__(self, a: uint8):\n        self.d = Dev(a)\n")
    (tmp_path / "sub.py").write_text("from base import Base\nclass Sub(Base):\n    pass\n")
    (tmp_path / "main.py").write_text(
        "from pymcu.types import uint8\nfrom sub import Sub\ns = Sub(3)\nx: uint8 = s.d.a\n")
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
