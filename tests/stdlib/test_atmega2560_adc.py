"""The ATmega2560 converter reads the input the program named.

Sixteen analog inputs behind a six-bit mux: MUX4:0 in ADMUX (0x7C) and MUX5 in bit 3 of
ADCSRB (0x7B). Each case builds one AnalogPin through the public API with both front ends
and reads the two registers back from the `.mir` with `json.load` (a JSON file on one very
long line: never printed). Channel n is PF<n> below eight and PK<n-8> from eight on, which
the Arduino Mega calls A<n> and numbers 54 + n.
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


ADMUX, ADCSRB, MUX5 = 0x7C, 0x7B, 3
AVCC = 0x40

PIN = "from pymcu.hal.adc import AnalogPin\n\n\ndef main():\n    AnalogPin({!r})\n    while True:\n        pass\n"

SPELLINGS = [
    (spelling, channel)
    for channel in range(16)
    for spelling in (f"PF{channel}" if channel < 8 else f"PK{channel - 8}",
                     f"A{channel}", 54 + channel, channel)
]


def _selected(tmp_path, channel, py_parser):
    """(MUX5, ADMUX) as the constructor leaves them."""
    code, out, mir = _compile(tmp_path, PIN.format(channel), "atmega2560", py_parser)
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
def test_the_bandgap_is_read_against_avcc(tmp_path, py_parser):
    assert _selected(tmp_path, "VBG", py_parser) == (False, AVCC | 0b11110)


@FRONTENDS
@pytest.mark.parametrize("channel", ["TEMP", "PC0", "PE0", 16, 70])
def test_a_source_the_part_does_not_have_is_refused(tmp_path, channel, py_parser):
    code, out, _ = _compile(tmp_path, PIN.format(channel), "atmega2560", py_parser)
    assert code != 0, "compiled without error"
    assert "CompileError" in out, out
