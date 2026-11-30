from pymcu.chips.atmega328p import TCCR0A, TCCR0B, TCNT0, TIMSK0, TIFR0, OCR0A
from pymcu.chips.atmega328p import TCCR1A, TCCR1B, TCNT1L, TCNT1H, TIMSK1, TIFR1, OCR1A, OCR1AL, OCR1AH
from pymcu.chips.atmega328p import TCCR2A, TCCR2B, TCNT2, TIMSK2, TIFR2, OCR2A
from pymcu.chips.atmega328p import SREG
from pymcu.chips import __CHIP__
from pymcu.types import uint8, uint16, uint32, inline, asm, compile_isr, Callable

# ---- millis() / micros() counter (Timer0 overflow, prescaler 64) ----
#
# Timer0 at 16 MHz, prescaler 64: overflow every 256 * 64 / 16000000 = 1024 us ~= 1 ms.
# _millis_count is incremented once per overflow by _millis_ovf_isr().
# millis() reads it under CLI/SEI guard so the 4-byte read is atomic.
# micros() approximates using the current TCNT0 value (each tick = 4 us).

_millis_count: uint32 = 0
_millis_ms: uint32 = 0
_millis_fract: uint8 = 0


def _millis_ovf_isr():
    # Non-inline: compiled once, placed at Timer0 OVF vector by millis_init().
    # _millis_count stays the RAW overflow count (micros() multiplies it by
    # 1024 us exactly). The millisecond counter gets the Arduino-style
    # fractional correction: one overflow is 1.024 ms, so counting overflows
    # as milliseconds ran 2.4% slow - a monotonic()-scheduled 1 s blink
    # measured 1024.1 ms on a real Uno. Each overflow adds 1 ms plus 3/125
    # of a millisecond carried in eighths.
    global _millis_count
    global _millis_ms
    global _millis_fract
    _millis_count = _millis_count + 1
    f: uint8 = _millis_fract + 3
    m: uint32 = _millis_ms + 1
    if f >= 125:
        f = f - 125
        m = m + 1
    _millis_fract = f
    _millis_ms = m

# ---- Timer0 (8-bit, shared with delay_ms / PWM OC0A/OC0B) ----

@inline
def _prescaler_cs_01(prescaler: uint16) -> uint8:
    if prescaler == 1:
        return 0x01
    elif prescaler == 8:
        return 0x02
    elif prescaler == 64:
        return 0x03
    elif prescaler == 256:
        return 0x04
    elif prescaler == 1024:
        return 0x05
    return 0x00

@inline
def timer0_init(prescaler: uint16):
    TCCR0A.value = 0x00
    TCCR0B.value = _prescaler_cs_01(prescaler)

@inline
def timer0_start():
    TIMSK0[0] = 1   # TOIE0 - overflow interrupt enable

@inline
def timer0_stop():
    TIMSK0[0] = 0
    TCCR0B.value = 0x00

@inline
def timer0_clear():
    TCNT0.value = 0

@inline
def timer0_counter() -> uint8:
    return TCNT0.value

@inline
def timer0_overflow() -> uint8:
    return TIFR0[0]   # TOV0

# Set Timer0 CTC compare value and enable CTC mode (WGM01=1 in TCCR0A).
# TIMSK0[1] = OCIE0A (compare match A interrupt enable).
# CTC vector: TIMER0_COMPA word 0x0E (byte 0x001C).
@inline
def timer0_set_compare(value: uint16):
    OCR0A.value = value & 0xFF
    TCCR0A.value = TCCR0A.value | 0x02   # WGM01 = 1 (CTC mode)
    TIMSK0[1] = 1                          # OCIE0A

@inline
def timer0_start_ctc():
    TIMSK0[1] = 1   # OCIE0A - compare match A interrupt enable

@inline
def timer0_stop_ctc():
    TIMSK0[1] = 0

