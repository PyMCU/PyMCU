# -----------------------------------------------------------------------------
# PyMCU CLI Driver
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
#
# -----------------------------------------------------------------------------
# SAFETY WARNING / HIGH RISK ACTIVITIES:
# THE SOFTWARE IS NOT DESIGNED, MANUFACTURED, OR INTENDED FOR USE IN HAZARDOUS
# ENVIRONMENTS REQUIRING FAIL-SAFE PERFORMANCE, SUCH AS IN THE OPERATION OF
# NUCLEAR FACILITIES, AIRCRAFT NAVIGATION OR COMMUNICATION SYSTEMS, AIR
# TRAFFIC CONTROL, DIRECT LIFE SUPPORT MACHINES, OR WEAPONS SYSTEMS.
# -----------------------------------------------------------------------------

import difflib
import tomllib
from pathlib import Path

# Canonical mapping from well-known board names to chip identifiers.
# Extension packages may supplement this at build time via board_chips.py.
# Both `build` and `flash` commands import from here to avoid drift.
BOARD_CHIPS: dict[str, str] = {
    # Arduino AVR boards
    "arduino_uno":   "atmega328p",
    "arduino_nano":  "atmega328p",
    "arduino_mega":  "atmega2560",
    "arduino_micro": "atmega32u4",
    # ATtiny named dev boards
    "digispark":          "attiny85",
    "adafruit_trinket":   "attiny85",
    # ATtiny bare chips -- 8-pin (PB0-PB5)
    "attiny85":  "attiny85",
    "attiny45":  "attiny45",
    "attiny25":  "attiny25",
    "attiny13":  "attiny13",
    "attiny13a": "attiny13a",
    # ATtiny bare chips -- 14-pin (PA0-PA7 + PB0-PB2)
    "attiny84":  "attiny84",
    "attiny44":  "attiny44",
    "attiny24":  "attiny24",
    # ATtiny bare chips -- 20-pin (PD0-PD6 + PB0-PB7)
    "attiny2313":  "attiny2313",
    "attiny4313":  "attiny4313",
    # RP2040 (ARM Cortex-M0+) boards
    "raspberry_pi_pico": "rp2040",
    "pico":              "rp2040",
    "adafruit_feather_rp2040": "rp2040",
    # The W boards are the same MCU with a CYW43439 beside it, so they resolve to the
    # same chip. This table cannot tell them apart and does not have to any more: the
    # board name now survives into __CHIP__.board, and lib/src/pymcu/hal/wifi.py reads
    # it to refuse a board that has no radio.
    #
    # SO ADDING A BOARD WITH A RADIO HERE IS HALF THE CHANGE. The other half is the
    # whitelist in lib/src/pymcu/hal/wifi.py, and a board added here and not there is
    # refused WiFi with a message that reads like a bug in the HAL.
    #
    # You do not have to remember that. tests/driver/
    # test_the_wifi_whitelist_follows_the_board_table.py compares the two lists and
    # fails naming the board. The comment is here for the why; the test is the what.
    #
    # Note there is nothing to canonicalise: resolve_chip_for_board is a dict lookup,
    # so whatever spelling the user wrote is the spelling the HAL compares against.
    # That is why the whitelist lists all four W spellings rather than one.
    "raspberry_pi_pico_w": "rp2040",
    "pico_w":              "rp2040",
    "rp2040":            "rp2040",
    # RP2350 (ARM Cortex-M33) boards
    "raspberry_pi_pico2": "rp2350",
    "pico2":              "rp2350",
    "raspberry_pi_pico2_w": "rp2350",
    "pico2_w":              "rp2350",
    "rp2350":             "rp2350",
}


# Default CPU frequencies by board name.  Boards not listed here fall back to
# default_frequency(chip) -- 8 MHz for the ATtinys running off their internal RC
# oscillator, 125/150 MHz for the RP2040/RP2350.  The digispark/trinket ship a
# 16.5 MHz crystal used by V-USB, so they get their own entry.
BOARD_FREQUENCIES: dict[str, int] = {
    "arduino_uno":      16_000_000,
    "arduino_nano":     16_000_000,
    "arduino_mega":     16_000_000,
    "arduino_micro":    16_000_000,
    "digispark":        16_500_000,
    "adafruit_trinket": 16_500_000,
}


BOARD_GROUPS: dict[str, list[str]] = {
    "Arduino": ["arduino_uno", "arduino_nano", "arduino_mega", "arduino_micro"],
    "Raspberry Pi": ["raspberry_pi_pico", "raspberry_pi_pico_w",
                     "raspberry_pi_pico2", "raspberry_pi_pico2_w"],
    "Adafruit": ["adafruit_trinket", "adafruit_feather_rp2040"],
    "Digispark": ["digispark"],
    "ATtiny 8-pin (bare chip)":  ["attiny85",  "attiny45",  "attiny25",  "attiny13", "attiny13a"],
    "ATtiny 14-pin (bare chip)": ["attiny84",  "attiny44",  "attiny24"],
    "ATtiny 20-pin (bare chip)": ["attiny2313", "attiny4313"],
}


