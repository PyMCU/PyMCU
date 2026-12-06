"""`254 in xs` for an int8 array holding -2 is False: the needle is not truncated to the element type.

The comparison ran at the element's width, so 254 matched -2 (0xFE) and 65534 matched an int16 -2. A
constant outside the range of the type it is compared with can never be equal to it, so the
element is not compared (emulator vs CPython: scratchpad/val14 x_in_i8_big, x_in_i16_big, in_neg_signed).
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


def stored(tmp_path: Path, source: str, py_parser: bool) -> list:
    (tmp_path / "main.py").write_text(
        "from pymcu.types import int8, int16, uint8, uint16\nfrom pymcu.chips.atmega328p import GPIOR0\n" + source)
    env = dict(os.environ, PYMCU_NO_OPT="1")
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", "atmega328p", "--freq", "16000000",
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(tmp_path / "o.mir")],
        capture_output=True, text=True, env=env)
    assert proc.returncode == 0, proc.stdout + proc.stderr
    main = [f for f in json.loads((tmp_path / "o.mir").read_text())["functions"] if f["name"] == "main"][0]["body"]
    return [i["src"]["value"] for i in main
            if i["$t"] == "copy" and i["src"].get("$t") == "const" and i["dst"].get("$t") == "mem"]


@pytest.mark.parametrize("py_parser", FRONTENDS)
@pytest.mark.parametrize("elem, needle", [
    ("int8", 254), ("int8", 130), ("int8", -130), ("int16", 65534), ("int16", -40000),
    ("uint8", 256), ("uint8", 260), ("uint8", -1), ("uint16", 65537), ("uint16", -1),
])
def test_a_needle_the_element_type_cannot_hold_is_never_a_member(tmp_path, py_parser, elem, needle):
    body = f"xs: {elem}[3] = [1, 2, 3]\nxs[0] = 4\nGPIOR0.value = {needle} in xs\nGPIOR0.value = {needle} not in xs\n"
    assert stored(tmp_path, body, py_parser) == [0, 1]


@pytest.mark.parametrize("py_parser", FRONTENDS)
def test_a_needle_the_element_type_can_hold_is_still_compared(tmp_path, py_parser):
    body = "xs: int8[3] = [1, -2, 3]\nxs[0] = 4\nGPIOR0.value = -2 in xs\n"
    assert stored(tmp_path, body, py_parser) != [0]
