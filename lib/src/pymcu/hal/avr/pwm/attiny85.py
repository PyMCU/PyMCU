from pymcu.chips.attiny85 import DDRB, PORTB, OCR0A, OCR0B, TCCR0A, TCCR0B, TCCR1
from pymcu.exceptions import CompileError
from pymcu.chips import __FREQ__
from pymcu.types import uint8, uint16, inline, ptr, const, claim

# ATtiny85/45/25 PWM HAL
#
# Available PWM output pins:
#   PB0 -- Timer0 OC0A (Fast PWM, COM0A1=1, WGM01:00=11)
#   PB1 -- Timer0 OC0B (Fast PWM, COM0B1=1, WGM01:00=11)
#   PB4 -- Timer1 OC1B (Fast PWM, PWM1B=1 in TCCR1, COM1B1=1)
#
# Note: PB1 can also be Timer1 OC1A, but OC0B and OC1A share the same pin.
#       Use Timer0 (PB1=OC0B) for simple 8-bit PWM; Timer1 OC1A uses PB1 too.
#
# TCCR0A bits:
#   COM0A1:COM0A0 = 10 (non-inverting on OC0A=PB0): TCCR0A |= 0x80
#   COM0B1:COM0B0 = 10 (non-inverting on OC0B=PB1): TCCR0A |= 0x20
#   WGM01:WGM00   = 11 (Fast PWM mode):             TCCR0A |= 0x03
# TCCR0B prescaler 64: 0x03
#
# For Timer1 OC1B on PB4:
#   TCCR1 bits: PWM1B=bit6=1, COM1B1=bit5=1, CS1[3:0]=prescaler
#   OCR1B shares register with OCR0A (data 0x49); use OCR0A or OCR1B (same)

@inline
def pwm_select_ocr(pin: const) -> ptr[uint8]:
    match pin:
        case "PB0":
            return OCR0A
        case "PB1":
            return OCR0B
        case "PB4":
            # OCR1B shares the physical register with OCR0A (data 0x49).
            return OCR0A
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


# Every compare register this chip exposes for PWM is 8 bits (OCR0A, OCR0B, and
# OCR1B which shares OCR0A's address), so there is no TEMP byte in the write path
# and nothing to clear. Defined so the shared PWM class can call it unconditionally;
# it folds to nothing.
@inline
def pwm_clear_ocr_high(pin: const):
    match pin:
        case _:
            pass


@inline
def pwm_select_tccr_b(pin: const) -> ptr[uint8]:
    match pin:
        case "PB0" | "PB1":
            return TCCR0B
        case "PB4":
            return TCCR1
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")

@inline
def pwm_select_start_val(pin: const) -> uint8:
    match pin:
        case "PB0" | "PB1":
            pwm_claim_prescaler(pin, 0x03)
            return 0x03   # Timer0 prescaler 64
        case "PB4":
            pwm_claim_prescaler(pin, 0x67)
            return 0x67   # Timer1 PWM1B|COM1B1|prescaler 64
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


# ATtiny85 prescaler lookup (8 MHz internal oscillator assumed).
# Five discrete PWM frequencies per timer:
#   Timer0 (8 MHz / prescaler / 256):
#     /1   ->  31250 Hz   CS=0x01
#     /8   ->   3906 Hz   CS=0x02
#     /64  ->    488 Hz   CS=0x03
#     /256 ->    122 Hz   CS=0x04
#     /1024->     30 Hz   CS=0x05
#   Timer1 (TCCR1 layout, PWM1B|COM1B1 = 0x60, CS1 in bits 3:0):
#     /1   ->  31250 Hz   0x61
#     /2   ->  15625 Hz   0x62
#     /4   ->   7812 Hz   0x63
#     /8   ->   3906 Hz   0x64
#     /16  ->   1953 Hz   0x65
#     /32  ->    976 Hz   0x66
#     /64  ->    488 Hz   0x67 (default)
#     /128 ->    244 Hz   0x68
#     /256 ->    122 Hz   0x69
#     /512 ->     61 Hz   0x6A
#     /1024->     30 Hz   0x6B
@inline
def pwm_prescaler_for_freq(pin: const, freq: uint16) -> uint8:
    match pin:
        case "PB0" | "PB1":
            # Timer0: CS[2:0] in TCCR0B
            if freq > 3906:
                pwm_claim_prescaler(pin, 0x01)
                return 0x01
            elif freq > 488:
                pwm_claim_prescaler(pin, 0x02)
                return 0x02
            elif freq > 122:
                pwm_claim_prescaler(pin, 0x03)
                return 0x03
            elif freq > 30:
                pwm_claim_prescaler(pin, 0x04)
                return 0x04
            else:
                pwm_claim_prescaler(pin, 0x05)
                return 0x05
        case "PB4":
            # Timer1: TCCR1 = PWM1B(0x40)|COM1B1(0x20)|CS1[3:0]
            if freq > 15625:
                pwm_claim_prescaler(pin, 0x61)
                return 0x61
            elif freq > 7812:
                pwm_claim_prescaler(pin, 0x62)
                return 0x62
            elif freq > 3906:
                pwm_claim_prescaler(pin, 0x63)
                return 0x63
            elif freq > 1953:
                pwm_claim_prescaler(pin, 0x64)
                return 0x64
            elif freq > 976:
                pwm_claim_prescaler(pin, 0x65)
                return 0x65
            elif freq > 488:
                pwm_claim_prescaler(pin, 0x66)
                return 0x66
            elif freq > 244:
                pwm_claim_prescaler(pin, 0x67)
                return 0x67
            elif freq > 122:
                pwm_claim_prescaler(pin, 0x68)
                return 0x68
            elif freq > 61:
                pwm_claim_prescaler(pin, 0x69)
                return 0x69
            elif freq > 30:
                pwm_claim_prescaler(pin, 0x6A)
                return 0x6A
            else:
                pwm_claim_prescaler(pin, 0x6B)
                return 0x6B
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


