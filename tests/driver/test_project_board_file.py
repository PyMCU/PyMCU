# tests/driver/test_project_board_file.py
#
"""A project describes a board the driver does not know (issue #527).

Adding a board for a chip that was already supported meant editing tables in
the driver and a board file in each stdlib layer: three repositories for one
development board. boards/<name>.toml in the project carries the same facts,
and these tests pin that each consumer reads it: the chip and frequency, the
flash settings, and the pin names `import board` resolves.
"""

import json

import pytest
import tomlkit
from typer.testing import CliRunner

from src.driver.commands.build import _flash_limit
from src.driver.core.boards import board_module_source, flash_settings, local_board
from src.driver.core.project_config import apply_changes, describe
from src.driver.main import app

LEOSTICK = """\
chip      = "atmega32u4"
frequency = 16000000
label     = "Freetronics LeoStick"

[flash]
protocol      = "avr109"
baud          = 57600
maximum_size  = 28672
touch_1200bps = true
wait_for_port = true

[pins]
D13 = "PC7"
LED = "PC7"
"""


@pytest.fixture
def project(tmp_path):
    (tmp_path / "boards").mkdir()
    (tmp_path / "boards" / "leostick.toml").write_text(LEOSTICK)
    (tmp_path / "pyproject.toml").write_text('[tool.pymcu]\nboard = "leostick"\n')
    return tmp_path


class TestReadingTheFile:
    def test_a_project_without_one_has_nothing_to_say(self, tmp_path):
        assert local_board(tmp_path, "leostick") == {}
        assert local_board(tmp_path, None) == {}

    def test_the_file_is_found_under_either_spelling_of_the_name(self, project):
        (project / "boards" / "my_board.toml").write_text('chip = "attiny85"\n')
        assert local_board(project, "my-board")["chip"] == "attiny85"

    def test_a_file_that_names_no_chip_is_refused_by_name(self, project):
        (project / "boards" / "leostick.toml").write_text("frequency = 8000000\n")
        with pytest.raises(ValueError, match="leostick.toml.*must name its chip"):
            local_board(project, "leostick")

    def test_a_pin_that_is_not_a_name_and_a_string_is_refused(self, project):
        (project / "boards" / "leostick.toml").write_text(
            'chip = "atmega32u4"\n[pins]\n"13" = "PC7"\nLED = 13\n')
        with pytest.raises(ValueError, match=r"not valid: 13, LED"):
            local_board(project, "leostick")

    def test_a_misspelt_key_is_refused_instead_of_read_as_unset(self, project):
        (project / "boards" / "leostick.toml").write_text(
            'chip = "atmega32u4"\nfrecuency = 1\n[flash]\nprotocl = "avr109"\n')
        with pytest.raises(ValueError, match=r"unknown key frecuency, flash\.protocl"):
            local_board(project, "leostick")

    def test_broken_toml_names_the_file(self, project):
        (project / "boards" / "leostick.toml").write_text("chip = \n")
        with pytest.raises(ValueError, match="leostick.toml"):
            local_board(project, "leostick")


class TestWhatItDecides:
    def test_flash_settings_sit_between_the_drivers_and_the_projects(self, project):
        local = local_board(project, "leostick")
        merged = flash_settings("leostick", {"baud": 115200}, local)
        assert merged["protocol"] == "avr109"      # from the board file
        assert merged["baud"] == 115200            # [tool.pymcu.flash] wins
        assert merged["touch_1200bps"] is True

    def test_it_wins_over_a_board_the_driver_knows_by_that_name(self, project):
        (project / "boards" / "arduino_uno.toml").write_text(
            'chip = "atmega328p"\n[flash]\nmaximum_size = 30720\n')
        local = local_board(project, "arduino_uno")
        assert _flash_limit("arduino_uno", {}, "atmega328p", local) == 30720

    def test_the_pins_table_is_the_board_module(self, project):
        local = local_board(project, "leostick")
        assert board_module_source(local) == 'D13 = "PC7"\nLED = "PC7"\n'
        assert board_module_source({"chip": "attiny85"}) is None

    def test_under_circuitpython_it_carries_the_buses_whose_pins_it_names(self):
        local = {"pins": {"SCL": "PD0", "SDA": "PD1", "TX": "PD3"}}
        source = board_module_source(local, ["circuitpython"])
        scope = {}
        exec(source.replace("from busio import I2C as _board_i2c",
                            "_board_i2c = lambda *pins: pins"), scope)
        assert scope["I2C"]() == ("PD0", "PD1")
        assert "SPI" not in scope and "UART" not in scope
        assert "busio" not in board_module_source(local)

    def test_pymcu_boards_lists_it(self, project, monkeypatch):
        monkeypatch.chdir(project)
        result = CliRunner().invoke(app, ["boards", "--json"])
        listed = {b["name"]: b for b in json.loads(result.stdout)["boards"]}
        assert listed["leostick"]["chip"] == "atmega32u4"
        assert listed["leostick"]["group"] == "This project"

    def test_describe_resolves_chip_label_and_frequency_from_it(self, project):
        doc = tomlkit.parse((project / "pyproject.toml").read_text())
        info = describe(doc, project)
        assert info["chip"] == "atmega32u4"
        assert info["board_label"] == "Freetronics LeoStick"
        assert info["frequency"] == 16000000

    def test_the_config_editor_accepts_it_as_a_board(self, tmp_path, project):
        path = project / "pyproject.toml"
        path.write_text('[tool.pymcu]\ntarget = "atmega328p"\n')
        doc = tomlkit.parse(path.read_text())
        change = apply_changes(path, doc, board="leostick")
        assert change.ok, change
        assert doc["tool"]["pymcu"]["board"] == "leostick"
        assert doc["tool"]["pymcu"]["frequency"] == 16000000


