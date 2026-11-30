# tests/driver/test_the_flash_table_follows_the_chip_files.py
#
"""The driver's flash sizes are a copy; this keeps the copy honest.

A chip states its flash once, as FLASH_SIZE in lib/src/pymcu/chips/<chip>.py,
which is what reaches the compiler through device_info(). build.FLASH_SIZES
repeats the number for the size report and the capacity gate. A chip added to
one and not the other builds with no gate at all, and one whose two numbers
differ reports a percentage of the wrong total.

The RP parts are absent from the comparison on purpose: their flash is an
external chip, a fact of the board, and the chip file does not state one.
The PIC parts are absent from FLASH_SIZES on purpose: a PIC HEX file carries
configuration words at high addresses, so its byte count is not program size.
"""

import re
from pathlib import Path

from src.driver.commands.build import FLASH_SIZES

CHIPS_DIR = Path(__file__).resolve().parents[2] / "lib" / "src" / "pymcu" / "chips"
BOARD_FLASH_PARTS = {"rp2040", "rp2350"}


def _declared() -> dict[str, int]:
    out = {}
    for path in CHIPS_DIR.glob("*.py"):
        match = re.search(r"^FLASH_SIZE\s*=\s*(\w+)", path.read_text(), re.M)
        if match and not path.stem.startswith("pic"):
            out[path.stem] = int(match.group(1), 0)
    return out


def test_every_chip_file_and_the_table_state_the_same_flash():
    declared = _declared()
    assert declared, f"no chip files found under {CHIPS_DIR}"
    table = {c: n for c, n in FLASH_SIZES.items() if c not in BOARD_FLASH_PARTS}
    assert table == declared
