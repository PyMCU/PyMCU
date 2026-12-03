from pymcu.chips.atmega328p import TCCR0A, TCCR0B, OCR0A, OCR0B
from pymcu.chips.atmega328p import TCCR1A, TCCR1B, OCR1AL, OCR1BL, OCR1AH, OCR1BH, ICR1L, ICR1H
from pymcu.chips.atmega328p import TCNT1L, TCNT1H
from pymcu.chips.atmega328p import TCCR2A, TCCR2B, OCR2A, OCR2B
from pymcu.chips.atmega328p import DDRD, DDRB, PORTD, PORTB
from pymcu.chips.atmega2560 import DDRG, PORTG, DDRH, PORTH
from pymcu.chips import __CHIP__, __TIMEBASE__, __FREQ__
from pymcu.exceptions import CompileError
from pymcu.types import uint8, uint16, uint32, inline, ptr, const, claim


# --------------------------------------------------------------------------- #
# Which pin carries which timer channel
# --------------------------------------------------------------------------- #
#
# The timer registers sit at the same addresses on the ATmega328P family, the ATmega32U4
# and the ATmega2560, so the channel code above is one implementation. What the chip decides
# is which pins are PWM pins and which port bit each one is. No pin name means two channels
# on any of the three, so every `case` above lists the pin of each chip that carries that
# channel (OC0A is PD6 or PB7; OC0B is PD5, PD0 or PG5; OC1A is PB1 or PB5; OC1B is PB2
# or PB6; OC2A is PB3 or PB4; OC2B is PD3 or PH6) and pwm_check_pin refuses the ones the
# chip being built for does not have.
@inline
def pwm_check_pin(pin: const):
    match __CHIP__.name:
        case "atmega32u4":
            # Timer0 and Timer1 only: the part has no Timer2. OC1C, Timer3 and Timer4
            # (PC6, PC7, PD7) are not supported yet.
            match pin:
                case "PB7" | "PD0" | "PB5" | "PB6":
                    pass
                case _:
                    raise CompileError("PWM: unsupported pin -- on the ATmega32U4 use PB7 (OC0A), PD0 (OC0B), PB5 (OC1A) or PB6 (OC1B). PC6, PC7 and PD7 (OC1C, Timer3, Timer4) are not supported yet")
        case "atmega2560":
            # PWM on the Timer3, Timer4 and Timer5 pins (PE3 to PE5, PH3 to PH5, PL3 to PL5)
            # and on OC1C (PB7 is shared with OC0A) is not supported yet.
            match pin:
                case "PB7" | "PG5" | "PB5" | "PB6" | "PB4" | "PH6":
                    pass
                case _:
                    raise CompileError("PWM: unsupported pin -- on the ATmega2560 use PB7 (OC0A), PG5 (OC0B), PB5 (OC1A), PB6 (OC1B), PB4 (OC2A) or PH6 (OC2B). The Timer3, Timer4 and Timer5 pins are not supported yet")
        case _:
            match pin:
                case "PD6" | "PD5" | "PB1" | "PB2" | "PB3" | "PD3":
                    pass
                case _:
                    raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


@inline
def pwm_ddr_set(pin: const):
    match pin:
        case "PD6":
            DDRD[6] = 1
        case "PD5":
            DDRD[5] = 1
        case "PD0":
            DDRD[0] = 1
        case "PB1":
            DDRB[1] = 1
        case "PB2":
            DDRB[2] = 1
        case "PB3":
            DDRB[3] = 1
        case "PD3":
            DDRD[3] = 1
        case "PB4":
            DDRB[4] = 1
        case "PB5":
            DDRB[5] = 1
        case "PB6":
            DDRB[6] = 1
        case "PB7":
            DDRB[7] = 1
        case "PG5":
            DDRG[5] = 1
        case "PH6":
            DDRH[6] = 1
        case _:
            raise CompileError("PWM: unsupported pin")


@inline
def pwm_ddr_clear(pin: const):
    match pin:
        case "PD6":
            DDRD[6] = 0
        case "PD5":
            DDRD[5] = 0
        case "PD0":
            DDRD[0] = 0
        case "PB1":
            DDRB[1] = 0
        case "PB2":
            DDRB[2] = 0
        case "PB3":
            DDRB[3] = 0
        case "PD3":
            DDRD[3] = 0
        case "PB4":
            DDRB[4] = 0
        case "PB5":
            DDRB[5] = 0
        case "PB6":
            DDRB[6] = 0
        case "PB7":
            DDRB[7] = 0
        case "PG5":
            DDRG[5] = 0
        case "PH6":
            DDRH[6] = 0
        case _:
            raise CompileError("PWM: unsupported pin")


