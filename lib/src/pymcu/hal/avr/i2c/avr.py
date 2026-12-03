# -----------------------------------------------------------------------------
# PyMCU Standard Library & HAL Definitions
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# Licensed under the MIT License. See LICENSE for details.
# -----------------------------------------------------------------------------
#
# AVR I2C / TWI Controller/Peripheral HAL - ATmega328P hardware TWI
#
# ATmega328P TWI pins (Arduino Uno mapping):
#   SDA = PC4  (Arduino pin A4) - automatically controlled by TWI hardware
#   SCL = PC5  (Arduino pin A5) - automatically controlled by TWI hardware
#
# Register map (all in LDS/STS range > 0x5F):
#   TWBR = 0xB8  - Bit Rate register:  SCL = F_CPU / (16 + 2*TWBR*prescaler)
#   TWSR = 0xB9  - Status register:    upper 5 bits = status code, lower 2 = prescaler
#   TWDR = 0xBB  - Data register:      byte to send / last received byte
#   TWCR = 0xBC  - Control register:   TWINT(7)|TWEA(6)|TWSTA(5)|TWSTO(4)|TWEN(2)
#
# At 16 MHz, 100 kHz: TWBR = (16000000/100000 - 16) / 2 = 72  (prescaler = 1)
#
# TWI status codes (TWSR & 0xF8):
#   0x08 - START condition transmitted OK
#   0x10 - repeated START transmitted OK: what a START gives on a bus a stop=False
#          transfer left held. Every transaction below takes it as a good START;
#          refusing it made writeto(addr, buf, False) + readfrom_into() raise EIO
#          with the device present (the MicroPython write-then-read idiom).
#   0x18 - SLA+W sent, ACK received
#   0x20 - SLA+W sent, NACK received (no device)
#   0x28 - data byte sent, ACK received
#   0x40 - SLA+R sent, ACK received
#   0x50 - data byte received, ACK returned
#   0x58 - data byte received, NACK returned (last byte)
# -----------------------------------------------------------------------------

from pymcu.chips.atmega328p import TWBR, TWSR, TWAR, TWDR, TWCR, SREG, PORTC, PORTD, PINC, PIND
from pymcu.types import uint8, uint16, inline, compile_isr, Callable, const
from pymcu.chips import __CHIP__, __FREQ__
from pymcu.exceptions import CompileError

# The two bus lines are a fact of the chip, named in its chip module; the
# build-time chip name selects which module they come from. A part with no TWI
# peripheral binds no module, so using the pins there fails to compile instead
# of silently driving ATmega328P register addresses (the TWI register map this
# file writes is that part's, and on a USI-only part it is not real either).
if __CHIP__.name == "atmega2560":
    import pymcu.chips.atmega2560 as _twi_chip
elif __CHIP__.name == "atmega32u4":
    import pymcu.chips.atmega32u4 as _twi_chip
elif (__CHIP__.name == "atmega328p" or __CHIP__.name == "atmega328"
        or __CHIP__.name == "atmega168p" or __CHIP__.name == "atmega168"
        or __CHIP__.name == "atmega88p" or __CHIP__.name == "atmega88"
        or __CHIP__.name == "atmega48p" or __CHIP__.name == "atmega48"):
    import pymcu.chips.atmega328p as _twi_chip


@inline
def _twi_pullup(port: const, bit: const):
    # One internal pull-up on a bus line: the pin stays an input and its PORT
    # bit is set, the digitalWrite(pin, 1) Arduino's twi_init() does on SDA/SCL.
    # The port arrives as its data-space address so the chip module can name it
    # without a string (a string constant in a module every program imports
    # would shift the string pool it lands in).
    match port:
        case 0x28:  # PORTC
            match bit:
                case 4: PORTC[4] = 1
                case 5: PORTC[5] = 1
                case _:
                    raise CompileError("a TWI pin on PORTC that is not PC4/PC5")
        case 0x2B:  # PORTD
            match bit:
                case 0: PORTD[0] = 1
                case 1: PORTD[1] = 1
                case _:
                    raise CompileError("a TWI pin on PORTD that is not PD0/PD1")
        case _:
            raise CompileError(
                "the chip module names a TWI port this HAL has no register for")


