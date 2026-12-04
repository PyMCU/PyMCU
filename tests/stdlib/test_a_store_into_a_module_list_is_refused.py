"""A store into a module's list literal from outside the frame that binds it is refused.

`L = [7, 8]` at a module's top level is a compile-time sequence: a function of the module
reads its elements back as the literal's constants, so `L[0] = 3` written at the module's
own top level, from one of its functions, or through `from m import L` / `m.L`, is lost.
CPython answers 3. The unit tests cover the entry file; the module's own code needs the
pipeline's module init, so these are read here off the compiler binary.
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

MODULE = ("from pymcu.types import uint8\nL = [7, 8]\n{top}"
          "def g() -> uint8:\n    return L[0]\n")


def build(tmp_path: Path, main: str, top: str, py_parser: bool):
    (tmp_path / "main.py").write_text("from pymcu.types import uint8\n" + main)
    (tmp_path / "ma.py").write_text(MODULE.format(top=top))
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
@pytest.mark.parametrize("main, top", [
    pytest.param("from ma import g\nx: uint8 = g()\n", "L[0] = 3\n", id="module-top-level"),
    pytest.param("from ma import s, g\ns()\nx: uint8 = g()\n", "def s():\n    global L\n    L[0] = 3\n",
                 id="module-function"),
    pytest.param("from ma import g, L\nL[0] = 3\nx: uint8 = g()\n", "", id="from-import"),
    pytest.param("import ma\nma.L[0] = 3\nx: uint8 = ma.g()\n", "", id="module-attribute"),
])
def test_a_store_into_a_module_list_is_refused(tmp_path, py_parser, main, top):
    proc = build(tmp_path, main, top, py_parser)

    assert proc.returncode != 0
    assert "module-level list literal" in proc.stdout + proc.stderr