@inline
def pwm_port_clear(pin: const):
    match pin:
        case "PD6":
            PORTD[6] = 0
        case "PD5":
            PORTD[5] = 0
        case "PD0":
            PORTD[0] = 0
        case "PB1":
            PORTB[1] = 0
        case "PB2":
            PORTB[2] = 0
        case "PB3":
            PORTB[3] = 0
        case "PD3":
            PORTD[3] = 0
        case "PB4":
            PORTB[4] = 0
        case "PB5":
            PORTB[5] = 0
        case "PB6":
            PORTB[6] = 0
        case "PB7":
            PORTB[7] = 0
        case "PG5":
            PORTG[5] = 0
        case "PH6":
            PORTH[6] = 0
        case _:
            raise CompileError("PWM: unsupported pin")


# Compile-time (pin, freq) -> TCCRxB CS value.
# Selects the smallest prescaler whose resulting frequency is >= freq.
# Five discrete frequencies at 16 MHz:
#   prescaler  1 ->  62500 Hz
#   prescaler  8 ->   7812 Hz
#   prescaler 64 ->    976 Hz  (default)
#   prescaler 256->    244 Hz
#   prescaler 1024->    61 Hz
# Timer2 uses a different CS encoding from Timer0/Timer1.
@inline
def pwm_prescaler_for_freq(pin: const, freq: uint16) -> uint8:
    match pin:
        case "PD6" | "PB7" | "PD5" | "PD0" | "PG5":
            # Timer0 is also the millisecond time base (millis(), ticks_ms(),
            # monotonic(), asyncio), which runs it at prescaler 64 and counts its
            # overflows. Any other prescaler here runs that clock at the wrong rate:
            # measured on an Arduino Uno, 5000 Hz on PD6 made monotonic() run 8.44
            # times too fast (PyMCU#295). So with the time base in the program the
            # only frequency on these two pins is the 976 Hz bucket, and the request
            # is refused where it is written. A run-time frequency cannot be checked
            # here and is refused too.
            if __TIMEBASE__ and (freq <= 488 or freq > 2762):
                raise CompileError(
                    "PWM: PD5/PD6 (Arduino D5/D6) share Timer0 with the millisecond time "
                    "base (millis, ticks_ms, monotonic, asyncio), which fixes its prescaler "
                    "at 64: the only PWM frequency on these pins is then 976 Hz (any "
                    "request between 489 and 2762 Hz, or the default). For this frequency "
                    "use PD3/PB3 (D3/D11, Timer2) or PB1/PB2 (D9/D10, Timer1).")
            # Timer0: CS[2:0] = 001/010/011/100/101. Thresholds are the geometric
            # midpoints between achievable frequencies: the chosen prescaler is
            # always the nearest one.
            if freq > 22097:
                pwm_claim_prescaler(pin, 0x01)
                return 0x01
            elif freq > 2762:
                pwm_claim_prescaler(pin, 0x02)
                return 0x02
            elif freq > 488:
                pwm_claim_prescaler(pin, 0x03)
                return 0x03
            elif freq > 122:
                pwm_claim_prescaler(pin, 0x04)
                return 0x04
            else:
                pwm_claim_prescaler(pin, 0x05)
                return 0x05
        case "PB1" | "PB5" | "PB2" | "PB6":
            # Timer1 Fast PWM 8-bit: WGM12 must stay set (bit3); CS in bits 2:0
            if freq > 22097:
                pwm_claim_prescaler(pin, 0x09)
                return 0x09
            elif freq > 2762:
                pwm_claim_prescaler(pin, 0x0A)
                return 0x0A
            elif freq > 488:
                pwm_claim_prescaler(pin, 0x0B)
                return 0x0B
            elif freq > 122:
                pwm_claim_prescaler(pin, 0x0C)
                return 0x0C
            else:
                pwm_claim_prescaler(pin, 0x0D)
                return 0x0D
        case "PB3" | "PB4" | "PD3" | "PH6":
            # Timer2: CS encoding 001(1) 010(8) 011(32) 100(64) 101(128) 110(256)
            # 111(1024) -- unlike Timer0/1 it also has /32 and /128, so it gets
            # 1953 Hz and 488 Hz buckets the other timers cannot reach.
            if freq > 22097:
                pwm_claim_prescaler(pin, 0x01)
                return 0x01
            elif freq > 3906:
                pwm_claim_prescaler(pin, 0x02)
                return 0x02
            elif freq > 1381:
                pwm_claim_prescaler(pin, 0x03)
                return 0x03
            elif freq > 690:
                pwm_claim_prescaler(pin, 0x04)
                return 0x04
            elif freq > 345:
                pwm_claim_prescaler(pin, 0x05)
                return 0x05
            elif freq > 122:
                pwm_claim_prescaler(pin, 0x06)
                return 0x06
            else:
                pwm_claim_prescaler(pin, 0x07)
                return 0x07
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