# ---- Timer1 (16-bit, OC1A=PB1/D9, OC1B=PB2/D10) ----
# Prescalers: 1, 8, 64, 256, 1024
# OVF vector: 0x000d (word addr); ~0.5 Hz at 16 MHz, prescaler 1024, 16-bit wrap

@inline
def timer1_init(prescaler: uint16):
    TCCR1A.value = 0x00
    TCCR1B.value = _prescaler_cs_01(prescaler)

@inline
def timer1_start():
    TIMSK1[0] = 1   # TOIE1 - overflow interrupt enable

@inline
def timer1_stop():
    TIMSK1[0] = 0
    TCCR1B.value = 0x00

@inline
def timer1_clear():
    # AVR 16-bit write rule, same as timer1_set_compare below: HIGH byte first (into
    # TEMP), then the LOW byte, whose write commits the pair. Clearing low-first
    # committed TCNT1 as (stale TEMP << 8) | 0 -- after a set_compare(0x0B34) the
    # counter came out of clear() holding 0x0B00 -- and the TCNT1H = 0 that followed
    # only refilled TEMP.
    TCNT1H.value = 0
    TCNT1L.value = 0

@inline
def timer1_counter() -> uint16:
    # AVR 16-bit read rule: read LOW byte first (latches HIGH into TEMP register),
    # then read HIGH byte. Opposite of the write order.
    lo: uint8 = TCNT1L.value
    hi: uint8 = TCNT1H.value
    return lo + hi * 256

@inline
def timer1_overflow() -> uint8:
    return TIFR1[0]   # TOV1

# Set Timer1 CTC compare value and enable CTC mode (WGM12=1 in TCCR1B).
# TIMSK1[1] = OCIE1A (compare match A interrupt enable).
# CTC vector: TIMER1_COMPA word 0x0B (byte 0x0016).
@inline
def timer1_set_compare(value: uint16):
    # AVR 16-bit write rule: HIGH byte first (into TEMP register), then LOW byte.
    # Writing OCR1AL (0x88) triggers the atomic 16-bit update using _highByteTemp.
    # The high byte was placed into TEMP by writing OCR1AH (0x89).
    hi: uint8 = uint8(value >> 8)
    OCR1AH.value = hi
    lo: uint8 = uint8(value)
    OCR1AL.value = lo
    TCCR1B.value = TCCR1B.value | 0x08   # WGM12 = 1 (CTC mode)
    TIMSK1[1] = 1                          # OCIE1A

@inline
def timer1_start_ctc():
    TIMSK1[1] = 1   # OCIE1A

@inline
def timer1_stop_ctc():
    TIMSK1[1] = 0

# ---- Timer2 (8-bit async, OC2A=PB3/D11, OC2B=PD3/D3) ----
# Prescalers: 1, 8, 32, 64, 128, 256, 1024
# OVF vector: 0x0009 (word addr)

@inline
def timer2_init(prescaler: uint16):
    TCCR2A.value = 0x00
    TCCR2B.value = 0x00
    if prescaler == 1:
        TCCR2B.value = 0x01
    elif prescaler == 8:
        TCCR2B.value = 0x02
    elif prescaler == 32:
        TCCR2B.value = 0x03
    elif prescaler == 64:
        TCCR2B.value = 0x04
    elif prescaler == 128:
        TCCR2B.value = 0x05
    elif prescaler == 256:
        TCCR2B.value = 0x06
    elif prescaler == 1024:
        TCCR2B.value = 0x07

@inline
def timer2_start():
    TIMSK2[0] = 1   # TOIE2 - overflow interrupt enable

@inline
def timer2_stop():
    TIMSK2[0] = 0
    TCCR2B.value = 0x00

@inline
def timer2_clear():
    TCNT2.value = 0

@inline
def timer2_counter() -> uint8:
    return TCNT2.value

@inline
def timer2_overflow() -> uint8:
    return TIFR2[0]   # TOV2

