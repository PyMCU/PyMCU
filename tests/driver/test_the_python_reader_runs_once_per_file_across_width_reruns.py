"""A width rerun starts from the source again, but not from the Python reader.

Each run rebuilds its trees from scratch because the phases rewrite them. What the reader
printed for a file does not change between runs, so it is kept and each run reads a fresh tree
from it: the translator is spawned once per file, not once per file per run.
"""

import os
import stat
import subprocess
import sys
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
PYMCUC = REPO / "build" / "bin" / "pymcuc"
STDLIB = REPO / "lib" / "src"
TRANSLATOR = REPO / "src" / "compiler" / "Frontend" / "PyParser" / "pymcu_translate.py"

pytestmark = pytest.mark.skipif(
    not PYMCUC.exists(), reason="compiler not built at build/bin/pymcuc"
)

# Nine runs: each v<i> is found too narrow only once v<i-1> is declared wide.
PROGRAM = (
    "def f(d: uint8) -> int:\n"
    + "".join(f"    v{i} = d\n" for i in range(8))
    + "    v0 = d - 1\n"
    + "".join(f"    v{i} = v{i - 1}\n" for i in range(1, 8))
    + "    return v7\n\nr: int = f(7)\n"
)


def test_the_translator_is_spawned_once_however_many_runs(tmp_path):
    log = tmp_path / "spawns.log"
    python = tmp_path / "counting-python"
    python.write_text(f'#!/bin/sh\necho "$@" >> "{log}"\nexec "{sys.executable}" "$@"\n')
    python.chmod(python.stat().st_mode | stat.S_IEXEC)
    src = tmp_path / "main.py"
    src.write_text(PROGRAM)
    env = dict(os.environ, PYMCU_PY_PARSER="1", PYMCU_PY_PARSER_SCRIPT=str(TRANSLATOR),
               PYMCU_PYTHON=str(python))

    proc = subprocess.run(
        [str(PYMCUC), str(src), "--target", "atmega328p", "--emit-ir", os.devnull,
         "-o", os.devnull, "-I", str(STDLIB), "-I", str(tmp_path)],
        capture_output=True, text=True, env=env,
    )

    out = proc.stdout + proc.stderr
    assert proc.returncode == 0, out
    assert "compiled 9 times" in out
    assert len(log.read_text().splitlines()) == 1