# OCR1A and OCR1B are 16-bit, and every 16-bit timer register on this chip shares
# one TEMP byte: writing the low byte commits TEMP as the high byte. Writing only
# OCR1AL therefore commits whatever the last 16-bit write on Timer1 left in TEMP,
# so a program that also drives Timer1 through the timer or servo HAL lands a duty
# far above TOP, the compare never matches, and the pin stays driven for the whole
# period. Measured: after a servo pulse leaves 0x0B in TEMP, PWM("PB1", 128) reads
# back OCR1A = 2944 and sits at 256/256 ticks high instead of 128/256.
#
# Clearing the high byte immediately before the low one makes the committed value
# 0x00:duty whatever TEMP held. Timer0 and Timer2 have 8-bit compare registers with
# no TEMP in the path, so this folds away entirely on their four channels.
#
# The two stores have to stay adjacent: a 16-bit timer access between them (from an
# ISR, say) would clobber TEMP again. That hazard is shared with _write16 in the
# servo HAL and is not addressed here.
@inline
def pwm_clear_ocr_high(pin: const):
    match pin:
        case "PB1" | "PB5":
            OCR1AH.value = 0
        case "PB2" | "PB6":
            OCR1BH.value = 0


# Compile-time pin -> OCR register pointer.
# The result is stored as self._ocr so set_duty() is a single register write.
@inline
def pwm_select_ocr(pin: const) -> ptr[uint8]:
    match pin:
        case "PD6" | "PB7":
            return OCR0A
        case "PD5" | "PD0" | "PG5":
            return OCR0B
        case "PB1" | "PB5":
            return OCR1AL
        case "PB2" | "PB6":
            return OCR1BL
        case "PB3" | "PB4":
            return OCR2A
        case "PD3" | "PH6":
            return OCR2B
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


# Compile-time pin -> TCCRxB register pointer (for start/stop).
@inline
def pwm_select_tccr_b(pin: const) -> ptr[uint8]:
    match pin:
        case "PD6" | "PB7" | "PD5" | "PD0" | "PG5":
            return TCCR0B
        case "PB1" | "PB5" | "PB2" | "PB6":
            return TCCR1B
        case "PB3" | "PB4" | "PD3" | "PH6":
            return TCCR2B
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


# Compile-time pin -> TCCRxB value that starts (enables) the PWM.
@inline
def pwm_select_start_val(pin: const) -> uint8:
    match pin:
        case "PD6" | "PB7" | "PD5" | "PD0" | "PG5":
            pwm_claim_prescaler(pin, 0x03)
            return 0x03
        case "PB1" | "PB5" | "PB2" | "PB6":
            pwm_claim_prescaler(pin, 0x0A)
            return 0x0A
        case "PB3" | "PB4" | "PD3" | "PH6":
            pwm_claim_prescaler(pin, 0x04)
            return 0x04
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


@inline
def pwm_init_raw(pin: const, ocr: uint8, off: uint8, prescaler: uint8, invert: const[uint8] = 0):
    # TCCRxA is shared by both channels of a timer: the COM bits are OR-ed in so
    # initializing OC1B does not silently disconnect an already-running OC1A
    # (Arduino's analogWrite on D9+D10 together froze D9 before this). The two
    # channels of one timer necessarily share WGM and prescaler.
    match pin:
        case "PD6" | "PB7":
            # Timer0 OC0A: Fast PWM non-inverting, WGM01:00=11 -> TCCR0A=0x83
            pwm_ddr_set(pin)
            OCR0A.value = ocr
            TCCR0A.value = TCCR0A.value | (0xC3 if invert else 0x83)
            TCCR0B.value = prescaler
        case "PD5" | "PD0" | "PG5":
            # Timer0 OC0B: Fast PWM non-inverting, WGM01:00=11 -> TCCR0A=0x23
            pwm_ddr_set(pin)
            OCR0B.value = ocr
            TCCR0A.value = TCCR0A.value | (0x33 if invert else 0x23)
            TCCR0B.value = prescaler
        case "PB1" | "PB5":
            # Timer1 OC1A: Fast PWM 8-bit (WGM=0101), COM1A1=1
            pwm_ddr_set(pin)
            OCR1AH.value = 0          # see pwm_clear_ocr_high: TEMP commits with the low byte
            OCR1AL.value = ocr
            TCCR1A.value = TCCR1A.value | (0xC1 if invert else 0x81)
            TCCR1B.value = prescaler
        case "PB2" | "PB6":
            # Timer1 OC1B: Fast PWM 8-bit, COM1B1=1
            pwm_ddr_set(pin)
            OCR1BH.value = 0          # see pwm_clear_ocr_high: TEMP commits with the low byte
            OCR1BL.value = ocr
            TCCR1A.value = TCCR1A.value | (0x31 if invert else 0x21)
            TCCR1B.value = prescaler
        case "PB3" | "PB4":
            # Timer2 OC2A: Fast PWM non-inverting, WGM21:20=11 -> TCCR2A=0x83
            pwm_ddr_set(pin)
            OCR2A.value = ocr
            TCCR2A.value = TCCR2A.value | (0xC3 if invert else 0x83)
            TCCR2B.value = prescaler
        case "PD3" | "PH6":
            # Timer2 OC2B: Fast PWM non-inverting, WGM21:20=11 -> TCCR2A=0x23
            pwm_ddr_set(pin)
            OCR2B.value = ocr
            TCCR2A.value = TCCR2A.value | (0x33 if invert else 0x23)
            TCCR2B.value = prescaler
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")
    if off:
        pwm_disconnect(pin)


