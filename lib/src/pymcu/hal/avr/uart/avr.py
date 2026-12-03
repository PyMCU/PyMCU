# -----------------------------------------------------------------------------
# PyMCU Standard Library & HAL Definitions
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# Licensed under the MIT License. See LICENSE for details.
# -----------------------------------------------------------------------------
#
# AVR UART HAL -- ATmega328P hardware USART0
#
# ATmega328P UART pins (Arduino Uno mapping):
#   TX = PD1  (Arduino pin 1) -- set as output
#   RX = PD0  (Arduino pin 0) -- set as input
#
# Register map (all > 0x5F -> LDS/STS):
#   UBRR0H = 0xC5  -- Baud Rate Register (high byte)
#   UBRR0L = 0xC4  -- Baud Rate Register (low byte)
#   UCSR0A = 0xC0  -- Control/Status A: RXC0(7), UDRE0(5)
#   UCSR0B = 0xC1  -- Control/Status B: RXEN0(4), TXEN0(3)
#   UCSR0C = 0xC2  -- Control/Status C: UCSZ01(2), UCSZ00(1) -> 8-bit frame
#   UDR0   = 0xC6  -- UART Data Register (send/receive byte)
#
# Pre-computed UBRR values for F_CPU = 16 MHz (U2X=0, 16x oversampling):
#   UBRR = round(F_CPU / (16 * baud)) - 1
#   9600   -> 103   (0.16% error)
#   19200  -> 51    (0.16% error)
#   38400  -> 25    (0.16% error)
#   57600  -> 16    (2.08% error)
#   115200 -> 16 with U2X0 (0.64% error; plain UBRR=8 is -3.5% and breaks RX)
# -----------------------------------------------------------------------------

from pymcu.chips import __CHIP__, __FREQ__
from pymcu.chips.atmega328p import UBRR0H, UBRR0L, UCSR0A, UCSR0B, UCSR0C, UDR0, DDRD, SREG
from pymcu.types import uint8, uint16, int16, uint32, int32, inline, const, compile_isr, Callable
from pymcu.exceptions import CompileError
from pymcu.time import delay_us
from pymcu.hal.avr.uart.frame import uart_frame_ucsrc

# Ring buffer for interrupt-driven UART receive (64 bytes, power-of-two).
# 64 because that is what CircuitPython's receiver_buffer_size defaults to, and a
# compatibility layer asking for it should not be refused. It costs nothing in a
# program that never turns the interrupt on: measured, a UART program that only
# writes is the same size with a 16-byte ring and a 64-byte one, because nothing
# references the array and it is eliminated.
# _rx_buf: circular storage; _rx_head: write index (ISR advances);
# _rx_tail: read index (main loop advances).
# Full condition: ((head + 1) & 0x3F) == tail (drop on overflow).
_rx_buf:  uint8[64] = bytearray(64)
_rx_head: uint8 = 0
_rx_tail: uint8 = 0


