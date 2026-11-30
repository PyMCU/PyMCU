# tests/driver/test_board_flash_settings.py
#
"""A board carries what `pymcu flash` needs beyond its chip (issue #527).

The avrdude command line was built from three values and a fixed `-c arduino`,
which no ATmega32U4 board answers to. These tests pin the command that is
built, the settings a board and a project contribute to it, and the wait for a
bootloader that comes back on a different serial port.
"""

from pathlib import Path
from unittest.mock import patch

import pytest
from rich.console import Console
from typer.testing import CliRunner

from src.driver.commands.build import _flash_limit
from src.driver.core import serial_port
from src.driver.core.boards import flash_settings
from src.driver.main import app
from src.driver.programmers.avrdude import AvrdudeProgrammer as Avrdude


@pytest.fixture
def avrdude_cmd(monkeypatch):
    """Run Avrdude.flash() with the binary stubbed; return the argv it built."""
    ran: list[list[str]] = []
    monkeypatch.setattr(Avrdude, "is_cached", lambda self: True)
    monkeypatch.setattr(Avrdude, "_get_binary", lambda self: Path("avrdude"))
    monkeypatch.setattr(Avrdude, "find_system_avrdude", lambda self: Path("avrdude"))
    monkeypatch.setattr("src.driver.programmers.avrdude.subprocess.run",
                        lambda cmd, check: ran.append(cmd))
    monkeypatch.setattr("src.driver.programmers.avrdude.time.sleep", lambda s: None)

    def run(chip, **kwargs):
        Avrdude(Console(quiet=True)).flash(Path("firmware.hex"), chip, **kwargs)
        return ran[-1][1:]

    return run


class TestAvrdudeCommandLine:
    def test_no_options_is_the_uno_command_it_always_was(self, avrdude_cmd):
        assert avrdude_cmd("atmega328p", port="/dev/ttyACM0") == [
            "-p", "m328p", "-c", "arduino", "-P", "/dev/ttyACM0", "-b", "115200",
            "-D", "-U", "flash:w:firmware.hex:i",
        ]

    def test_protocol_and_baud_come_from_the_settings(self, avrdude_cmd):
        cmd = avrdude_cmd("atmega2560", port="/dev/ttyACM0", baud=57600,
                          options={"protocol": "wiring"})
        assert cmd[:8] == ["-p", "m2560", "-c", "wiring", "-P", "/dev/ttyACM0",
                           "-b", "57600"]

    def test_a_usb_programmer_takes_no_port_and_erases_the_chip(self, avrdude_cmd):
        # No port is connected and none is asked for; -D would leave an ISP
        # write on top of whatever the chip held.
        with patch.object(Avrdude, "candidate_ports", return_value=[]):
            cmd = avrdude_cmd("atmega328p", options={"protocol": "usbasp"})
        assert cmd == ["-p", "m328p", "-c", "usbasp", "-U", "flash:w:firmware.hex:i"]

    def test_extra_args_reach_the_command(self, avrdude_cmd):
        cmd = avrdude_cmd("atmega328p", port="/dev/ttyACM0",
                          options={"extra_args": ["-V", "-x", "foo"]})
        assert cmd[-5:-2] == ["-V", "-x", "foo"]


class TestBootloaderPort:
    def test_touch_then_upload_on_the_port_the_bootloader_comes_back_on(
        self, avrdude_cmd, monkeypatch
    ):
        touched: list[str] = []
        monkeypatch.setattr(serial_port, "touch_1200bps", touched.append)
        monkeypatch.setattr(serial_port, "wait_for_new_port",
                            lambda before, original: "/dev/ttyACM1")
        with patch.object(Avrdude, "candidate_ports", return_value=["/dev/ttyACM0"]):
            cmd = avrdude_cmd("atmega32u4", port="/dev/ttyACM0", baud=57600,
                              options=flash_settings("arduino_micro"))
        assert touched == ["/dev/ttyACM0"]
        assert cmd[2:8] == ["-c", "avr109", "-P", "/dev/ttyACM1", "-b", "57600"]

    def test_no_new_port_falls_back_to_the_one_that_was_touched(
        self, avrdude_cmd, monkeypatch
    ):
        monkeypatch.setattr(serial_port, "touch_1200bps", lambda p: None)
        monkeypatch.setattr(serial_port, "wait_for_new_port", lambda b, o: None)
        with patch.object(Avrdude, "candidate_ports", return_value=["/dev/ttyACM0"]):
            cmd = avrdude_cmd("atmega32u4", port="/dev/ttyACM0",
                              options=flash_settings("arduino_micro"))
        assert cmd[5] == "/dev/ttyACM0"

    def test_a_board_showing_no_port_is_waited_for_not_touched(
        self, avrdude_cmd, monkeypatch
    ):
        # A PyMCU program has no USB stack: after the first upload there is
        # nothing to touch, only a reset button and the port it brings back.
        touched: list[str] = []
        monkeypatch.setattr(serial_port, "touch_1200bps", touched.append)
        monkeypatch.setattr(serial_port, "wait_for_new_port",
                            lambda before, original: "/dev/ttyACM3")
        with patch.object(Avrdude, "candidate_ports", return_value=[]):
            cmd = avrdude_cmd("atmega32u4", options=flash_settings("arduino_micro"))
        assert touched == []
        assert cmd[5] == "/dev/ttyACM3"