# The 8-bit entry every HAL user has: duty 0 is off, 255 is fully on, and a value in
# between is high for duty + 1 of 256 counts (fast PWM sets at BOTTOM and clears on the
# match, inclusive). Written out rather than routed through pwm_init_raw with a flag:
# a run-time duty then computed the flag and branched on it twice (+30 bytes on the
# duty-zero fixture). The exact 16-bit path is pwm_u16_steps + pwm_init_raw.
@inline
def pwm_init(pin: const, duty: uint8, prescaler: uint8, invert: const[uint8] = 0):
    # TCCRxA is shared by both channels of a timer: the COM bits are OR-ed in so
    # initializing OC1B does not silently disconnect an already-running OC1A
    # (Arduino's analogWrite on D9+D10 together froze D9 before this). The two
    # channels of one timer necessarily share WGM and prescaler.
    match pin:
        case "PD6" | "PB7":
            # Timer0 OC0A: Fast PWM non-inverting, WGM01:00=11 -> TCCR0A=0x83
            pwm_ddr_set(pin)
            OCR0A.value = duty
            TCCR0A.value = TCCR0A.value | (0xC3 if invert else 0x83)
            TCCR0B.value = prescaler
        case "PD5" | "PD0" | "PG5":
            # Timer0 OC0B: Fast PWM non-inverting, WGM01:00=11 -> TCCR0A=0x23
            pwm_ddr_set(pin)
            OCR0B.value = duty
            TCCR0A.value = TCCR0A.value | (0x33 if invert else 0x23)
            TCCR0B.value = prescaler
        case "PB1" | "PB5":
            # Timer1 OC1A: Fast PWM 8-bit (WGM=0101), COM1A1=1
            pwm_ddr_set(pin)
            OCR1AH.value = 0          # see pwm_clear_ocr_high: TEMP commits with the low byte
            OCR1AL.value = duty
            TCCR1A.value = TCCR1A.value | (0xC1 if invert else 0x81)
            TCCR1B.value = prescaler
        case "PB2" | "PB6":
            # Timer1 OC1B: Fast PWM 8-bit, COM1B1=1
            pwm_ddr_set(pin)
            OCR1BH.value = 0          # see pwm_clear_ocr_high: TEMP commits with the low byte
            OCR1BL.value = duty
            TCCR1A.value = TCCR1A.value | (0x31 if invert else 0x21)
            TCCR1B.value = prescaler
        case "PB3" | "PB4":
            # Timer2 OC2A: Fast PWM non-inverting, WGM21:20=11 -> TCCR2A=0x83
            pwm_ddr_set(pin)
            OCR2A.value = duty
            TCCR2A.value = TCCR2A.value | (0xC3 if invert else 0x83)
            TCCR2B.value = prescaler
        case "PD3" | "PH6":
            # Timer2 OC2B: Fast PWM non-inverting, WGM21:20=11 -> TCCR2A=0x23
            pwm_ddr_set(pin)
            OCR2B.value = duty
            TCCR2A.value = TCCR2A.value | (0x33 if invert else 0x23)
            TCCR2B.value = prescaler
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")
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



# duty 0 means off, and OCRx = BOTTOM is not off. In fast PWM the output is set
# at BOTTOM and cleared on compare match, so OCRx = 0 leaves a one-prescaled-clock
# pulse in every 256 -- about 0.4%, a visibly dim LED (ATmega328P 15.7.3). Off is
# the compare output disconnected and the pin driven low, which is also what
# Arduino's analogWrite(pin, 0) does. The other extreme needs nothing: OCRx = MAX
# holds the output constantly high, so duty 255 is already 100%.
#
# The COM bits live in TCCRxA, which the two channels of a timer share, so only
# this channel's pair is touched: OCxA is bits 7:6, OCxB is bits 5:4.
@inline
def pwm_disconnect(pin: const):
    match pin:
        case "PD6" | "PB7":
            TCCR0A.value = TCCR0A.value & 0x3F
            pwm_port_clear(pin)
        case "PD5" | "PD0" | "PG5":
            TCCR0A.value = TCCR0A.value & 0xCF
            pwm_port_clear(pin)
        case "PB1" | "PB5":
            TCCR1A.value = TCCR1A.value & 0x3F
            pwm_port_clear(pin)
        case "PB2" | "PB6":
            TCCR1A.value = TCCR1A.value & 0xCF
            pwm_port_clear(pin)
        case "PB3" | "PB4":
            TCCR2A.value = TCCR2A.value & 0x3F
            pwm_port_clear(pin)
        case "PD3" | "PH6":
            TCCR2A.value = TCCR2A.value & 0xCF
            pwm_port_clear(pin)
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