@inline
def pwm_init_raw(pin: const, ocr: uint8, off: uint8, prescaler: uint8, invert: const[uint8] = 0):
    match pin:
        case "PB0":
            # Timer0 OC0A: Fast PWM non-inverting
            # TCCR0A = COM0A1 | WGM01 | WGM00 = 0x83
            DDRB[0] = 1
            OCR0A.value = ocr
            TCCR0A.value = 0xC3 if invert else 0x83
            TCCR0B.value = prescaler
        case "PB1":
            # Timer0 OC0B: Fast PWM non-inverting
            # TCCR0A = COM0B1 | WGM01 | WGM00 = 0x23
            DDRB[1] = 1
            OCR0B.value = ocr
            TCCR0A.value = 0x33 if invert else 0x23
            TCCR0B.value = prescaler
        case "PB4":
            # Timer1 OC1B: Fast PWM mode via PWM1B bit and COM1B1
            # TCCR1: PWM1B=bit6, COM1B1=bit5, COM1B0=bit4, CS1[3:0]=prescaler
            DDRB[4] = 1
            OCR0A.value = ocr   # OCR1B shares physical register with OCR0A
            TCCR1.value = prescaler
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")
    if off:
        pwm_disconnect(pin)


# The 8-bit entry every HAL user has: duty 0 is off, 255 is fully on, and a value in
# between is high for duty + 1 of 256 counts (fast PWM sets at BOTTOM and clears on the
# match, inclusive). Written out rather than routed through pwm_init_raw with a flag:
# a run-time duty then computed the flag and branched on it twice (+30 bytes on the
# duty-zero fixture). The exact 16-bit path is pwm_u16_steps + pwm_init_raw.
@inline
def pwm_init(pin: const, duty: uint8, prescaler: uint8, invert: const[uint8] = 0):
    match pin:
        case "PB0":
            # Timer0 OC0A: Fast PWM non-inverting
            # TCCR0A = COM0A1 | WGM01 | WGM00 = 0x83
            DDRB[0] = 1
            OCR0A.value = duty
            TCCR0A.value = 0xC3 if invert else 0x83
            TCCR0B.value = prescaler
        case "PB1":
            # Timer0 OC0B: Fast PWM non-inverting
            # TCCR0A = COM0B1 | WGM01 | WGM00 = 0x23
            DDRB[1] = 1
            OCR0B.value = duty
            TCCR0A.value = 0x33 if invert else 0x23
            TCCR0B.value = prescaler
        case "PB4":
            # Timer1 OC1B: Fast PWM mode via PWM1B bit and COM1B1
            # TCCR1: PWM1B=bit6, COM1B1=bit5, COM1B0=bit4, CS1[3:0]=prescaler
            DDRB[4] = 1
            OCR0A.value = duty   # OCR1B shares physical register with OCR0A
            TCCR1.value = prescaler
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")
    if duty == 0:
        pwm_disconnect(pin)


# A 16-bit duty (0..65535 = 0..100 %, what CircuitPython and MicroPython speak) as the
# number of counts the pin is high per period on this channel, 0..256 on the 8-bit
# channels: round(duty * 256 / 65535). The compare register then holds steps - 1, since
# fast PWM is high for OCR + 1 counts, and 0 steps means off. Measured before this
# existed: every duty came out 1/256 above what was asked, 50.4 % for 32768
# (pymcu-circuitpython#30). Rounding without a 16-bit overflow: the high byte plus the
# top bit of the low byte.
@inline
def pwm_u16_steps(pin: const, duty_u16: uint16) -> uint16:
    match pin:
        case _:
            return (duty_u16 >> 8) + ((duty_u16 >> 7) & 1)