def test_flash_takes_chip_and_settings_from_the_board_file(project, monkeypatch):
    class Programmer:
        def is_cached(self):
            return True

        def flash(self, hex_file, chip, *, port=None, baud=None, options=None):
            self.got = (chip, baud, options["protocol"], options["touch_1200bps"])

    prog = Programmer()
    (project / "dist").mkdir()
    (project / "dist" / "firmware.hex").write_bytes(b"\x00")
    monkeypatch.chdir(project)
    monkeypatch.setattr("src.driver.commands.flash.get_programmer",
                        lambda name, console: prog)
    result = CliRunner().invoke(app, ["flash"], catch_exceptions=False)
    assert result.exit_code == 0, result.output
    assert prog.got == ("atmega32u4", 57600, "avr109", True)


def test_build_takes_chip_frequency_and_pins_from_the_board_file(
    project, monkeypatch, mock_toolchain, mock_compiler, unwrapped
):
    pytest.importorskip("pymcu.toolchain.avr", reason="pymcu-avr not installed")
    from src.driver.core.compiler import PyMCUCompiler

    seen: dict = {}
    original = PyMCUCompiler.compile

    def spy(self, *args, **kwargs):
        seen["call"] = repr((args, kwargs))
        return original(self, *args, **kwargs)

    monkeypatch.setattr(PyMCUCompiler, "compile", spy)
    (project / "src").mkdir()
    (project / "src" / "main.py").write_text("def main(): pass\n")
    (project / "pyproject.toml").write_text(
        '[tool.pymcu]\nboard = "leostick"\nsources = "src"\nentry = "main.py"\n')
    monkeypatch.chdir(project)

    result = CliRunner().invoke(app, ["build"], catch_exceptions=False)

    assert "Unknown board" not in unwrapped(result.output)
    assert "atmega32u4" in seen["call"] and "16000000" in seen["call"]
    shim = (project / "dist" / "_generated" / "board.py").read_text()
    assert 'D13 = "PC7"\nLED = "PC7"\n' in shim


class TestBoardsTheDriverShipsAsFiles:
    """The same format, in src/driver/boards/: one file is one new board."""

    def test_the_leonardo_file_fills_every_table_the_commands_read(self):
        from src.driver.core.boards import (
            BOARD_CHIPS, BOARD_GROUPS, board_frequency, board_label)

        assert BOARD_CHIPS["arduino_leonardo"] == "atmega32u4"
        assert board_frequency("arduino_leonardo") == 16000000
        assert board_label("arduino_leonardo") == "Arduino Leonardo"
        assert "arduino_leonardo" in BOARD_GROUPS["Arduino"]
        assert flash_settings("arduino_leonardo") == flash_settings("arduino_micro")

    def test_its_pins_win_over_the_stdlibs_native_board_module(
        self, tmp_path, monkeypatch, mock_toolchain, mock_compiler
    ):
        # pymcu/boards/arduino_leonardo.py has LED_BUILTIN and no LED, which is
        # the name a CircuitPython program asks for.
        pytest.importorskip("pymcu.toolchain.avr", reason="pymcu-avr not installed")
        (tmp_path / "src").mkdir()
        (tmp_path / "src" / "main.py").write_text("def main(): pass\n")
        (tmp_path / "pyproject.toml").write_text(
            '[tool.pymcu]\nboard = "arduino_leonardo"\nsources = "src"\nentry = "main.py"\n')
        monkeypatch.chdir(tmp_path)

        CliRunner().invoke(app, ["build"], catch_exceptions=False)

        shim = (tmp_path / "dist" / "_generated" / "board.py").read_text()
        assert 'LED = "PC7"\n' in shim and 'D13 = "PC7"\n' in shim
