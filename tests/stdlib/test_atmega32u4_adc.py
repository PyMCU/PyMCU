"""The ATmega32U4 converter reads the input the program named.

The part has twelve analog inputs behind a six-bit mux: MUX4:0 in ADMUX (0x7C) and MUX5 in
bit 5 of ADCSRB (0x7B). Each case builds one AnalogPin through the public API with both
front ends and reads the two registers back from the `.mir` with `json.load` (a JSON file
on one very long line: never printed). The expected mux values are datasheet table 24-4
and the Arduino names are the Leonardo variant's analog_pin_to_channel table.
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


ADMUX, ADCSRB, MUX5 = 0x7C, 0x7B, 5
AVCC, INTERNAL_2V56 = 0x40, 0xC0

PIN = "from pymcu.hal.adc import AnalogPin\n\n\ndef main():\n    AnalogPin({!r})\n    while True:\n        pass\n"

# (register name, Arduino name, Arduino board number, converter channel)
INPUTS = [
    ("PF7", "A0", 18, 7), ("PF6", "A1", 19, 6), ("PF5", "A2", 20, 5), ("PF4", "A3", 21, 4),
    ("PF1", "A4", 22, 1), ("PF0", "A5", 23, 0), ("PD4", "A6", 24, 8), ("PD7", "A7", 25, 10),
    ("PB4", "A8", 26, 11), ("PB5", "A9", 27, 12), ("PB6", "A10", 28, 13), ("PD6", "A11", 29, 9),
]
SPELLINGS = [(spelling, row[3]) for row in INPUTS for spelling in row]


def _selected(tmp_path, channel, py_parser):
    """(MUX5, ADMUX) as the constructor leaves them."""
    code, out, mir = _compile(tmp_path, PIN.format(channel), "atmega32u4", py_parser)
    assert code == 0, out
    with open(mir) as f:
        nodes = list(_walk(json.load(f)["functions"]))
    mux5 = [n["$t"] == "bset" for n in nodes
            if n.get("$t") in ("bset", "bclr") and n["target"].get("address") == ADCSRB
            and n["bit"] == MUX5]
    admux = [n["src"]["value"] for n in nodes
             if n.get("$t") == "copy" and isinstance(n.get("dst"), dict)
             and n["dst"].get("address") == ADMUX]
    assert len(mux5) == 1 and len(admux) == 1, (mux5, admux)
    return mux5[0], admux[0]


@FRONTENDS
@pytest.mark.parametrize("spelling,channel", SPELLINGS, ids=[str(s) for s, _ in SPELLINGS])
def test_every_spelling_of_an_input_selects_its_channel(tmp_path, spelling, channel, py_parser):
    assert _selected(tmp_path, spelling, py_parser) == (channel >= 8, AVCC | (channel & 7))


@FRONTENDS
def test_the_temperature_sensor_is_read_against_the_internal_reference(tmp_path, py_parser):
    assert _selected(tmp_path, "TEMP", py_parser) == (True, INTERNAL_2V56 | 0b00111)


@FRONTENDS
def test_the_bandgap_is_read_against_avcc(tmp_path, py_parser):
    assert _selected(tmp_path, "VBG", py_parser) == (False, AVCC | 0b11110)


@FRONTENDS
@pytest.mark.parametrize("channel", ["PC6", "PC0", 2, 3, 14])
def test_a_pin_without_a_channel_is_refused(tmp_path, channel, py_parser):
    code, out, _ = _compile(tmp_path, PIN.format(channel), "atmega32u4", py_parser)
    assert code != 0, "compiled without error"
    assert "CompileError" in out, out