# duty 0 means off, and OCRx = BOTTOM is not off: in fast PWM the output is set at
# BOTTOM and cleared on compare match, so OCRx = 0 leaves a one-prescaled-clock
# pulse in every 256. Off is the compare output disconnected and the pin driven
# low. duty 255 needs nothing: OCRx = MAX holds the output constantly high.
#
# Timer0 keeps its COM bits in TCCR0A (OC0A bits 7:6, OC0B bits 5:4); Timer1 keeps
# COM1B1:0 in TCCR1 bits 5:4, the same register as its prescaler, so start() after
# a stop() reconnects OC1B -- call set_duty() again to leave it off.
@inline
def pwm_disconnect(pin: const):
    match pin:
        case "PB0":
            TCCR0A.value = TCCR0A.value & 0x3F
            PORTB[0] = 0
        case "PB1":
            TCCR0A.value = TCCR0A.value & 0xCF
            PORTB[1] = 0
        case "PB4":
            TCCR1.value = TCCR1.value & 0xCF
            PORTB[4] = 0
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


@inline
def pwm_connect(pin: const, invert: const[uint8] = 0):
    match pin:
        case "PB0":
            TCCR0A.value = TCCR0A.value | (0xC0 if invert else 0x80)
        case "PB1":
            TCCR0A.value = TCCR0A.value | (0x30 if invert else 0x20)
        case "PB4":
            TCCR1.value = TCCR1.value | (0x30 if invert else 0x20)
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


# deinit(): the pin back to an input, no pull-up; pwm_disconnect has already taken the
# compare output off the pin and cleared the port bit.
@inline
def pwm_release(pin: const):
    match pin:
        case "PB0":
            DDRB[0] = 0
        case "PB1":
            DDRB[1] = 0
        case "PB4":
            DDRB[4] = 0
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")



# See atmega328p.pwm_claim_prescaler: PB0 and PB1 share Timer0's prescaler; PB4 has
# Timer1 to itself on this part, so there is nothing to claim there.
@inline
def pwm_claim_prescaler(pin: const, code: uint8):
    match pin:
        case "PB0" | "PB1":
            claim("Timer0 prescaler (PB0 and PB1 share it)", code, pin,
                  "The two channels of one timer run at one frequency. Timer0 codes: 1 = 31250 Hz, "
                  "2 = 3906 Hz, 3 = 488 Hz, 4 = 122 Hz, 5 = 30 Hz. Ask both for the same "
                  "frequency, or move one to PB4 (Timer1)")
        case "PB4":
            pass
        case _:
            raise CompileError("PWM: unsupported pin -- use PB0, PB1 (Timer0) or PB4 (Timer1)")


# --------------------------------------------------------------------------- #
# The exact-frequency path, which this part does not have
# --------------------------------------------------------------------------- #
#
# On the ATmega family a Timer1 channel can run in a mode whose TOP is a register, so it
# reaches any frequency instead of five buckets. This part's timers have no such mode wired
# to a pin here, so the predicate is a constant 0 and the whole branch folds away in the
# facade. The bodies exist so that the facade has one shape on every AVR.
@inline
def pwm_uses_exact_t1(pin: const, freq: uint16) -> uint8:
    return 0


@inline
def pwm_t1_exact_init(pin: const, freq: uint16, duty_u16: uint16, invert: const[uint8] = 0):
    raise CompileError(
        "this chip has no PWM channel that can take an arbitrary frequency: its timers run "
        "from a fixed set of prescalers with a fixed period, so the frequencies on offer are "
        "the buckets pymcu.hal.pwm already picks between. Ask for one of those.")


@inline
def pwm_t1_exact_steps(freq: uint16, duty_u16: uint16) -> uint16:
    return 0


@inline
def pwm_t1_exact_write_ocr(pin: const, value: uint16):
    pass


@inline
def pwm_t1_exact_top(freq: uint16) -> uint16:
    return 0


@inline
def pwm_t1_exact_period(freq: uint16) -> uint32:
    return 1


@inline
def pwm_t1_exact_read_ocr(pin: const) -> uint16:
    return 0


@inline
def pwm_t1_exact_retune(pin: const, freq: uint16) -> uint16:
    return 0


@inline
def pwm_t1_exact_start_val(freq: uint16) -> uint8:
    return 0


@inline
def pwm_t1_exact_is_off(pin: const) -> uint8:
    return 1


@inline
def pwm_t1_exact_frequency(freq: uint16) -> uint16:
    return freq


# The frequency a channel actually emits, which is not the one asked for: the period is 256
# counts and the prescaler is one of a fixed set. Every layer above used to report the
# request.
@inline
def pwm_bucket_frequency(pin: const, freq: uint16) -> uint16:
    if freq == 0:
        return uint16(__FREQ__ // (64 * 256))
    if freq > 22097:
        return uint16(__FREQ__ // 256)
    elif freq > 2762:
        return uint16(__FREQ__ // (8 * 256))
    elif freq > 488:
        return uint16(__FREQ__ // (64 * 256))
    elif freq > 122:
        return uint16(__FREQ__ // (256 * 256))
    else:
        return uint16(__FREQ__ // (1024 * 256))


# The facade asks every chip module to vet the pin; this one's own matches refuse the pins it
# does not have, so there is nothing more to check.
@inline
def pwm_check_pin(pin: const):
    pass