@inline
def _twi_level(port: const, bit: const) -> uint8:
    # The level on one bus line, read off the PIN register -- PORT facts minus
    # two in data space. The TWI drives nothing until the first START, so this
    # is the idle level of the bus, which is what CircuitPython's busio.I2C
    # checks for a pull-up when the bus is constructed.
    match port:
        case 0x28:  # PORTC -> PINC
            match bit:
                case 4: return PINC[4]
                case 5: return PINC[5]
                case _:
                    raise CompileError("a TWI pin on PORTC that is not PC4/PC5")
        case 0x2B:  # PORTD -> PIND
            match bit:
                case 0: return PIND[0]
                case 1: return PIND[1]
                case _:
                    raise CompileError("a TWI pin on PORTD that is not PD0/PD1")
        case _:
            raise CompileError(
                "the chip module names a TWI port this HAL has no register for")


@inline
def i2c_bus_idle() -> uint8:
    # 1 when both bus lines read high: the internal pull-ups i2c_init left on
    # hold a wired bus up, so a line that still reads low is being held down --
    # nothing on the bus is pulling it up. Read after the pull-ups are on and
    # before the first transfer; CircuitPython's busio.I2C raises then.
    if _twi_level(_twi_chip.TWI_SDA_PORT, _twi_chip.TWI_SDA_BIT) == 0:
        return 0
    if _twi_level(_twi_chip.TWI_SCL_PORT, _twi_chip.TWI_SCL_BIT) == 0:
        return 0
    return 1


def _twi_wait() -> uint8:
    # Bounded wait for TWINT. Returns 1 when the operation completed, 0 on
    # timeout. ~6000 iterations is ~3 ms at 16 MHz -- roughly 30x the slowest
    # 100 kHz byte including generous clock stretching -- so it only fires
    # when the bus is dead (floating SDA/SCL without pull-ups, or a stuck
    # peripheral). Without this every wait loop hung forever on an unwired
    # bus: the i2c scanner printed its banner and froze on a bare board.
    guard: uint16 = 6000
    while guard > 0:
        if TWCR[7]:
            return 1
        guard = guard - 1
    return 0


@inline
def i2c_ping(addr: uint8) -> uint8:
    # Probe one address: START + SLA+W, check ACK, then STOP.
    # Returns 1 if device acknowledges, 0 otherwise.
    TWCR.value = 0xA4           # START
    if not _twi_wait():
        TWCR.value = 0x94       # STOP (bus dead)
        return 0
    status: uint8 = TWSR.value & 0xF8
    if status == 0x08 or status == 0x10:   # START or repeated START OK
        TWDR.value = addr << 1  # SLA+W
        TWCR.value = 0x84
        if not _twi_wait():
            TWCR.value = 0x94
            return 0
        ack: uint8 = TWSR.value & 0xF8
        TWCR.value = 0x94       # STOP
        if ack == 0x18:
            return 1     # ACK received - device present
    else:
        TWCR.value = 0x94       # STOP (START failed)
    return 0