class TestWaitForNewPort:
    @pytest.fixture
    def ports(self, monkeypatch):
        """Feed candidate_ports() one snapshot per poll; time never really passes."""
        snapshots: list[list[str]] = []
        clock = iter(range(1000))
        monkeypatch.setattr(serial_port, "candidate_ports",
                            lambda: snapshots.pop(0) if len(snapshots) > 1 else snapshots[0])
        monkeypatch.setattr("time.sleep", lambda s: None)
        monkeypatch.setattr("time.monotonic", lambda: next(clock))
        return snapshots

    def test_a_port_that_was_not_there_before(self, ports):
        ports += [["/dev/a"], [], ["/dev/b"]]
        assert serial_port.wait_for_new_port(["/dev/a"], "/dev/a") == "/dev/b"

    def test_the_same_name_coming_back_counts(self, ports):
        ports += [["/dev/a"], [], ["/dev/a"]]
        assert serial_port.wait_for_new_port(["/dev/a"], "/dev/a") == "/dev/a"

    def test_a_port_that_never_left_is_not_a_new_one(self, ports):
        ports += [["/dev/a"]]
        assert serial_port.wait_for_new_port(["/dev/a"], "/dev/a") is None


class TestSettings:
    def test_the_micro_is_what_boards_txt_says(self):
        assert flash_settings("arduino_micro") == {
            "protocol": "avr109", "baud": 57600, "maximum_size": 28672,
            "touch_1200bps": True, "wait_for_port": True,
        }

    def test_the_project_wins_key_by_key(self):
        merged = flash_settings("arduino-nano", {"baud": 57600, "port": "/dev/x"})
        assert merged == {"maximum_size": 30720, "baud": 57600}

    def test_a_board_nobody_listed_is_described_by_the_project_alone(self):
        project = {"protocol": "avr109", "touch_1200bps": True}
        assert flash_settings(None, project) == project

    def test_the_limit_is_what_the_bootloader_leaves(self):
        assert _flash_limit("arduino_uno", {}, "atmega328p") == 32256
        assert _flash_limit(None, {}, "atmega328p") == 32768
        assert _flash_limit(None, {"flash": {"maximum_size": 28672}}, "atmega32u4") == 28672


class TestFlashCommandHandsTheSettingsOver:
    def _flash(self, tmp_path, monkeypatch, toml, programmer):
        (tmp_path / "pyproject.toml").write_text(toml)
        (tmp_path / "dist").mkdir()
        (tmp_path / "dist" / "firmware.hex").write_bytes(b"\x00")
        monkeypatch.chdir(tmp_path)
        monkeypatch.setattr("src.driver.commands.flash.get_programmer",
                            lambda name, console: programmer)
        return CliRunner().invoke(app, ["flash"], catch_exceptions=False)

    def test_a_programmer_that_takes_options_gets_the_boards(self, tmp_path, monkeypatch):
        class Takes:
            def is_cached(self):
                return True

            def flash(self, hex_file, chip, *, port=None, baud=None, options=None):
                self.got = (chip, baud, options)

        prog = Takes()
        toml = '[tool.pymcu]\nboard = "arduino_micro"\n'
        assert self._flash(tmp_path, monkeypatch, toml, prog).exit_code == 0
        assert prog.got == ("atmega32u4", 57600, flash_settings("arduino_micro"))

    def test_an_older_plugin_still_gets_the_boards_baud(self, tmp_path, monkeypatch):
        class Older:
            def is_cached(self):
                return True

            def flash(self, hex_file, chip, *, port=None, baud=None):
                self.got = (chip, baud)

        prog = Older()
        toml = ('[tool.pymcu]\nboard = "arduino_nano"\n'
                '[tool.pymcu.flash]\nbaud = 57600\n')
        assert self._flash(tmp_path, monkeypatch, toml, prog).exit_code == 0
        assert prog.got == ("atmega328p", 57600)

    def test_a_board_only_a_layer_defines_resolves_its_chip(self, tmp_path, monkeypatch):
        class Older:
            def is_cached(self):
                return True

            def flash(self, hex_file, chip, *, port=None, baud=None):
                self.chip = chip

        prog = Older()
        monkeypatch.setattr("src.driver.commands.flash.extension_board_chips",
                            lambda layers: {"layer_only_board": "atmega328p"}
                            if layers == ["circuitpython"] else {})
        toml = '[tool.pymcu]\nboard = "layer_only_board"\nstdlib = "circuitpython"\n'
        assert self._flash(tmp_path, monkeypatch, toml, prog).exit_code == 0
        assert prog.chip == "atmega328p"
