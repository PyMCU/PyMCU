"""The ATmega32U4 HAL refuses what the die lacks and programs the pins the die has.

Each case compiles the smallest program through the public API with both front ends and
reads the `.mir` back with `json.load` (a JSON file on one very long line: never printed).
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


def _bits_set(tmp_path, source, target, py_parser, address):
    code, out, mir = _compile(tmp_path, source, target, py_parser)
    assert code == 0, out
    with open(mir) as f:
        functions = json.load(f)["functions"]
    return {n["bit"] for n in _walk(functions)
            if n.get("$t") == "bset" and n["target"].get("address") == address}


def _vectors(tmp_path, source, target, py_parser):
    code, out, mir = _compile(tmp_path, source, target, py_parser)
    assert code == 0, out
    with open(mir) as f:
        functions = json.load(f)["functions"]
    return sorted(fn["interruptVector"] for fn in functions if fn.get("isInterrupt"))


def _refused(tmp_path, source, target, py_parser, text):
    code, out, _ = _compile(tmp_path, source, target, py_parser)
    assert code != 0, "compiled without error"
    assert text in out, out


MAIN = "def main():\n{}    while True:\n        pass\n"

SPI = "from pymcu.hal.spi import SPI\n\n\n" + MAIN.format("    SPI()\n")
SPI_PERIPHERAL = "from pymcu.hal.spi import SPI\n\n\n" + MAIN.format("    SPI(SPI.PERIPHERAL)\n")

DDRB, PORTB = 0x24, 0x25


# SS, SCK, MOSI are outputs of the controller; MISO is an input and must not be touched.
# 328P: SS PB2, MOSI PB3, SCK PB5. 32U4 and 2560 (iom32u4.h, iomxx0_1.h): SS PB0, SCK PB1,
# MOSI PB2, MISO PB3.
@FRONTENDS
@pytest.mark.parametrize("chip,bits", [
    ("atmega328p", {2, 3, 5}), ("atmega32u4", {0, 1, 2}), ("atmega2560", {0, 1, 2})])
def test_the_spi_controller_drives_the_outputs_of_the_chip(tmp_path, chip, bits, py_parser):
    assert _bits_set(tmp_path, SPI, chip, py_parser, DDRB) == bits


@FRONTENDS
@pytest.mark.parametrize("chip,bit", [
    ("atmega328p", 4), ("atmega32u4", 3), ("atmega2560", 3)])
def test_the_spi_peripheral_drives_only_miso(tmp_path, chip, bit, py_parser):
    assert _bits_set(tmp_path, SPI_PERIPHERAL, chip, py_parser, DDRB) == {bit}


@FRONTENDS
@pytest.mark.parametrize("chip,bit", [
    ("atmega328p", 2), ("atmega32u4", 0), ("atmega2560", 0)])
def test_the_spi_chip_select_idles_high_on_ss(tmp_path, chip, bit, py_parser):
    assert _bits_set(tmp_path, SPI, chip, py_parser, PORTB) == {bit}


SERVO = "from pymcu.hal.servo import Servo\n\n\n" + MAIN.format(
    "    s = Servo(\"PB1\")\n    s.write(90)\n")


@FRONTENDS
@pytest.mark.parametrize("chip,text", [
    ("atmega32u4", "Servo: no implementation for the ATmega32U4"),
    ("atmega2560", "Servo: no implementation for this chip")])
def test_servo_is_refused_on_a_chip_without_an_implementation(tmp_path, chip, text, py_parser):
    _refused(tmp_path, SERVO, chip, py_parser, text)


@FRONTENDS
def test_servo_still_compiles_on_the_atmega328p(tmp_path, py_parser):
    assert _compile(tmp_path, SERVO, "atmega328p", py_parser)[0] == 0


TIMER2 = "from pymcu.hal.timer import Timer\n\n\n" + MAIN.format("    Timer(2, 64)\n")
TIMER2_IRQ = ("def on_irq():\n    pass\n\n\nfrom pymcu.hal.timer import Timer\n\n\n"
              + MAIN.format("    Timer(2, 64).irq(on_irq, 1)\n"))


@FRONTENDS
@pytest.mark.parametrize("source", [TIMER2, TIMER2_IRQ], ids=["init", "irq"])
def test_timer2_is_refused_on_the_atmega32u4(tmp_path, source, py_parser):
    _refused(tmp_path, source, "atmega32u4", py_parser, "the ATmega32U4 has no Timer2")


@FRONTENDS
@pytest.mark.parametrize("chip", ["atmega328p", "atmega2560"])
def test_timer2_still_compiles_where_the_chip_has_it(tmp_path, chip, py_parser):
    assert _compile(tmp_path, TIMER2, chip, py_parser)[0] == 0


def _pin_irq(pin):
    return ("def on_irq():\n    pass\n\n\nfrom pymcu.hal.gpio import Pin\n\n\n"
            + MAIN.format(f"    Pin(\"{pin}\", Pin.IN).irq(Pin.IRQ_FALLING, on_irq)\n"))


# INT0..INT3 are vectors 1..4 and INT6 is vector 7 in iom32u4.h; vectors 5 and 6 are
# reserved and the port E pins PE4 and PE5 do not exist on the die.
@FRONTENDS
@pytest.mark.parametrize("pin,vector", [("PD0", 1), ("PD1", 2), ("PD2", 3), ("PD3", 4), ("PE6", 7)])
def test_a_pin_irq_sits_at_the_vector_of_its_int_line(tmp_path, pin, vector, py_parser):
    assert _vectors(tmp_path, _pin_irq(pin), "atmega32u4", py_parser) == [2 * vector]


@FRONTENDS
@pytest.mark.parametrize("pin", ["PE4", "PE5"])
def test_a_pin_the_die_lacks_has_no_irq(tmp_path, pin, py_parser):
    # Pin("PE4") is refused earlier ("Unsupported Pin"), so the irq table is reached directly.
    source = ("def on_irq():\n    pass\n\n\n"
              "from pymcu.hal.avr.gpio.atmega32u4 import pin_irq_setup\n\n\n"
              + MAIN.format(f"    pin_irq_setup(\"{pin}\", 1, on_irq)\n"))
    code, out, _ = _compile(tmp_path, source, "atmega32u4", py_parser)
    assert code != 0, "compiled without error"
    assert "Pin IRQ not supported on ATmega32U4 for this pin" in out, out