# Set Timer2 CTC compare value and enable CTC mode (WGM21=1 in TCCR2A).
# TIMSK2[1] = OCIE2A (compare match A interrupt enable).
# CTC vector: TIMER2_COMPA word 0x07 (byte 0x000E).
@inline
def timer2_set_compare(value: uint16):
    OCR2A.value = value & 0xFF
    TCCR2A.value = TCCR2A.value | 0x02   # WGM21 = 1 (CTC mode)
    TIMSK2[1] = 1                          # OCIE2A

@inline
def timer2_start_ctc():
    TIMSK2[1] = 1   # OCIE2A

@inline
def timer2_stop_ctc():
    TIMSK2[1] = 0

# ---- timer_irq_setup: register a handler at the OVF vector via compile_isr ----
# compile_isr takes the BYTE address of the vector table entry (same as @interrupt).
# Timer0 OVF vector: byte 0x0020 (word 0x0010)
# Timer1 OVF vector: byte 0x001A (word 0x000D)
# Timer2 OVF vector: byte 0x0012 (word 0x0009)

@inline
def timer0_irq_setup(handler: Callable):
    TIMSK0[0] = 1
    SREG[7] = 1
    match __CHIP__.name:
        case "atmega32u4" | "atmega2560":
            compile_isr(handler, 0x002E)
        case _:
            compile_isr(handler, 0x0020)

@inline
def timer1_irq_setup(handler: Callable):
    TIMSK1[0] = 1
    SREG[7] = 1
    match __CHIP__.name:
        case "atmega32u4" | "atmega2560":
            compile_isr(handler, 0x0028)
        case _:
            compile_isr(handler, 0x001A)

@inline
def timer2_irq_setup(handler: Callable):
    TIMSK2[0] = 1
    SREG[7] = 1
    match __CHIP__.name:
        case "atmega2560":
            compile_isr(handler, 0x001E)
        case _:
            compile_isr(handler, 0x0012)

# ---- timer_irq_compa_setup: register a handler at the COMPA vector via compile_isr ----
# Timer0 COMPA vector: byte 0x001C (word 0x000E)
# Timer1 COMPA vector: byte 0x0016 (word 0x000B)
# Timer2 COMPA vector: byte 0x000E (word 0x0007)

@inline
def timer0_irq_compa_setup(handler: Callable):
    TIMSK0[1] = 1        # OCIE0A
    SREG[7] = 1          # SEI
    match __CHIP__.name:
        case "atmega32u4" | "atmega2560":
            compile_isr(handler, 0x002A)
        case _:
            compile_isr(handler, 0x001C)

@inline
def timer1_irq_compa_setup(handler: Callable):
    TIMSK1[1] = 1        # OCIE1A
    SREG[7] = 1          # SEI
    match __CHIP__.name:
        case "atmega32u4" | "atmega2560":
            compile_isr(handler, 0x0022)
        case _:
            compile_isr(handler, 0x0016)

@inline
def timer2_irq_compa_setup(handler: Callable):
    TIMSK2[1] = 1        # OCIE2A
    SREG[7] = 1          # SEI
    match __CHIP__.name:
        case "atmega2560":
            compile_isr(handler, 0x001A)
        case _:
            compile_isr(handler, 0x000E)


# ---- millis_init / millis / micros ----
#
# millis_init() configures Timer0 with prescaler 64 (normal mode) and registers
# _millis_ovf_isr at the Timer0 OVF vector (byte 0x0020).  Call once from main().
# Do NOT call if Timer0 is already in use for PWM or another purpose.
#
# millis() returns elapsed milliseconds since millis_init() was called.
# The count wraps to 0 after 2^32 - 1 ms (~49 days).
#
# micros() returns elapsed microseconds.  It combines the 32-bit overflow counter
# with the current TCNT0 value (each TCNT0 tick = 4 us at prescaler 64, 16 MHz).
# Accuracy: +/-4 us from the TCNT0 granularity.