@inline
def i2c_init(freq: const[uint32] = 100000, pullups: const[bool] = True):
    # The bit-rate register from the clock and the requested SCL rate, both compile-time
    # constants, so this folds to the same single register write the literal 72 was:
    #
    #   TWBR = (F_CPU / SCL - 16) / (2 * prescaler),  prescaler = 1
    #
    # 100 kHz at 16 MHz is 72, 400 kHz is 12. It used to be the literal 72 and nothing else,
    # so `frequency=400000` was accepted by every layer above and the bus ran at 100 kHz:
    # a sensor read four times slower than the program asked for, with nothing said.
    if __FREQ__ // freq < 36:
        # TWBR below 10 is outside the part's master-mode range (the datasheet's own limit),
        # which at 16 MHz is anything above 444 kHz.
        raise CompileError(
            "this I2C frequency is too high for the hardware TWI on this chip. The bit-rate "
            "register has to stay at 10 or above in controller mode, which at this clock "
            "means about 444 kHz at most. Ask for 400000 (fast mode) or 100000 (standard "
            "mode), or bit-bang the bus with pymcu.hal.softi2c, which has no such limit.")
    if __FREQ__ // freq > 526:
        # TWBR tops out at 255 with prescaler 1, which at 16 MHz is 30.5 kHz.
        raise CompileError(
            "this I2C frequency is too low for the hardware TWI as this HAL programs it. "
            "With the prescaler at 1 the slowest SCL is about F_CPU / 526, which at 16 MHz "
            "is 30.5 kHz. Ask for a higher frequency, or bit-bang the bus with "
            "pymcu.hal.softi2c, which can go as slow as you like.")
    if pullups:
        # Internal pull-ups on the bus lines before the TWI takes the pins over,
        # the same thing Arduino's Wire does in twi_init(): with no pull-up at
        # all SDA/SCL float, START never completes and every probe times out.
        # 20-50 kOhm is enough for short runs; long wires or 400 kHz still want
        # external resistors (the usual 4.7 kOhm).
        _twi_pullup(_twi_chip.TWI_SDA_PORT, _twi_chip.TWI_SDA_BIT)
        _twi_pullup(_twi_chip.TWI_SCL_PORT, _twi_chip.TWI_SCL_BIT)
    TWBR.value = uint8((__FREQ__ // freq - 16) // 2)
    # TWSR prescaler bits[1:0] default to 00 (prescaler = 1x) after reset -- no write needed.
    TWCR.value = 0x04   # TWEN(2) = 1: enable TWI (takes over PC4/PC5 pins)


# The SCL rate the bit-rate register above actually produces, which is not always the one
# asked for: TWBR is an integer. A layer reporting `frequency` has to report this, not the
# request. 100 kHz and 400 kHz at 16 MHz are both exact.
@inline
def i2c_frequency(freq: const[uint32]) -> uint32:
    return uint32(__FREQ__ // (16 + 2 * ((__FREQ__ // freq - 16) // 2)))


def i2c_start() -> uint8:
    # Transmit START condition: TWINT(7)|TWSTA(5)|TWEN(2) = 0xA4
    TWCR.value = 0xA4
    if not _twi_wait():
        return 0xFF          # bus timeout (floating or held lines)
    status: uint8 = TWSR.value & 0xF8   # Mask prescaler bits - 0x08 = START OK
    return status


def i2c_stop():
    # Transmit STOP condition: TWINT(7)|TWSTO(4)|TWEN(2) = 0x94
    # No need to wait; hardware releases the bus automatically
    TWCR.value = 0x94


def i2c_write(data: uint8) -> uint8:
    # Load byte into data register then kick off transmission
    TWDR.value = data
    TWCR.value = 0x84   # TWINT(7)|TWEN(2) = clear TWINT, keep TWEN
    if not _twi_wait():
        return 0xFF          # bus timeout
    status: uint8 = TWSR.value & 0xF8   # 0x18 = ACK, 0x20 = NACK, 0x28 = data ACK
    return status


def i2c_write_byte(addr: uint8, data: uint8) -> uint8:
    # One single-byte transaction (START, SLA+W, data, STOP) as a shared real
    # subroutine, so callers that send many bytes (display/sensor drivers) emit
    # one RCALL per byte, not the whole transaction inline. It used to send all
    # three stages unconditionally; it now ACK-checks each stage and stops on
    # the first failure, so a layer can raise on a NACK while a caller that
    # ignores the result pays only the call it already paid. Returns 1 on a
    # full ACK, else the TWI status of the stage that failed (0x20 address
    # NACK, 0x30 data NACK, 0xFF bus timeout). The opening START also accepts
    # 0x10: on a bus held by a stop=0 write the hardware issues a repeated
    # START, which is a good START.
    st: uint8 = i2c_start()
    if st != 0x08 and st != 0x10:
        i2c_stop()
        return st
    st = i2c_write(addr << 1)
    if st != 0x18:
        i2c_stop()
        return st
    st = i2c_write(data)
    i2c_stop()
    if st != 0x28:
        return st
    return 1


def i2c_read_ack() -> uint8:
    # Read one byte and send ACK (more bytes to follow)
    TWCR.value = 0xC4   # TWINT(7)|TWEA(6)|TWEN(2) - TWEA=1 -- generate ACK
    if not _twi_wait():
        return 0xFF          # bus timeout; indistinguishable from 0xFF data
    result: uint8 = TWDR.value
    return result


def i2c_read_nack() -> uint8:
    # Read last byte and send NACK (signals end of transfer to slave)
    TWCR.value = 0x84   # TWINT(7)|TWEN(2) - TWEA=0 -- generate NACK
    if not _twi_wait():
        return 0xFF          # bus timeout; indistinguishable from 0xFF data
    last_byte: uint8 = TWDR.value
    return last_byte


@inline
def i2c_write_to(addr: uint8, data: uint8) -> uint8:
    # Send START, SLA+W, one data byte, STOP.
    # Returns 1 if ACK received for address, 0 if NACK (no device).
    # Only sends the data byte if the address was acknowledged.
    TWCR.value = 0xA4           # START: TWINT|TWSTA|TWEN
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    start_status: uint8 = TWSR.value & 0xF8
    if start_status == 0x08 or start_status == 0x10:    # START or repeated START OK
        TWDR.value = addr << 1  # SLA+W
        TWCR.value = 0x84
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        ack_status: uint8 = TWSR.value & 0xF8
        if ack_status == 0x18:  # ACK received
            TWDR.value = data
            TWCR.value = 0x84
            if not _twi_wait():
                TWCR.value = 0x94
                return 0xFF
            TWCR.value = 0x94   # STOP
            return 1
    TWCR.value = 0x94           # STOP on any failure
    return 0


# The transfer counts below are uint16, and the indexes that walk them are too.
#
# They were uint8, so a count arrived as len & 0xFF: 256 bytes sent nothing at
# all, 300 sent forty-four, and the 513 of an SSD1306 frame sent one. Nothing
# was said, on the bus or while compiling -- the count is a folded len(), not a
# literal, so the narrowing refusal never looked at it.
#
# Widening them is not paid for by programs that do not need it: with a small
# constant count the 16-bit counter folds back to the 8-bit one, and the ROM
# gate is byte-identical across 19 programs, examples/i2c-scanner and
# compat-cp-bitbangio-i2c among them. The one program that does need it, an
# SSD1306 frame written in full, grows 62 bytes and goes from putting one byte
# on the bus to putting the whole 513-byte frame there.
#
# Both hops matter. The wrapper in __init__.py takes the same count, and
# widening only this one leaves a 512-byte frame arriving as a single byte.
# That is the simplification to resist.
#
# Only the WRITE path is measured on the wire (tests/integration/fixtures/
# i2c-write-long in the pymcu-avr checkout, and spi-write-long for SPI). The
# read counts here are widened for symmetry and are NOT verified: asserting
# them needs a slave script the recorder does not offer yet. Neither is the
# RP2 path, which has no emulator with an observable bus in this repo.
#
# Why the CircuitPython layer never had this: busio.py does not come through
# here at all. It carries its own loop, `_i2c_writeto(address, buffer,
# n: uint16)` with `k: uint16`, and was already 16-bit. The MicroPython layer
# shares this HAL, so the two layers had diverged on exactly this width -- part
# of why the CircuitPython SSD1306 drew on silicon and the MicroPython one did
# not. Those two facts sat apart for months without being put together.

@inline
def i2c_write_bytes(addr: uint8, buf, n: uint16) -> uint8:
    # Send START, SLA+W, n bytes from buf[], then STOP.
    # Returns 1 if all bytes were ACK'd, 0 on any NACK or bus error.
    TWCR.value = 0xA4           # START: TWINT|TWSTA|TWEN
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    start_status: uint8 = TWSR.value & 0xF8
    if start_status == 0x08 or start_status == 0x10:    # START or repeated START OK
        TWDR.value = addr << 1  # SLA+W
        TWCR.value = 0x84
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        ack_status: uint8 = TWSR.value & 0xF8
        if ack_status == 0x18:  # address ACK received
            i: uint16 = 0
            all_ack: uint8 = 1
            while i < n:
                TWDR.value = buf[i]
                TWCR.value = 0x84
                if not _twi_wait():
                    TWCR.value = 0x94
                    return 0xFF
                data_status: uint8 = TWSR.value & 0xF8
                if data_status != 0x28:  # not DATA ACK
                    all_ack = 0
                    i = n  # break
                i = i + 1
            TWCR.value = 0x94   # STOP
            return all_ack
    TWCR.value = 0x94           # STOP on any failure
    return 0


@inline
def i2c_read_from(addr: uint8) -> uint8:
    # Send START, SLA+R, read one byte with NACK, STOP.
    # Returns the byte read, or 0 if address NACK (no device).
    TWCR.value = 0xA4               # START
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    start_status: uint8 = TWSR.value & 0xF8
    if start_status == 0x08 or start_status == 0x10:    # START or repeated START OK
        sla_r: uint8 = (addr << 1) | 1  # SLA+R
        TWDR.value = sla_r
        TWCR.value = 0x84
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        ack_status: uint8 = TWSR.value & 0xF8
        if ack_status == 0x40:      # SLA+R ACK received
            TWCR.value = 0x84       # TWINT|TWEN (TWEA=0 -- NACK for last byte)
            if not _twi_wait():
                TWCR.value = 0x94
                return 0xFF
            rx_byte: uint8 = TWDR.value
            TWCR.value = 0x94       # STOP
            return rx_byte
    TWCR.value = 0x94               # STOP on any failure
    return 0


@inline
def i2c_read_n(addr: uint8, buf, n: uint16) -> uint8:
    # Send START, SLA+R, read n bytes (ACK for first n-1, NACK for last), STOP.
    # Returns 1 on success, 0 if device NACKs the address.
    TWCR.value = 0xA4               # START
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st0: uint8 = TWSR.value & 0xF8
    if st0 != 0x08 and st0 != 0x10:  # START or repeated START
        TWCR.value = 0x94
        return 0
    sla_r: uint8 = (addr << 1) | 1  # SLA+R
    TWDR.value = sla_r
    TWCR.value = 0x84
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st1: uint8 = TWSR.value & 0xF8
    if st1 != 0x40:                 # SLA+R NACK - no device
        TWCR.value = 0x94
        return 0
    i: uint16 = 0
    while i < n:
        remaining: uint8 = n - i
        if remaining > 1:
            TWCR.value = 0xC4       # TWINT|TWEA|TWEN -- ACK (more bytes)
        else:
            TWCR.value = 0x84       # TWINT|TWEN -- NACK (last byte)
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        buf[i] = TWDR.value
        i = i + 1
    TWCR.value = 0x94               # STOP
    return 1


@inline
def i2c_writeto_mem(addr: uint8, reg: uint8, data: uint8) -> uint8:
    # Send START, SLA+W, register byte, data byte, STOP.
    # Returns 1 if all bytes ACK'd, 0 on any NACK or bus error.
    TWCR.value = 0xA4               # START: TWINT|TWSTA|TWEN
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    start_status: uint8 = TWSR.value & 0xF8
    if start_status == 0x08 or start_status == 0x10:    # START or repeated START OK
        TWDR.value = addr << 1      # SLA+W
        TWCR.value = 0x84
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        sla_status: uint8 = TWSR.value & 0xF8
        if sla_status == 0x18:      # SLA+W ACK
            TWDR.value = reg
            TWCR.value = 0x84
            if not _twi_wait():
                TWCR.value = 0x94
                return 0xFF
            reg_status: uint8 = TWSR.value & 0xF8
            if reg_status == 0x28:  # data byte ACK
                TWDR.value = data
                TWCR.value = 0x84
                if not _twi_wait():
                    TWCR.value = 0x94
                    return 0xFF
                TWCR.value = 0x94   # STOP
                return 1
    TWCR.value = 0x94               # STOP on any failure
    return 0


@inline
def i2c_readfrom_mem(addr: uint8, reg: uint8, buf, n: uint16) -> uint8:
    # START, SLA+W, register, repeated START, SLA+R, read n bytes into buf, STOP.
    # ACK for first n-1 bytes; NACK for the last byte.
    # Returns 1 on success, 0 on any bus error.
    TWCR.value = 0xA4               # START
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st0: uint8 = TWSR.value & 0xF8
    if st0 != 0x08 and st0 != 0x10:  # START (or repeated START) failed
        TWCR.value = 0x94
        return 0
    TWDR.value = addr << 1          # SLA+W
    TWCR.value = 0x84
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st1: uint8 = TWSR.value & 0xF8
    if st1 != 0x18:                 # SLA+W NACK - no device
        TWCR.value = 0x94
        return 0
    TWDR.value = reg                # register address
    TWCR.value = 0x84
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st2: uint8 = TWSR.value & 0xF8
    if st2 != 0x28:                 # register byte NACK
        TWCR.value = 0x94
        return 0
    TWCR.value = 0xA4               # repeated START: TWINT|TWSTA|TWEN
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st3: uint8 = TWSR.value & 0xF8
    if st3 != 0x10:                 # repeated START failed
        TWCR.value = 0x94
        return 0
    sla_r: uint8 = (addr << 1) | 1  # SLA+R
    TWDR.value = sla_r
    TWCR.value = 0x84
    if not _twi_wait():
        TWCR.value = 0x94
        return 0xFF
    st4: uint8 = TWSR.value & 0xF8
    if st4 != 0x40:                 # SLA+R NACK
        TWCR.value = 0x94
        return 0
    i: uint16 = 0
    while i < n:
        remaining: uint8 = n - i
        if remaining > 1:
            TWCR.value = 0xC4       # TWINT|TWEA|TWEN -- ACK (more bytes)
        else:
            TWCR.value = 0x84       # TWINT|TWEN -- NACK (last byte)
        if not _twi_wait():
            TWCR.value = 0x94
            return 0xFF
        buf[i] = TWDR.value
        i = i + 1
    TWCR.value = 0x94               # STOP
    return 1


# --- Peripheral (slave) mode -------------------------------------------------
#
# TWI peripheral status codes (TWSR & 0xF8):
#   0x60 - Own SLA+W received, ACK returned   (controller writing to us)
#   0x80 - Data byte received, ACK returned
#   0x88 - Data byte received, NACK returned  (last byte, release bus)
#   0xA0 - STOP or repeated START received
#   0xA8 - Own SLA+R received, ACK returned   (controller reading from us)
#   0xB8 - Data byte sent, ACK received       (controller wants more)
#   0xC0 - Data byte sent, NACK received      (controller done reading)
#   0xC8 - Last byte sent (TWEA=0), ACK received
#
# Typical polling loop:
#   while True:
#       if i2c.ready():
#           status = i2c.status()
#           if status == I2CPeripheral.ADDR_WRITE:
#               i2c.acknowledge()
#           elif status == I2CPeripheral.DATA_RECEIVED:
#               byte = i2c.read()
#               i2c.acknowledge()
#           elif status == I2CPeripheral.STOP_RECEIVED:
#               i2c.acknowledge()

@inline
def i2c_peripheral_init(addr: uint8, general_call: uint8, pullups: const[bool] = True):
    # A peripheral sits on the same lines, so it gets the same pull-ups.
    if pullups:
        _twi_pullup(_twi_chip.TWI_SDA_PORT, _twi_chip.TWI_SDA_BIT)
        _twi_pullup(_twi_chip.TWI_SCL_PORT, _twi_chip.TWI_SCL_BIT)
    # TWAR: bits 7:1 = 7-bit address; bit 0 = general call enable flag
    TWAR.value = (addr << 1) | general_call
    TWCR.value = 0x44   # TWEA(6)=1 | TWEN(2)=1 -- enable TWI with address ACK


@inline
def i2c_peripheral_ready() -> uint8:
    """Return 1 if TWI has completed an operation (TWINT=1), else 0."""
    result: uint8 = TWCR[7]
    return result


@inline
def i2c_peripheral_status() -> uint8:
    """Return current TWI status code (TWSR & 0xF8)."""
    result: uint8 = TWSR.value & 0xF8
    return result


@inline
def i2c_peripheral_acknowledge():
    """Release TWINT and send ACK -- tell the controller to continue."""
    TWCR.value = 0xC4   # TWINT(7)|TWEA(6)|TWEN(2)


@inline
def i2c_peripheral_nack():
    """Release TWINT and send NACK -- signals end of reception to controller."""
    TWCR.value = 0x84   # TWINT(7)|TWEN(2), TWEA=0


@inline
def i2c_peripheral_read() -> uint8:
    """Read the byte the controller just sent (from TWDR)."""
    result: uint8 = TWDR.value
    return result


@inline
def i2c_peripheral_write(data: uint8):
    """Load TWDR with data to send to the controller on next clock."""
    TWDR.value = data


# --- Interrupt-driven setup --------------------------------------------------
# TWI vector: byte address 0x0030 (word 0x0018, .org 0x60 in vector table)

@inline
def i2c_irq_setup(handler: Callable):
    TWCR[0] = 1                  # TWIE: enable TWI interrupt (SBI, safe on TWINT)
    SREG[7] = 1                  # SEI: enable global interrupts
    match __CHIP__.name:
        case "atmega32u4":
            compile_isr(handler, 0x0048)
        case "atmega2560":
            compile_isr(handler, 0x004E)
        case _:
            compile_isr(handler, 0x0030) # TWI vector byte address
