"""The entry file binds what it imports itself, and what a star import of a module brings.

`mb` does `from mc import f, _g`; the entry does `from mb import *` and calls `_g()`. A star
never brings an underscore name, so CPython raises NameError. The compiler used to answer from
one table of every file's imports. The star does bring `mb`'s plain `import mc as q` binding, so
the entry reads `q.X` through it, as CPython does. Both front ends.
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


def build(tmp_path: Path, mb: str, main: str, py_parser: bool):
    (tmp_path / "mc.py").write_text(
        "X = 5\ndef f() -> int:\n    return 1\ndef _g() -> int:\n    return 2\n")
    (tmp_path / "mb.py").write_text(mb)
    (tmp_path / "main.py").write_text("from pymcu.types import uint8\n" + main)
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
def test_a_star_import_does_not_bring_an_underscore_name_mb_imported(tmp_path, py_parser):
    proc = build(tmp_path, "from mc import f, _g\n", "from mb import *\nx: uint8 = _g()\n", py_parser)

    assert proc.returncode != 0
    assert "main.py:3" in proc.stdout + proc.stderr
    assert "_g" in proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_import_brings_the_name_mb_imported_without_an_underscore(tmp_path, py_parser):
    proc = build(tmp_path, "from mc import f, _g\n", "from mb import *\nx: uint8 = f()\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_import_brings_mbs_module_alias(tmp_path, py_parser):
    proc = build(tmp_path, "import mc as q\n", "from mb import *\nx: uint8 = q.X\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_import_brings_mbs_plain_module_import(tmp_path, py_parser):
    proc = build(tmp_path, "import mc\n", "from mb import *\nx: uint8 = mc.X\n", py_parser)

    assert proc.returncode == 0, proc.stdout + proc.stderr


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_star_import_leaves_out_a_private_module_alias(tmp_path, py_parser):
    proc = build(tmp_path, "import mc as _q\n", "from mb import *\nx: uint8 = _q.X\n", py_parser)

    assert proc.returncode != 0
    assert "_q" in proc.stdout + proc.stderr