# The name on the box, for anything a person reads. `arduino_uno` is a key --
# it belongs in pyproject.toml and on the command line, not in a sentence.
BOARD_LABELS: dict[str, str] = {
    "arduino_uno":        "Arduino Uno Rev3",
    "arduino_nano":       "Arduino Nano",
    "arduino_mega":       "Arduino Mega 2560 Rev3",
    "arduino_micro":      "Arduino Micro",
    "digispark":          "Digispark",
    "adafruit_trinket":   "Adafruit Trinket 5V",
    "adafruit_feather_rp2040": "Adafruit Feather RP2040",
    "raspberry_pi_pico":  "Raspberry Pi Pico",
    "raspberry_pi_pico2": "Raspberry Pi Pico 2",
    "pico":               "Raspberry Pi Pico",
    "pico2":              "Raspberry Pi Pico 2",
    "raspberry_pi_pico_w":  "Raspberry Pi Pico W",
    "raspberry_pi_pico2_w": "Raspberry Pi Pico 2 W",
    "pico_w":               "Raspberry Pi Pico W",
    "pico2_w":              "Raspberry Pi Pico 2 W",
}

# What `pymcu flash` has to know about a board that its chip does not say: which
# bootloader answers, at what speed, how to wake it, and how much flash is left
# once the bootloader has taken its share. The values are the `upload.*` entries
# of Arduino's boards.txt. A project overrides any of them, or describes a board
# that is not listed here, with the same keys under [tool.pymcu.flash].
#
#   protocol       avrdude programmer id (-c). Default "arduino".
#   baud           upload speed (-b). Default 115200.
#   maximum_size   bytes of flash the application may use. Default: the whole chip.
#   touch_1200bps  open the port at 1200 baud first, which asks a USB-native
#                  board (ATmega32U4) to reboot into its bootloader.
#   wait_for_port  the bootloader shows up as a new serial port: wait for it.
#   extra_args     list of arguments appended to the programmer's command line.
BOARD_FLASH: dict[str, dict] = {
    "arduino_uno":      {"maximum_size": 32256},
    "arduino_nano":     {"maximum_size": 30720},
    "arduino_mega":     {"protocol": "wiring", "maximum_size": 253952},
    # Caterina bootloader; an Arduino Leonardo takes these same five values.
    "arduino_micro":    {"protocol": "avr109", "baud": 57600, "maximum_size": 28672,
                         "touch_1200bps": True, "wait_for_port": True},
}

FLASH_KEYS = ("protocol", "baud", "maximum_size", "touch_1200bps",
              "wait_for_port", "extra_args")
BOARD_FILE_KEYS = {"chip", "frequency", "label", "group", "flash", "pins"}


def flash_settings(board: str | None, project_flash: dict | None = None,
                   local: dict | None = None) -> dict:
    """The board's flash settings with the project's [tool.pymcu.flash] on top.

    [local] is the project's own definition of the board (see local_board); its
    [flash] table sits between the two.
    """
    key = str(board or "").replace("-", "_")
    merged = dict(BOARD_FLASH.get(key, {}))
    for layer in ((local or {}).get("flash"), project_flash):
        for name in FLASH_KEYS:
            if layer and name in layer:
                merged[name] = layer[name]
    return merged


def local_board(root: Path, board: str | None) -> dict:
    """The project's own definition of [board], or {} when it has none.

    A board whose chip is supported needs no change to the driver or to a
    stdlib layer: the project describes it in boards/<board>.toml.

        chip      = "atmega32u4"     # required
        frequency = 16000000         # optional; the chip's default otherwise
        label     = "Leostick"       # optional; the name on the box

        [flash]                      # optional; the keys of BOARD_FLASH
        protocol = "avr109"

        [pins]                       # optional; becomes the `board` module
        LED = "PC7"

    A file here wins over a board of the same name the driver or a layer knows.
    """
    if not board:
        return {}
    path = Path(root) / "boards" / f"{str(board).replace('-', '_')}.toml"
    if not path.is_file():
        return {}
    return _read_board_file(path)