# Reconnect the compare output after a duty of 0 disconnected it. Non-inverting
# fast PWM is COMxA1 (bit 7) or COMxB1 (bit 5) with the low COM bit clear.
@inline
def pwm_connect(pin: const, invert: const[uint8] = 0):
    match pin:
        case "PD6" | "PB7":
            TCCR0A.value = TCCR0A.value | (0xC0 if invert else 0x80)
        case "PD5" | "PD0" | "PG5":
            TCCR0A.value = TCCR0A.value | (0x30 if invert else 0x20)
        case "PB1" | "PB5":
            TCCR1A.value = TCCR1A.value | (0xC0 if invert else 0x80)
        case "PB2" | "PB6":
            TCCR1A.value = TCCR1A.value | (0x30 if invert else 0x20)
        case "PB3" | "PB4":
            TCCR2A.value = TCCR2A.value | (0xC0 if invert else 0x80)
        case "PD3" | "PH6":
            TCCR2A.value = TCCR2A.value | (0x30 if invert else 0x20)
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")


# deinit(): the pin back to an input, no pull-up. pwm_disconnect has already taken the
# compare output off the pin and cleared the port bit, so clearing the direction bit is
# all that is left; leaving it an output is how a released pin kept driving a load.
@inline
def pwm_release(pin: const):
    pwm_ddr_clear(pin)




# The two channels of one timer share its prescaler: whoever writes TCCRxB last sets the
# frequency of both. Measured on an Arduino Uno: PWM("PD5", 128, 5000) then
# PWM("PD6", 128, 100) left both pins at 61 Hz with nothing said (PyMCU#300). The PWM class
# claims the prescaler it is about to program under the timer's key, and the compiler
# refuses a second channel asking for another one, where it is written. A run-time
# prescaler has nothing to claim and goes through. Emits nothing.
@inline
def pwm_claim_prescaler(pin: const, code: uint8):
    match pin:
        case "PD6" | "PB7" | "PD5" | "PD0" | "PG5":
            claim("Timer0 prescaler (PD5 and PD6 share it)", code, pin,
                  "The two channels of one timer run at one frequency. Timer0 codes: 1 = 62500 Hz, "
                  "2 = 7812 Hz, 3 = 976 Hz, 4 = 244 Hz, 5 = 61 Hz. Ask both for the same "
                  "frequency, or move one to PB1/PB2 (Timer1) or PB3/PD3 (Timer2)")
        case "PB1" | "PB5" | "PB2" | "PB6":
            claim("Timer1 prescaler (PB1 and PB2 share it)", code, pin,
                  "The two channels of one timer run at one frequency. Timer1 codes: 9 = 62500 Hz, "
                  "10 = 7812 Hz, 11 = 976 Hz, 12 = 244 Hz, 13 = 61 Hz. Ask both for the same "
                  "frequency, or move one to PD5/PD6 (Timer0) or PB3/PD3 (Timer2)")
        case "PB3" | "PB4" | "PD3" | "PH6":
            claim("Timer2 prescaler (PB3 and PD3 share it)", code, pin,
                  "The two channels of one timer run at one frequency. Timer2 codes: 1 = 62500 Hz, "
                  "2 = 7812 Hz, 3 = 1953 Hz, 4 = 976 Hz, 5 = 488 Hz, 6 = 244 Hz, 7 = 61 Hz. Ask "
                  "both for the same frequency, or move one to PD5/PD6 (Timer0) or PB1/PB2 (Timer1)")
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")

# --------------------------------------------------------------------------- #
# Timer1 at an exact frequency
# --------------------------------------------------------------------------- #
#
# The eight-bit fast PWM the rest of this module uses gives Timer1 five frequencies and
# nothing between: 62500, 7812, 976, 244 and 61 Hz. Asking for 50 gets 61, which is what a
# servo idiom runs into -- measured, PWM("PB1", freq=50) put a 16 384 us period on the pin
# and the layer above reported the 50 that was asked for.
#
# Mode 14 (fast PWM, TOP = ICR1) reaches any frequency the prescaler can divide to, and its
# compare registers are the full 16 bits, so a 50 Hz period is 40 000 counts of 0.5 us
# instead of 256 counts of 64 us: a servo gets about 2000 steps of angle where it had 16.
#
# This is a SECOND path, taken only when the frequency asked for is not one of the five
# buckets, so every program that asks for a bucket compiles to the byte it always did.
# Collapsing the two into one is PyMCU#304.