@inline
def millis_init():
    # CS0[2:0] = 011 -> prescaler 64. TCCR0A is left alone: the counter overflows
    # every 256 clocks in normal mode and in the fast PWM mode a PWM on PD5/PD6 puts
    # it in, and clearing it here killed a PWM built before the time base (PyMCU#295).
    TCCR0B.value = 0x03   # prescaler 64
    TCNT0.value  = 0
    TIMSK0[0]    = 1      # TOIE0: enable Timer0 overflow interrupt
    SREG[7]      = 1      # SEI: enable global interrupts
    match __CHIP__.name:
        case "atmega32u4" | "atmega2560":
            compile_isr(_millis_ovf_isr, 0x002E)
        case _:
            compile_isr(_millis_ovf_isr, 0x0020)   # Timer0 OVF vector (byte address)


def _millis_fold_in_progress_overflow(ms: uint32, fract: uint8, tc: uint8, pending: uint8) -> uint32:
    # Non-inline on purpose, like _delay_1ms_avr_* below: this is the bulk of
    # millis()'s own body (a branch, two arithmetic ops, a compare), and
    # millis() is @inline -- every call site used to carry a full copy of it,
    # which overflowed flash on firmware that calls millis() from several
    # places (adafruit-bmp280-unmodified-loop's noopt build, PyMCU-rfc-time).
    # Shared once as a real subroutine, millis() itself stays the four
    # register reads under CLI/SEI plus one CALL.
    #
    # _millis_ms (read atomically by the caller) only advances when an
    # overflow completes, so by itself it can lag true elapsed time by
    # almost one whole overflow period (~1.024 ms): harmless amortized over
    # many overflows -- the ISR's fractional correction keeps the long-run
    # rate exact -- but up to ~0.1% on a single isolated reading, which is
    # what a caller timing one sleep() actually sees (a 10 ms sleep right
    # after millis_init() read back as 9). Close the gap the same way
    # micros() already does, by folding in how far the CURRENT,
    # not-yet-complete overflow has gotten: TCNT0 (tc, 4 us/tick) plus the
    # ms-fraction the ISR has already carried but not yet rounded into
    # _millis_ms (fract, in eighths of a ms -- 125 units = 1 ms, so *8 is
    # us). The two together cross 1000 us exactly when a whole extra
    # millisecond has genuinely elapsed since the last ISR run.
    if pending:
        # TOV0 is set but interrupts were off, so the ISR has not applied
        # this overflow yet: apply the same carry it would have, so tc
        # (already rolled over for the new period) is read against the
        # right base -- the same race micros() guards against below.
        if tc < 255:
            ms = ms + 1
            fract = fract + 3
            if fract >= 125:
                fract = fract - 125
                ms = ms + 1
    extra_us: uint16 = uint16(fract) * 8 + uint16(tc) * 4
    if extra_us >= 1000:
        ms = ms + 1
    return ms


@inline
def millis() -> uint32:
    asm("CLI")
    ms: uint32 = _millis_ms
    fract: uint8 = _millis_fract
    tc: uint8 = TCNT0.value
    pending: uint8 = TIFR0.value & 0x01
    asm("SEI")
    return _millis_fold_in_progress_overflow(ms, fract, tc, pending)


@inline
def micros() -> uint32:
    # millis * 1024 (each overflow = 1024 us) + TCNT0 * 4.
    # CLI stops the ISR from bumping _millis_count mid-read, but the HARDWARE
    # counter keeps running and can overflow while interrupts are off: TCNT0
    # then reads small while _millis_count is still the old value, and the
    # result jumps ~1024 us BACKWARD once per overflow window. Any uint32
    # ticks()-start wait that samples across that edge wraps to ~4.29e9 and
    # ends instantly. The Arduino-style correction: with TOV0 pending and
    # TCNT0 already rolled over, count the overflow ourselves.
    asm("CLI")
    t: uint32 = _millis_count
    tc: uint8 = TCNT0.value
    pending: uint8 = TIFR0.value & 0x01
    asm("SEI")
    if pending:
        if tc < 255:
            t = t + 1
    ticks: uint32 = uint32(tc)
    return (t << 10) + (ticks << 2)