def _read_board_file(path: Path) -> dict:
    try:
        data = tomllib.loads(path.read_text(encoding="utf-8"))
    except tomllib.TOMLDecodeError as exc:
        raise ValueError(f"{path}: {exc}") from None
    if not isinstance(data.get("chip"), str) or not data["chip"]:
        raise ValueError(f'{path}: a board file must name its chip, e.g. chip = "atmega328p"')
    # A misspelt key would otherwise be read as "not set" and the board would
    # flash with the defaults of an Uno.
    flash = data.get("flash", {})
    unknown = sorted(set(data) - BOARD_FILE_KEYS) + sorted(
        f"flash.{name}" for name in set(flash) - set(FLASH_KEYS))
    if unknown:
        raise ValueError(
            f"{path}: unknown key {', '.join(unknown)}. A board file takes "
            f"{', '.join(sorted(BOARD_FILE_KEYS))}; [flash] takes {', '.join(FLASH_KEYS)}"
        )
    pins = data.get("pins", {})
    bad = [n for n, v in pins.items() if not n.isidentifier() or not isinstance(v, str)]
    if bad:
        raise ValueError(
            f"{path}: [pins] maps a Python name to a pin name such as \"PB5\"; "
            f"not valid: {', '.join(bad)}"
        )
    return data


# CircuitPython programs reach the default buses through board.I2C(), board.SPI()
# and board.UART(). The layer's own board files define them by hand; a board
# described by a [pins] table gets each one whose pins it names.
_BUS_HELPERS = (
    ("I2C", ("SCL", "SDA"), "(SCL, SDA)"),
    ("SPI", ("SCK", "MOSI", "MISO"), "(SCK, MOSI, MISO)"),
    ("UART", ("TX", "RX"), "(TX, RX, baudrate=9600, receiver_buffer_size=1)"),
)


def board_module_source(local: dict, flavors: list[str] | tuple = ()) -> str | None:
    """The `board` module a board's [pins] table stands for, or None.

    Under the CircuitPython layer ([flavors]) it also carries board.I2C(),
    board.SPI() and board.UART().
    """
    pins = local.get("pins")
    if not pins:
        return None
    source = "".join(f'{name} = "{pin}"\n' for name, pin in pins.items())
    if "circuitpython" in flavors:
        for bus, needs, args in _BUS_HELPERS:
            if all(name in pins for name in needs):
                source += (f"from busio import {bus} as _board_{bus.lower()}\n"
                           f"def {bus}():\n    return _board_{bus.lower()}{args}\n")
    return source


# Silkscreen capitalisation. Nobody writes "atmega328p" on a datasheet, and a
# rule that lowercases everything after "AT" would still get ATmega32U4 wrong.
CHIP_LABELS: dict[str, str] = {
    "atmega328p": "ATmega328P", "atmega328": "ATmega328",
    "atmega168p": "ATmega168P", "atmega168": "ATmega168",
    "atmega88p": "ATmega88P", "atmega88": "ATmega88",
    "atmega48p": "ATmega48P", "atmega48": "ATmega48",
    "atmega2560": "ATmega2560", "atmega32u4": "ATmega32U4",
    "attiny85": "ATtiny85", "attiny45": "ATtiny45", "attiny25": "ATtiny25",
    "attiny84": "ATtiny84", "attiny44": "ATtiny44", "attiny24": "ATtiny24",
    "attiny13": "ATtiny13", "attiny13a": "ATtiny13A",
    "attiny2313": "ATtiny2313", "attiny4313": "ATtiny4313",
    "rp2040": "RP2040", "rp2350": "RP2350",
    "pic16f877a": "PIC16F877A", "pic16f84a": "PIC16F84A",
    "pic16f18877": "PIC16F18877", "pic18f45k50": "PIC18F45K50",
    "pic10f200": "PIC10F200", "pic12f508": "PIC12F508",
    "ch32v003": "CH32V003", "ch32v203": "CH32V203",
}


# Boards the driver ships as files, in the format local_board() documents plus
# an optional `group` for the `pymcu new` picker. A new board for a supported
# chip is one file in this directory. The tables above predate the format and
# are filled in from it, so every reader of them sees both kinds alike.
BOARD_FILES_DIR = Path(__file__).resolve().parent.parent / "boards"
BOARD_PINS: dict[str, dict] = {}

for _path in sorted(BOARD_FILES_DIR.glob("*.toml")):
    _data = _read_board_file(_path)
    BOARD_CHIPS[_path.stem] = _data["chip"]
    BOARD_PINS[_path.stem] = _data
    for _table, _key in ((BOARD_FREQUENCIES, "frequency"), (BOARD_LABELS, "label"),
                         (BOARD_FLASH, "flash")):
        if _key in _data:
            _table[_path.stem] = _data[_key]
    if "group" in _data:
        BOARD_GROUPS.setdefault(_data["group"], []).append(_path.stem)


def board_label(board: str, local: dict | None = None) -> str:
    """The product name for *board*, or the key itself if we have none."""
    return (local or {}).get("label") or BOARD_LABELS.get(board, board)


