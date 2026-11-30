"""An AVR HAL that registers an interrupt handler registers it at the chip's own vector.

`compile_isr(handler, ADDR)` takes ADDR = 2 x the vector number of the chip, the `_vect_num`
of its avr-libc header. The shared HALs carried the ATmega328P's numbers and used them for
the ATmega32U4 and the ATmega2560 too, so `millis_init()` hung its handler at 0x20 (vector
16) on all three while the 32U4 and the 2560 take the Timer0 overflow at vector 23 (0x2E):
the interrupt fired into a different vector and the handler never ran.

Each case builds the smallest program that registers one handler through the public API,
compiles it to IR with both front ends, and reads `interruptVector` of the interrupt
functions back from the `.mir` (a JSON file on one very long line: only parsed, never
printed).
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

# Vector numbers from the avr-libc headers (avr/iom328p.h, avr/iom32u4.h, avr/iomxx0_1.h,
# the `_VECTOR(n)` of each name). The USART row is USART0_RX_vect on the 328P and the 2560
# and USART1_RX_vect on the 32U4, the one the 32U4 HAL drives.
VECTORS = {
    "timer2_compa": {"atmega328p": 7, "atmega2560": 13},
    "timer2_ovf": {"atmega328p": 9, "atmega2560": 15},
    "timer1_compa": {"atmega328p": 11, "atmega32u4": 17, "atmega2560": 17},
    "timer1_ovf": {"atmega328p": 13, "atmega32u4": 20, "atmega2560": 20},
    "timer0_compa": {"atmega328p": 14, "atmega32u4": 21, "atmega2560": 21},
    "timer0_ovf": {"atmega328p": 16, "atmega32u4": 23, "atmega2560": 23},
    "millis": {"atmega328p": 16, "atmega32u4": 23, "atmega2560": 23},
    "spi_stc": {"atmega328p": 17, "atmega32u4": 24, "atmega2560": 24},
    "uart_rx_irq": {"atmega328p": 18, "atmega32u4": 25, "atmega2560": 25},
    "uart_rx_buffered": {"atmega328p": 18, "atmega32u4": 25, "atmega2560": 25},
    "adc": {"atmega328p": 21, "atmega32u4": 29, "atmega2560": 29},
    "twi": {"atmega328p": 24, "atmega32u4": 36, "atmega2560": 39},
}

HANDLER = "def on_irq():\n    pass\n\n\n"


def _timer(n: int, mode: int) -> str:
    return (HANDLER + "from pymcu.hal.timer import Timer\n\n\ndef main():\n"
            f"    Timer({n}, 64).irq(on_irq, {mode})\n    while True:\n        pass\n")


def _main(imports: str, body: str) -> str:
    return (HANDLER + imports + "\n\n\ndef main():\n" + body + "    while True:\n        pass\n")


PROGRAMS = {
    "timer2_compa": _timer(2, 2),
    "timer2_ovf": _timer(2, 1),
    "timer1_compa": _timer(1, 2),
    "timer1_ovf": _timer(1, 1),
    "timer0_compa": _timer(0, 2),
    "timer0_ovf": _timer(0, 1),
    "millis": ("from pymcu.time import millis_init\n\n\ndef main():\n"
               "    millis_init()\n    while True:\n        pass\n"),
    "spi_stc": _main("from pymcu.hal.spi import SPI",
                     "    SPI(SPI.PERIPHERAL).irq(on_irq)\n"),
    "uart_rx_irq": _main("from pymcu.hal.uart import UART",
                         "    UART(9600).irq(on_irq)\n"),
    "uart_rx_buffered": ("from pymcu.hal.uart import UART\n\n\ndef main():\n"
                         "    UART(9600).start_buffered_rx()\n    while True:\n        pass\n"),
    "adc": _main("from pymcu.hal.adc import AnalogPin",
                 "    AnalogPin(0).irq(on_irq)\n"),
    "twi": _main("from pymcu.hal.i2c import I2C", "    I2C(0x42).irq(on_irq)\n"),
}

CASES = []
for _name, _per_chip in VECTORS.items():
    for _chip, _num in _per_chip.items():
        CASES.append(pytest.param(_name, _chip, _num, id=f"{_chip}-{_name}"))


def _vectors(tmp_path: Path, source: str, target: str, py_parser: bool):
    (tmp_path / "main.py").write_text(source)
    # Inherit the environment: a stripped one silently disables the CPython front end.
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
    assert proc.returncode == 0, (proc.stdout + proc.stderr)[-2000:]
    with open(mir) as f:
        functions = json.load(f)["functions"]
    return sorted(fn["interruptVector"] for fn in functions if fn.get("isInterrupt"))


@pytest.mark.parametrize("py_parser", [False, True], ids=["hand-written", "cpython"])
@pytest.mark.parametrize("name,chip,number", CASES)
def test_the_handler_sits_at_the_vector_of_the_chip(tmp_path, name, chip, number, py_parser):
    assert _vectors(tmp_path, PROGRAMS[name], chip, py_parser) == [2 * number]
