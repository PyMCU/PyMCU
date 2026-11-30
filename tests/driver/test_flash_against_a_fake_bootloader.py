# tests/driver/test_flash_against_a_fake_bootloader.py
#
"""`pymcu flash` against a board that is not there (issue #527).

The command line avrdude is given can be pinned with a stub, and is, in
test_board_flash_settings.py. What a stub cannot say is whether the real
avrdude accepts that command line and completes an upload with it, or whether
the 1200 baud touch is one a board would notice.

So this test stands a board up out of two pseudo-terminals. The first is the
running program's serial port: it does nothing but watch for being opened at
1200 baud. When that happens the board "reboots": the bootloader's port appears
under a new name, and behind it sits just enough of the AVR109 protocol
(Caterina, the Leonardo and Micro bootloader) for the real avrdude to write a
program and read it back. The test passes when the bytes in the fake's flash are
the bytes of the HEX file.

It needs avrdude on PATH and a POSIX pty, and skips without them.
"""

import os
import shutil
import sys
import threading

import pytest
from typer.testing import CliRunner

pytestmark = [
    pytest.mark.skipif(sys.platform == "win32", reason="needs POSIX ptys"),
    pytest.mark.skipif(shutil.which("avrdude") is None, reason="needs avrdude on PATH"),
]

SIGNATURE_32U4 = bytes([0x1E, 0x95, 0x87])


class FakeCaterinaBoard:
    """An ATmega32U4 board with a Caterina bootloader, as far as a host can tell."""

    def __init__(self):
        self.flash = bytearray(b"\xff" * 32768)
        self.touched = False
        self.commands = bytearray()
        # The program's port. Our own handle on the slave side stays open so the
        # master outlives each client that opens and closes it.
        self._sketch_master, self._sketch_slave = os.openpty()
        self.sketch_port = os.ttyname(self._sketch_slave)
        self._boot_master = self._boot_slave = None
        self.bootloader_port: str | None = None
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()

    def ports(self) -> list[str]:
        """What the OS would list: the program's port until the reboot, the
        bootloader's after."""
        return [self.bootloader_port] if self.bootloader_port else [self.sketch_port]

    def close(self):
        self._stop.set()
        self._thread.join(timeout=2)
        for fd in (self._sketch_master, self._sketch_slave,
                   self._boot_master, self._boot_slave):
            if fd is not None:
                os.close(fd)

    # -- the board ---------------------------------------------------------

    def _run(self):
        import select
        import termios

        while not self._stop.is_set() and not self.touched:
            if termios.tcgetattr(self._sketch_master)[5] == termios.B1200:
                self.touched = True
                self._boot_master, self._boot_slave = os.openpty()
                self.bootloader_port = os.ttyname(self._boot_slave)
            self._stop.wait(0.02)

        addr = 0  # byte address into flash
        buf = bytearray()
        while not self._stop.is_set():
            ready, _, _ = select.select([self._boot_master], [], [], 0.05)
            if not ready:
                continue
            buf += os.read(self._boot_master, 4096)
            while buf:
                used, reply, addr = self._avr109(buf, addr)
                if used == 0:
                    break  # the rest of this command has not arrived yet
                self.commands += buf[:1]
                del buf[:used]
                if reply:
                    os.write(self._boot_master, reply)

    def _avr109(self, buf: bytearray, addr: int) -> tuple[int, bytes, int]:
        """Answer one AVR109 command: (bytes consumed, reply, new address)."""
        cmd = chr(buf[0])
        if cmd == "\x1b":                       # sync, no answer
            return 1, b"", addr
        if cmd == "S":                          # software identifier, 7 chars
            return 1, b"CATERIN", addr
        if cmd == "V":                          # software version
            return 1, b"10", addr
        if cmd == "v":                          # hardware version: none
            return 1, b"?", addr
        if cmd == "p":                          # programmer type: serial
            return 1, b"S", addr
        if cmd == "a":                          # auto-increment supported
            return 1, b"Y", addr
        if cmd == "b":                          # block mode, 128 byte buffer
            return 1, b"Y\x00\x80", addr
        if cmd == "t":                          # supported device codes
            return 1, b"\x44\x00", addr
        if cmd == "s":                          # signature, low byte first
            return 1, SIGNATURE_32U4[::-1], addr
        if cmd in "PLE":                        # enter / leave progmode, exit
            return 1, b"\r", addr
        if cmd == "T":                          # select device type
            return (2, b"\r", addr) if len(buf) >= 2 else (0, b"", addr)
        if cmd == "A":                          # set address, in words
            if len(buf) < 3:
                return 0, b"", addr
            return 3, b"\r", ((buf[1] << 8) | buf[2]) * 2
        if cmd in "Bg":                         # block load / block read
            if len(buf) < 4:
                return 0, b"", addr
            size = (buf[1] << 8) | buf[2]
            if cmd == "g":
                return 4, bytes(self.flash[addr:addr + size]), addr + size
            if len(buf) < 4 + size:
                return 0, b"", addr
            self.flash[addr:addr + size] = buf[4:4 + size]
            return 4 + size, b"\r", addr + size
        return 1, b"?", addr                    # anything else: not supported


def _intel_hex(data: bytes) -> str:
    lines = []
    for offset in range(0, len(data), 16):
        chunk = data[offset:offset + 16]
        record = bytes([len(chunk), offset >> 8, offset & 0xFF, 0]) + chunk
        lines.append(":" + (record + bytes([-sum(record) & 0xFF])).hex().upper())
    return "\n".join(lines + [":00000001FF"]) + "\n"


@pytest.fixture
def board(monkeypatch):
    import importlib

    fake = FakeCaterinaBoard()
    # The avrdude entry point loads the driver under its installed name,
    # `driver`, which is a different module object from `src.driver`.
    for name in ("driver.core.serial_port", "src.driver.core.serial_port"):
        monkeypatch.setattr(importlib.import_module(name), "candidate_ports", fake.ports)
    yield fake
    fake.close()


def test_a_micro_is_touched_followed_to_its_bootloader_and_written(
    tmp_path, monkeypatch, board
):
    from src.driver.main import app

    program = bytes((i * 7 + 3) & 0xFF for i in range(300))
    (tmp_path / "pyproject.toml").write_text('[tool.pymcu]\nboard = "arduino_micro"\n')
    (tmp_path / "dist").mkdir()
    (tmp_path / "dist" / "firmware.hex").write_text(_intel_hex(program))
    monkeypatch.chdir(tmp_path)

    result = CliRunner().invoke(app, ["flash"], catch_exceptions=False)

    assert result.exit_code == 0, result.output
    assert board.touched, "the program's port was never opened at 1200 baud"
    assert f"-P {board.bootloader_port}" in result.output.replace("\n", "")
    assert bytes(board.flash[:len(program)]) == program
    assert board.flash[len(program):len(program) + 16] == b"\xff" * 16
    # -D: a bootloader is never asked for a chip erase.
    assert b"e" not in board.commands