def chip_label(chip: str) -> str:
    """The part number as the vendor writes it, or the identifier unchanged."""
    return CHIP_LABELS.get(chip.lower(), chip)


def load_extension_board_chips(flavor: str) -> dict[str, str]:
    """
    BOARD_CHIPS supplied by the pymcu_<flavor> compat package, or {}.

    Returns empty rather than raising: a flavor that is not installed, or one
    that ships no board_chips.py, is a normal situation for every caller.
    """
    try:
        import importlib

        mod = importlib.import_module(f"pymcu_{flavor}.board_chips")
        return dict(getattr(mod, "BOARD_CHIPS", {}))
    except Exception:
        return {}


def extension_board_chips(flavors: list[str]) -> dict[str, str]:
    """Merge the board tables of several flavors, later ones winning."""
    merged: dict[str, str] = {}
    for flavor in flavors:
        merged.update(load_extension_board_chips(flavor))
    return merged


def resolve_chip_for_board(board: str, extra: dict[str, str]) -> str | None:
    """Return the chip name for *board*, checking extension-supplied entries first."""
    return extra.get(board) or BOARD_CHIPS.get(board)


def suggest_boards(board: str, extra: dict[str, str] | None = None) -> list[str]:
    """
    Board names close to *board*, best first, for a message that has just refused it.

    A substring match is tried first because the misses people write are short forms of the
    real name: `uno` for `arduino_uno`, `mega` for `arduino_mega`. difflib finds none of those
    at a cutoff worth using -- `uno` against `arduino_uno` scores 0.43 -- and it does find the
    slips a substring rule cannot, `rp2400` for `rp2040`. So both, in that order.
    """
    known = sorted(set(BOARD_CHIPS) | set(extra or {}))
    typed = board.strip().lower()
    if not typed:
        return []

    # Shortest first among the substring matches: `arduino` matches four boards and the one
    # with the least left over is the likeliest completion, where alphabetical order would
    # have put `arduino_uno` last and the cap would have dropped it.
    contained = sorted((name for name in known if typed in name or name in typed),
                       key=lambda name: (len(name), name))
    close = [name for name in difflib.get_close_matches(typed, known, n=3, cutoff=0.6)
             if name not in contained]
    return (contained + close)[:3]


def default_toolchain(chip: str) -> str:
    """Return the toolchain name for a given chip without requiring plugins installed."""
    chip_lower = chip.lower()
    if chip_lower.startswith("at"):
        return "avr"
    if chip_lower in ("rp2040", "rp2350"):
        return "rp2040"
    if chip_lower.startswith("pic"):
        return "gputils"
    if chip_lower.startswith("ch32v"):
        return "riscv"
    return "avr"


def default_programmer(chip: str) -> str:
    """Return the default programmer name for a given chip identifier."""
    chip_lower = chip.lower()
    if chip_lower.startswith("at"):
        return "avrdude"
    if chip_lower in ("rp2040", "rp2350"):
        return "rp2040"
    if chip_lower.startswith("ch32v"):
        return "wch-link"
    return "pk2cmd"


def default_frequency(chip: str) -> int:
    """Return the clock a chip runs at by default, in Hz.

    Used to scaffold [tool.pymcu].frequency for boards without an explicit
    BOARD_FREQUENCIES entry.  The RP values match the clk_sys the RP HAL
    assumes (see lib/src/pymcu/hal/rp2040/pwm.py and rp2350/clocks.py).
    """
    chip_lower = chip.lower()
    if chip_lower == "rp2040":
        return 125_000_000
    if chip_lower == "rp2350":
        return 150_000_000
    if chip_lower.startswith("pic"):
        return 4_000_000
    if chip_lower.startswith("ch32v2") or chip_lower.startswith("ch32v3"):
        # HSI 8 MHz through the PLL up to the V203's maximum.
        return 144_000_000
    if chip_lower.startswith("ch32v"):
        # HSI 24 MHz through the PLL, which is what the chip file assumes.
        return 48_000_000
    return 8_000_000


def board_frequency(board: str) -> int:
    """Return the scaffold frequency for a board name, in Hz."""
    if board in BOARD_FREQUENCIES:
        return BOARD_FREQUENCIES[board]
    return default_frequency(BOARD_CHIPS.get(board, ""))


def firmware_artifacts(chip: str) -> tuple[str, ...]:
    """Return the dist/ firmware filenames a chip can be flashed from.

    Most preferred first.  AVR and PIC ship Intel HEX; the RP targets ship a
    flat flash image (and a .uf2 when the toolchain produced one).
    """
    chip_lower = chip.lower()
    if chip_lower in ("rp2040", "rp2350"):
        return ("firmware.uf2", "firmware.bin")
    if chip_lower.startswith("ch32v"):
        return ("firmware.bin", "firmware.hex")
    return ("firmware.hex",)