# The prescaler for an exact frequency: the smallest divider whose period still fits in the
# 16-bit TOP register, because a smaller divider means more counts and finer duty.
# Every intermediate here is written as a 32-bit local on purpose. The clock over a low
# frequency is millions, and the divider times the frequency is tens of millions, neither of
# which fits in the 16 bits these arguments are: folded, the compiler evaluates them at full
# width and the code is right, and UNFOLDED the same expressions truncate. That is not a
# theoretical worry -- with the optimizer off, PWMOut(D9, frequency=50).frequency read 8
# instead of 50 and every servo angle followed it, which is what the unoptimized differential
# axis caught.
@inline
def pwm_t1_exact_divider(freq: uint16) -> uint16:
    clk: uint32 = uint32(__FREQ__)
    f: uint32 = uint32(freq)
    if clk // f <= 65536:
        return 1
    if clk // (8 * f) <= 65536:
        return 8
    if clk // (64 * f) <= 65536:
        return 64
    if clk // (256 * f) <= 65536:
        return 256
    return 1024


@inline
def pwm_t1_exact_cs(freq: uint16) -> uint8:
    if pwm_t1_exact_divider(freq) == 1:
        return 0x01
    if pwm_t1_exact_divider(freq) == 8:
        return 0x02
    if pwm_t1_exact_divider(freq) == 64:
        return 0x03
    if pwm_t1_exact_divider(freq) == 256:
        return 0x04
    return 0x05


