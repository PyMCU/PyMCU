"""PWM names the pin the chip really carries each timer channel on.

The timer registers are the same on the ATmega328P, ATmega32U4 and ATmega2560; the pin that
reaches each compare output is not. Each case builds a PWM through the public API with both
front ends and reads the DDR bit set and the compare register written back from the `.mir`
with `json.load` (a JSON file on one very long line: never printed). Pin to channel is from
the datasheets (iom328p.h, iom32u4.h, iomxx0_1.h).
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

FRONTENDS = pytest.mark.parametrize(
    "py_parser", [False, True], ids=["hand-written", "cpython"])


def _compile(tmp_path: Path, source: str, target: str, py_parser: bool):
    (tmp_path / "main.py").write_text(source)
    env = dict(os.environ)
    if py_parser:
        env["PYMCU_PY_PARSER"] = "1"
    else:
        env.pop("PYMCU_PY_PARSER", None)
    mir = tmp_path / "firmware.mir"
    proc = subprocess.run(
        [str(PYMCUC), str(tmp_path / "main.py"), "--target", target,
         "-I", str(tmp_path), "-I", str(STDLIB), "--emit-ir", str(mir)],
        capture_output=True, text=True, env=env)
    return proc.returncode, (proc.stdout + proc.stderr)[-2000:], mir


def _walk(node):
    if isinstance(node, dict):
        yield node
        for value in node.values():
            yield from _walk(value)
    elif isinstance(node, list):
        for value in node:
            yield from _walk(value)



OCR0A, OCR0B, OCR1AL, OCR1BL, OCR2A, OCR2B = 0x47, 0x48, 0x88, 0x8A, 0xB3, 0xB4
DDRB, DDRD, DDRG, DDRH = 0x24, 0x2A, 0x33, 0x101

# chip -> (pin, DDR address, DDR bit, compare register)
PINS = {
    "atmega328p": [("PD6", DDRD, 6, OCR0A), ("PD5", DDRD, 5, OCR0B), ("PB1", DDRB, 1, OCR1AL),
                   ("PB2", DDRB, 2, OCR1BL), ("PB3", DDRB, 3, OCR2A), ("PD3", DDRD, 3, OCR2B)],
    "atmega32u4": [("PB7", DDRB, 7, OCR0A), ("PD0", DDRD, 0, OCR0B), ("PB5", DDRB, 5, OCR1AL),
                   ("PB6", DDRB, 6, OCR1BL)],
    "atmega2560": [("PB7", DDRB, 7, OCR0A), ("PG5", DDRG, 5, OCR0B), ("PB5", DDRB, 5, OCR1AL),
                   ("PB6", DDRB, 6, OCR1BL), ("PB4", DDRB, 4, OCR2A), ("PH6", DDRH, 6, OCR2B)],
}
CASES = [(chip, *row) for chip, rows in PINS.items() for row in rows]
IDS = [f"{c}-{p}" for c, p, *_ in CASES]

PWM = ("from pymcu.hal.pwm import PWM\n\n\ndef main():\n"
       "    PWM({!r}{})\n    while True:\n        pass\n")


def _nodes(tmp_path, pin, chip, py_parser, extra=""):
    code, out, mir = _compile(tmp_path, PWM.format(pin, extra), chip, py_parser)
    assert code == 0, out
    with open(mir) as f:
        return list(_walk(json.load(f)["functions"]))


def _bset_ddr(nodes, address):
    return {n["bit"] for n in nodes
            if n.get("$t") == "bset" and n["target"].get("address") == address}


@FRONTENDS
@pytest.mark.parametrize("chip,pin,ddr,bit,ocr", CASES, ids=IDS)
def test_a_pin_sets_its_own_ddr_bit_and_writes_its_own_compare_register(
        tmp_path, chip, pin, ddr, bit, ocr, py_parser):
    nodes = _nodes(tmp_path, pin, chip, py_parser, ", 100")
    assert _bset_ddr(nodes, ddr) == {bit}
    written = {n["dst"]["address"] for n in nodes
               if n.get("$t") == "copy" and isinstance(n.get("dst"), dict)
               and n["dst"].get("address") in (OCR0A, OCR0B, OCR1AL, OCR1BL, OCR2A, OCR2B)}
    assert written == {ocr}


@FRONTENDS
@pytest.mark.parametrize("chip,pin", [
    ("atmega32u4", "PD6"), ("atmega32u4", "PB3"), ("atmega32u4", "PD5"), ("atmega32u4", "PB1"),
    ("atmega2560", "PD6"), ("atmega2560", "PD5"), ("atmega2560", "PB1"), ("atmega2560", "PB3"),
    ("atmega328p", "PB7"), ("atmega328p", "PB5"), ("atmega328p", "PG5")])
def test_a_pin_the_chip_does_not_carry_is_refused_with_the_chips_pins(
        tmp_path, chip, pin, py_parser):
    code, out, _ = _compile(tmp_path, PWM.format(pin, ", 100"), chip, py_parser)
    assert code != 0, "compiled without error"
    assert "CompileError" in out and "unsupported pin" in out, out
    for good, *_ in PINS[chip]:
        assert good in out, (good, out)


@FRONTENDS
def test_the_exact_frequency_timer1_path_works_on_pb5_of_the_atmega32u4(tmp_path, py_parser):
    nodes = _nodes(tmp_path, "PB5", "atmega32u4", py_parser, ", freq=50")
    assert _bset_ddr(nodes, DDRB) == {5}
    # Mode 14 (fast PWM, TOP = ICR1): the period register is written and WGM13:12 are set
    # in TCCR1B. At 4 MHz, 50 Hz is a /1 divider and a TOP of 79 999 does not fit, so /8.
    top = [n for n in nodes if n.get("$t") == "copy" and isinstance(n.get("dst"), dict)
           and n["dst"].get("address") == 0x86]
    assert top, "ICR1 was never written"
    tccr1b = [n["src"]["value"] for n in nodes
              if n.get("$t") == "copy" and isinstance(n.get("dst"), dict)
              and n["dst"].get("address") == 0x81 and isinstance(n.get("src"), dict)
              and "value" in n["src"]]
    assert tccr1b and all(v & 0x18 == 0x18 for v in tccr1b), tccr1b