@inline
def uart_init(baud: const[uint16], bits: const[uint8] = 8, parity: const[uint8] = 0,
              stop: const[uint8] = 1):
    # Set PD1 as output (TX), PD0 as input (RX)
    DDRD[1] = 1
    DDRD[0] = 0

    # UBRR is COMPUTED from the configured clock and the requested rate, not looked up
    # in a table. Both are compile-time constants, so the whole expression folds and the
    # emitted code is two register writes -- no runtime division.
    #
    # This used to be an if/elif over five literal rates with values for 16 MHz and NO
    # else, so 4800 or 250000 left UBRR at 0 (1 Mbaud) and `frequency` in pyproject.toml
    # was ignored: at 8 MHz a UART(9600) ran at 4808. Both were silent.
    #
    #   UBRR = round(F_CPU / (16 * baud)) - 1        normal speed
    #   UBRR = round(F_CPU / (8  * baud)) - 1        U2X, double speed
    #
    # The +half-divisor before the division is the integer way to round to nearest.
    # No intermediate locals with an annotation: an annotated local is materialised, and a
    # materialised uint32 inside an @inline body turns the expansion into something the
    # outliner cannot share (an argument wider than two bytes overflows the register file
    # once several UARTs exist). Written as one expression per register write, the whole
    # thing folds to two constants.
    if __FREQ__ * 2 // (16 * baud) - __FREQ__ // (16 * baud) * 2 != 0:
        # The normal-speed divisor loses more than half a step here, so double speed lands
        # closer. At 16 MHz that is what saves 115200: normal speed is 3.5% off, which
        # transmit survives (the receiver resyncs on every start bit) and RECEIVE does not,
        # because the error accumulates across the frame and bytes drop on real silicon.
        UCSR0A.value = 0x02
        UBRR0H.value = uint8(((__FREQ__ + 4 * baud) // (8 * baud) - 1) >> 8)
        UBRR0L.value = uint8((__FREQ__ + 4 * baud) // (8 * baud) - 1)
    else:
        UBRR0H.value = uint8(((__FREQ__ + 8 * baud) // (16 * baud) - 1) >> 8)
        UBRR0L.value = uint8((__FREQ__ + 8 * baud) // (16 * baud) - 1)


    # Frame format: data bits, parity and stop bits, all compile-time constants, so this
    # folds to one register write. It used to be the literal 0x06, which is 8N1 and
    # nothing else.
    UCSR0C.value = uart_frame_ucsrc(bits, parity, stop)
    # Enable transmitter (TXEN0=1) and receiver (RXEN0=1)
    UCSR0B.value = 0x18


@inline
def uart_write(data: uint8):
    # Wait until transmit buffer is empty (UDRE0, bit 5 of UCSR0A)
    while UCSR0A[5] == 0:
        pass
    # Write full byte to data register
    UDR0.value = data


@inline
def uart_read() -> uint8:
    # Wait until a byte is received (RXC0, bit 7 of UCSR0A)
    while UCSR0A[7] == 0:
        pass
    # Read full byte from data register
    result: uint8 = UDR0.value
    return result


@inline
def uart_read_line(buf: bytearray, max_len: uint8) -> uint8:
    # Read bytes into buf until '\n' (10) or max_len-1 bytes received.
    # CR ('\r' = 13) is silently discarded.
    # A null byte is appended at buf[count] if count < max_len.
    # Returns the number of bytes stored (not counting the newline or null).
    count: uint8 = 0
    while count < max_len - 1:
        b: uint8 = uart_read()
        if b == 10:
            break
        if b != 13:
            buf[count] = b
            count = count + 1
    if count < max_len:
        buf[count] = 0
    return count


def uart_write_byte_repr(b: uint8):
    # One byte of a CPython bytes/bytearray repr: printable ASCII as itself,
    # backslash and quote escaped, tab/newline/return as \\t \\n \\r, anything
    # else as \\xNN lowercase. Shared subroutine: print(bytearray) unrolls one
    # call per byte.
    if b == 92 or b == 39:
        uart_write(92)
        uart_write(b)
    elif b == 9:
        uart_write(92)
        uart_write(116)
    elif b == 10:
        uart_write(92)
        uart_write(110)
    elif b == 13:
        uart_write(92)
        uart_write(114)
    elif b >= 32 and b <= 126:
        uart_write(b)
    else:
        uart_write(92)
        uart_write(120)
        hi: uint8 = b >> 4
        lo: uint8 = b & 0x0F
        if hi < 10:
            uart_write(48 + hi)
        else:
            uart_write(87 + hi)
        if lo < 10:
            uart_write(48 + lo)
        else:
            uart_write(87 + lo)


def uart_write_fmt(value: int32, base: uint8, width: uint8, flags: uint8):
    # Generic integer formatter backing f-string format specs ({x:02x}, {x:b}, {x:04d}, {x:5d}...).
    # Emits `value` in `base` (2/8/10/16) right-justified to at least `width` chars. `flags` packs
    # the options into one byte (fewer call args = robust AVR argument passing):
    #   bit 0 = upper-case hex digits, bit 1 = signed (emit '-' for negatives), bit 2 = zero-pad.
    # Minimal digits when width <= 1. Only linked when a format spec is actually used. A non-signed
    # call reinterprets the bits as unsigned, so hex/bin print the raw bit pattern.
    zero_pad: uint8 = flags & 0x04
    pad: uint8 = 32          # ' '
    if zero_pad != 0:
        pad = 48             # '0'
    neg: uint8 = 0
    mag: uint32 = 0
    if (flags & 0x02) and value < 0:
        neg = 1
        mag = uint32(0 - value)
    else:
        mag = uint32(value)
    # Zero-padded negatives put the sign first, then zeros fill the field ('-' + '008').
    if neg != 0 and zero_pad != 0:
        uart_write(45)       # '-'
        if width > 0:
            width = width - 1
    buf: uint8[32] = [0] * 32
    n: uint8 = 0
    if mag == 0:
        buf[0] = 48  # '0'
        n = 1
    else:
        while mag > 0:
            d: uint8 = uint8(mag % base)
            if d < 10:
                buf[n] = d + 48        # '0'..'9'
            elif flags & 0x01:
                buf[n] = d - 10 + 65   # 'A'..'F'
            else:
                buf[n] = d - 10 + 97   # 'a'..'f'
            mag = mag // base
            n = n + 1
    # Space-padded negatives keep the sign next to the digits, inside the padded field ('   -8').
    if neg != 0 and zero_pad == 0:
        buf[n] = 45          # '-'
        n = n + 1
    while n < width and n < 32:
        buf[n] = pad
        n = n + 1
    while n > 0:
        n = n - 1
        uart_write(buf[n])


@inline
def uart_available() -> uint8:
    # Returns 1 if a byte is waiting in the UART receive buffer (RXC0, bit 7 of UCSR0A)
    if UCSR0A[7]:
        return 1
    return 0


@inline
def uart_read_nb() -> uint8:
    # Non-blocking read: if a byte is available (RXC0=1) return it, otherwise return 0.
    if UCSR0A[7]:
        result: uint8 = UDR0.value
        return result
    return 0


@inline
def uart_read_byte_isr() -> uint8:
    # ISR-safe read: reads directly from UDR0 without polling UCSR0A.
    # Call this only when invoked from a USART_RX interrupt (RXC0 is guaranteed set).
    result: uint8 = UDR0.value
    return result


@inline
def uart_enable_rx_interrupt():
    # Enable RXCIE0 (bit 7 of UCSR0B) to fire USART_RX ISR on each received byte.
    # UCSR0B already has RXEN0=1, TXEN0=1 (0x18) set by uart_init.
    # Set bit 7 (RXCIE0) without disturbing other bits by OR-ing the full byte.
    UCSR0B[7] = 1


# NOT @inline: this is the body the USART_RX vector jumps to, so it has to be a function
# with an address. compile_isr() could not resolve it while it was inline, which meant
# uart_rx_irq_setup() -- the only way to turn the receive ring on -- refused to compile.
# Nothing called it, so the failure sat there unseen.
def uart_rx_isr():
    # Called from the USART_RX ISR (vector 0x0024 / word 0x0012).
    # Reads UDR0 and stores in ring buffer at _rx_head; advances head with wrap.
    # Drops byte silently if buffer is full (head+1 == tail).
    global _rx_head, _rx_tail, _rx_buf
    next_head: uint8 = (_rx_head + 1) & 0x3F
    if next_head != _rx_tail:
        _rx_buf[_rx_head] = UDR0.value
        _rx_head = next_head


@inline
def uart_rx_available() -> uint8:
    # Returns 1 if at least one byte is waiting in the ring buffer.
    global _rx_head, _rx_tail
    if _rx_head != _rx_tail:
        return 1
    return 0


@inline
def uart_rx_read() -> uint8:
    # Non-blocking ring-buffer read. Returns the next byte from the ring buffer
    # and advances tail. Returns 0 if the buffer is empty (check available() first).
    global _rx_head, _rx_tail, _rx_buf
    if _rx_head == _rx_tail:
        return 0
    data: uint8 = _rx_buf[_rx_tail]
    _rx_tail = (_rx_tail + 1) & 0x3F
    return data


@inline
def uart_rx_irq_setup(size: const[uint16] = 0):
    # Enable the receive-complete interrupt and global interrupts, and register the ISR that
    # fills the ring. After this the UART is buffered and uart_rx_count() is a real count.
    #
    # `size` is what the caller wants the buffer to hold, 0 meaning "whatever there is". The
    # ring is a fixed array and cannot be sized per program, so a caller asking for more than
    # it holds is refused HERE, where the number is, rather than being quietly given less.
    if size > 64:
        raise CompileError(
            "this UART's receive ring holds 64 bytes and cannot be sized per program: it is "
            "a fixed array in the HAL, allocated at compile time. Ask for 64 or fewer, or "
            "drain the ring more often -- a byte that arrives with the ring full is dropped.")
    UCSR0B[7] = 1        # receive-complete interrupt enable
    SREG[7] = 1          # SEI: enable global interrupts
    match __CHIP__.name:
        case "atmega2560":
            compile_isr(uart_rx_isr, 0x0032)
        case _:
            compile_isr(uart_rx_isr, 0x0024)

# How many bytes are waiting in the ring. uart_rx_available() answers "any at all" in one
# bit; a caller that wants to size a read needs the count, and a compatibility layer
# reporting in_waiting has nothing else to report.
@inline
def uart_rx_count() -> uint8:
    global _rx_head, _rx_tail
    return (_rx_head - _rx_tail) & 0x3F


# The ring's capacity, as a compile-time constant. A layer that takes a buffer size from the
# caller has to know what it can actually promise.
@inline
def uart_rx_buffer_size() -> uint8:
    return 64


# Read one byte from the ring, giving up after `ms` milliseconds; -1 means nothing arrived.
# A shared subroutine, not @inline: it is a loop, and every call site would carry a copy.
def uart_rx_read_timeout(ms: uint16) -> int16:
    left: uint16 = ms
    while left != 0:
        n: uint8 = 0
        while n < 100:
            if uart_rx_available():
                return int16(uart_rx_read())
            n = n + 1
            delay_us(9)
        left = left - 1
    if uart_rx_available():
        return int16(uart_rx_read())
    return -1


# The same with no ring: poll the receive-complete flag until a byte lands or the deadline
# passes. -1 means nothing arrived.
#
# The inner loop runs 100 times per millisecond and spends 9 us of calibrated delay plus its
# own test and decrement in each pass. Measured in avr8sharp at 16 MHz, a 100 ms timeout with
# nothing arriving takes 1 581 950 cycles, which is 98.9 ms: 1.1 % short. That is the accuracy
# on offer, and it is stated rather than implied. A blocking read that never returns is not a
# timeout, and every layer above had to pretend the timeout it was given did not exist.
def uart_read_timeout(ms: uint16) -> int16:
    left: uint16 = ms
    while left != 0:
        n: uint8 = 0
        while n < 100:
            if UCSR0A[7]:
                return int16(UDR0.value)
            n = n + 1
            delay_us(9)
        left = left - 1
    if UCSR0A[7]:
        return int16(UDR0.value)
    return -1


# Whether the data register is empty, so the byte written last has moved into the shift
# register and is on its way out. A flush() waits on this and then for one frame: TXC
# would say when the shift register itself is done, but it only means something once a
# write has cleared it, and clearing it is a write to UCSR0A that every UART write in
# every program would have to pay for.
@inline
def uart_tx_empty() -> uint8:
    if UCSR0A[5] == 0:
        return 0
    return 1


@inline
def uart_deinit():
    # RXEN/TXEN off: the pins go back to their port functions.
    UCSR0B.value = 0