# TOP: one less than the number of counts in a period.
@inline
def pwm_t1_exact_top(freq: uint16) -> uint16:
    if freq == 0:
        raise CompileError(
            "a PWM frequency of zero has no period. Ask for a frequency, or leave it out to "
            "take the pin's default.")
    if uint32(__FREQ__) // (1024 * uint32(freq)) < 2:
        raise CompileError(
            "this PWM frequency is too low for Timer1. With the slowest prescaler the period "
            "register still has to hold the whole period, which at this clock bottoms out "
            "near 0.25 Hz. Ask for a higher frequency.")
    if uint32(__FREQ__) // uint32(freq) < 4:
        raise CompileError(
            "this PWM frequency is too high for Timer1 to resolve. A period of fewer than "
            "four counts leaves no duty cycle to speak of; at this clock that is anything "
            "above a quarter of the CPU clock. Ask for a lower frequency.")
    return uint16(uint32(__FREQ__) // (uint32(pwm_t1_exact_divider(freq)) * uint32(freq)) - 1)


# The frequency the timer will actually run at, which is not always the one asked for: the
# period register is an integer. 50 Hz at 16 MHz is exact; 1000 Hz is 1000.0 Hz; an awkward
# one lands within a count.
@inline
def pwm_t1_exact_frequency(freq: uint16) -> uint16:
    """The frequency this path emits, which is the one asked for.

    The period register is an integer, so what the pin really carries is
    clk / (divider * (top + 1)) with top + 1 = clk // (divider * freq), and that differs from
    the request by at most one part in the period count. pwm_t1_exact_top refuses a frequency
    whose period is under four counts, so the worst case is a quarter and the ordinary case is
    nothing: 50 Hz at 16 MHz is 40 000 counts and exact, 1 kHz is 2 000 and exact.

    It used to compute clk / (divider * (top + 1)) here, reading both back through their
    helpers. Unoptimized that came out as 8 -- the clock over two million, which is the
    FREQUENCY times the period, not the divider times it -- so PWMOut(D9, frequency=50)
    reported 8 and every servo angle followed. Both helpers are right on their own on both
    axes; it was reading them into one expression that was not. Returning the request needs
    no arithmetic at all and is the same answer wherever the period divides evenly.
    """
    return freq


# 1 when this pin and frequency want the exact path: a Timer1 channel asking for something
# the eight-bit buckets do not already give exactly.
@inline
def pwm_uses_exact_t1(pin: const, freq: uint16) -> uint8:
    match pin:
        case "PB1" | "PB5" | "PB2" | "PB6":
            if freq == 0 or freq == 62500 or freq == 7812 or freq == 976 or freq == 244 or freq == 61:
                return 0
            return 1
        case _:
            return 0


# The compare value for a 16-bit duty against this period. 0 is off and is handled by the
# caller; 65535 is the whole period.
@inline
def pwm_t1_exact_steps(freq: uint16, duty_u16: uint16) -> uint16:
    return uint16((uint32(pwm_t1_exact_top(freq)) + 1) * uint32(duty_u16) // 65536)


@inline
def pwm_t1_exact_write_ocr(pin: const, value: uint16):
    # Every 16-bit register on this timer commits through one shared TEMP byte, so the high
    # byte goes first and the low byte commits the pair.
    match pin:
        case "PB1" | "PB5":
            OCR1AH.value = uint8(value >> 8)
            OCR1AL.value = uint8(value)
        case "PB2" | "PB6":
            OCR1BH.value = uint8(value >> 8)
            OCR1BL.value = uint8(value)
        case _:
            raise CompileError("PWM: the exact-frequency path is Timer1 only -- PB1 or PB2")


@inline
def pwm_t1_exact_init(pin: const, freq: uint16, duty_u16: uint16, invert: const[uint8] = 0):
    # Two claims, because this mode shares two registers between the timer's channels.
    #
    # The prescaler, under the same key the bucket path uses, so that a bucket channel and an
    # exact one cannot share the timer: they are different modes and the second would
    # reprogram the first. The codes are offset by 100 so they never read as a bucket code.
    #
    # And the period, which in this mode lives in ICR1: one register for both channels, so
    # two exact channels at different frequencies are refused even when their prescalers
    # agree. The prescaler claim alone let PWM("PB1", 128, 5000) and PWM("PB2", 128, 100)
    # through, which is two periods in one register.
    pwm_claim_prescaler(pin, 100 + pwm_t1_exact_cs(freq))
    claim("Timer1 period (PB1 and PB2 share ICR1)", freq, pin,
          "In the mode that honours a frequency exactly, the period is one register for both "
          "of the timer's channels, so they run at one frequency. Ask both for the same one, "
          "or move one to PD5/PD6 (Timer0) or PB3/PD3 (Timer2)")
    match pin:
        case "PB1" | "PB5":
            pwm_ddr_set(pin)
        case "PB2" | "PB6":
            pwm_ddr_set(pin)
        case _:
            raise CompileError("PWM: the exact-frequency path is Timer1 only -- PB1 or PB2")
    # Mode 14: WGM13 and WGM12 in TCCR1B, WGM11 in TCCR1A, WGM10 clear.
    TCCR1B.value = 0x18 | pwm_t1_exact_cs(freq)
    ICR1H.value = uint8(pwm_t1_exact_top(freq) >> 8)
    ICR1L.value = uint8(pwm_t1_exact_top(freq))
    pwm_t1_exact_write_ocr(pin, pwm_t1_exact_steps(freq, duty_u16))
    if pwm_t1_exact_steps(freq, duty_u16) == 0:
        # A compare value of zero in fast PWM still emits a one-clock pulse every period, so
        # off is the output disconnected, not the register at the bottom.
        TCCR1A.value = TCCR1A.value | 0x02
    else:
        match pin:
            case "PB1" | "PB5":
                TCCR1A.value = (TCCR1A.value | 0x02) | (0xC0 if invert else 0x80)
            case "PB2" | "PB6":
                TCCR1A.value = (TCCR1A.value | 0x02) | (0x30 if invert else 0x20)
            case _:
                raise CompileError("PWM: the exact-frequency path is Timer1 only -- PB1 or PB2")


# This channel's 16-bit compare value, low byte first.
@inline
def pwm_t1_exact_read_ocr(pin: const) -> uint16:
    match pin:
        case "PB1" | "PB5":
            lo: uint8 = OCR1AL.value
            hi: uint8 = OCR1AH.value
            return uint16(hi) * 256 + lo
        case "PB2" | "PB6":
            lo: uint8 = OCR1BL.value
            hi: uint8 = OCR1BH.value
            return uint16(hi) * 256 + lo
        case _:
            raise CompileError("PWM: the exact-frequency path is Timer1 only -- PB1 or PB2")


# The period count (TOP + 1) for a frequency, with no compile-time guard in it: the same
# divider choice pwm_t1_exact_divider makes, written as comparisons against compile-time
# thresholds so a frequency that is only known at run time costs one division and raises no
# "guard could not be verified" warning. With a constant frequency it folds to the constant
# pwm_t1_exact_top(freq) + 1 is. Only a channel that set_freq() retunes ever reaches it with
# a run-time frequency.
@inline
def pwm_t1_exact_period(freq: uint16) -> uint32:
    f: uint32 = uint32(freq)
    if f >= uint32(__FREQ__ // 65537 + 1):
        return uint32(__FREQ__) // f
    if f >= uint32(__FREQ__ // (8 * 65537) + 1):
        return uint32(__FREQ__ // 8) // f
    if f >= uint32(__FREQ__ // (64 * 65537) + 1):
        return uint32(__FREQ__ // 64) // f
    if f >= uint32(__FREQ__ // (256 * 65537) + 1):
        return uint32(__FREQ__ // 256) // f
    return uint32(__FREQ__ // 1024) // f


# Retune an exact channel to a frequency that arrives at run time: the prescaler and the
# period register, chosen the way pwm_t1_exact_divider and pwm_t1_exact_top choose them at
# compile time. Each divider's lowest frequency is a compile-time constant (the smallest f
# with clk // (divider * f) <= 65536), so picking one is four comparisons, and the period is
# the one division left: (clk // divider) // freq, 32 by 16 bits. The counter restarts, so a
# period shorter than where it stood cannot run it past TOP to the 16-bit wrap. Returns the
# new TOP, which the caller keeps to rescale duty cycles against. freq must not be zero;
# the layer above refuses it first.
#
# Both channels of the timer share the period, so a channel whose sibling also runs on this
# path is refused, the way the bucket path refuses retuning a shared prescaler: the claim
# below is the construction's claim on ICR1, made again with 0 for "set at run time".
@inline
def pwm_t1_exact_retune(pin: const, freq: uint16) -> uint16:
    claim("Timer1 period (PB1 and PB2 share ICR1)", 0, pin,
          "In the mode that honours a frequency exactly, the period is one register for both "
          "of the timer's channels, so retuning one retunes the other and changes its duty "
          "cycle. Retune only a channel that has Timer1 to itself, or move the other one to "
          "PD5/PD6 (Timer0) or PB3/PD3 (Timer2)")
    f: uint32 = uint32(freq)
    top: uint32 = 0
    if f >= uint32(__FREQ__ // 65537 + 1):
        TCCR1B.value = 0x19
        top = uint32(__FREQ__) // f - 1
    elif f >= uint32(__FREQ__ // (8 * 65537) + 1):
        TCCR1B.value = 0x1A
        top = uint32(__FREQ__ // 8) // f - 1
    elif f >= uint32(__FREQ__ // (64 * 65537) + 1):
        TCCR1B.value = 0x1B
        top = uint32(__FREQ__ // 64) // f - 1
    elif f >= uint32(__FREQ__ // (256 * 65537) + 1):
        TCCR1B.value = 0x1C
        top = uint32(__FREQ__ // 256) // f - 1
    else:
        TCCR1B.value = 0x1D
        top = uint32(__FREQ__ // 1024) // f - 1
    ICR1H.value = uint8(top >> 8)
    ICR1L.value = uint8(top)
    TCNT1H.value = 0
    TCNT1L.value = 0
    return uint16(top)


@inline
def pwm_t1_exact_start_val(freq: uint16) -> uint8:
    return uint8(0x18 | pwm_t1_exact_cs(freq))


# Whether this channel's compare value is zero, which in this mode means "off". The bucket
# path can read the single compare byte; here the value is 16 bits, and a compare of 256
# would have looked off by its low byte alone.
@inline
def pwm_t1_exact_is_off(pin: const) -> uint8:
    match pin:
        case "PB1" | "PB5":
            if OCR1AH.value == 0 and OCR1AL.value == 0:
                return 1
            return 0
        case "PB2" | "PB6":
            if OCR1BH.value == 0 and OCR1BL.value == 0:
                return 1
            return 0
        case _:
            raise CompileError("PWM: the exact-frequency path is Timer1 only -- PB1 or PB2")


# The frequency a channel actually emits when it takes the bucket path: the eight-bit period
# is 256 counts, so it is the clock over the prescaler over 256. It is NOT the frequency
# asked for, and every layer above used to report that one -- measured, PWMOut(D6, 5000)
# emitted 7812 Hz and said 5000.
#
# freq = 0 means the pin's own default, which is the prescaler pwm_select_start_val picks.
@inline
def pwm_bucket_frequency(pin: const, freq: uint16) -> uint16:
    if freq == 0:
        return uint16(__FREQ__ // (64 * 256))
    match pin:
        case "PD6" | "PB7" | "PD5" | "PD0" | "PG5" | "PB1" | "PB5" | "PB2" | "PB6":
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
        case "PB3" | "PB4" | "PD3" | "PH6":
            if freq > 22097:
                return uint16(__FREQ__ // 256)
            elif freq > 3906:
                return uint16(__FREQ__ // (8 * 256))
            elif freq > 1381:
                return uint16(__FREQ__ // (32 * 256))
            elif freq > 690:
                return uint16(__FREQ__ // (64 * 256))
            elif freq > 345:
                return uint16(__FREQ__ // (128 * 256))
            elif freq > 122:
                return uint16(__FREQ__ // (256 * 256))
            else:
                return uint16(__FREQ__ // (1024 * 256))
        case _:
            raise CompileError("PWM: unsupported pin -- use PD6, PD5 (Timer0), PB1, PB2 (Timer1) or PB3, PD3 (Timer2)")
