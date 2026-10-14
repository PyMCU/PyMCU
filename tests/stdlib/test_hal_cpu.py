# tests/stdlib/test_hal_cpu.py
#
# pymcu.hal.cpu.mpy_arch() is the native .mpy architecture a part's build can load, spelled as
# mpy-cross takes it for -march, and None where the part has no .mpy loader. CircuitPython's
# microcontroller.cpu.architecture reads it, so the chip knowledge is in the stdlib and not in
# the layer.

import json
import subprocess
from pathlib import Path

import pytest

REPO = Path(__file__).resolve().parents[2]
PYMCUC = REPO / "build" / "bin" / "pymcuc"
STDLIB = REPO / "lib" / "src"

pytestmark = pytest.mark.skipif(
    not PYMCUC.exists(), reason="compiler binary not built (run `just build`)")

FREQ = {"rp2040": 125_000_000, "rp2350": 150_000_000, "atmega328p": 16_000_000,
        "ch32v003": 48_000_000, "pic16f877a": 4_000_000}

SRC = """\
from pymcu.hal.cpu import mpy_arch
from pymcu.types import uint8, ptr

O: ptr[uint8] = ptr(0x3F)
a = mpy_arch()
if a is None:
    O.value = 1
else:
    O.value = len(a)
"""


def build(tmp_path: Path, chip: str):
    src = tmp_path / "main.py"
    src.write_text(SRC)
    mir = tmp_path / "firmware.mir"
    out = subprocess.run(
        [str(PYMCUC), str(src), "--target", chip, "--freq", str(FREQ[chip]), "-I", str(STDLIB),
         "--emit-ir", str(mir)],
        capture_output=True, text=True)
    assert "[BUILD_OK]" in out.stdout, out.stdout + out.stderr
    return json.loads(mir.read_text())


def stored(mir) -> list[int]:
    main = next(f for f in mir["functions"] if f["name"] == "main")
    return [i["src"]["value"] for i in main["body"]
            if i["$t"] == "copy" and i["dst"]["$t"] == "mem" and i["src"]["$t"] == "const"]


@pytest.mark.parametrize("chip", ["atmega328p", "ch32v003", "pic16f877a"])
def test_a_part_without_an_mpy_loader_answers_none(tmp_path, chip):
    assert stored(build(tmp_path, chip)) == [1]


@pytest.mark.parametrize("chip,arch", [("rp2040", "armv6m"), ("rp2350", "armv7emsp")])
def test_the_rp_parts_name_their_arm_architecture(tmp_path, chip, arch):
    # The string is known at compile time: its length is what reaches the register.
    assert stored(build(tmp_path, chip)) == [len(arch)]
