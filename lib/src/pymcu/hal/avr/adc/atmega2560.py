from pymcu.types import uint8, uint16, inline
from pymcu.chips.atmega2560 import ADMUX, ADCSRA, ADCSRB, ADCL, ADCH
from pymcu.exceptions import CompileError


# ATmega2560 analog inputs. Sixteen of them, PF0 to PF7 and PK0 to PK7, behind a six-bit
# mux: MUX4:0 are in ADMUX and MUX5 is bit 3 of ADCSRB. The ATmega328P's table, which this
# part used to share, got "A0" to "A5" right by coincidence and nothing else: it refused
# "PF0", which is what board.A0 is on an Arduino Mega, refused A6 to A15, and answered
# channel 8 with the mux value of the 328P's temperature sensor, which this die does not
# have.
#
# The value returned here is ADMUX with MUX5 carried in bit 5. That bit is ADLAR in the
# register and this HAL never left-adjusts, so adc_select() takes it out and writes it to
# ADCSRB.
#
# A pin is named as pymcu.hal.gpio.Pin takes it: the register name ("PF0"), the Arduino
# Mega analog name ("A0"), its board number (54) or the converter's own channel number (0).
#
# External channels: REFS1:0 = 01 (AVcc). Datasheet table 26-4.
@inline
def adc_channel_admux(channel) -> uint8:
    match channel:
        case "PF0" | "A0" | 0 | 54:
            return 0x40
        case "PF1" | "A1" | 1 | 55:
            return 0x41
        case "PF2" | "A2" | 2 | 56:
            return 0x42
        case "PF3" | "A3" | 3 | 57:
            return 0x43
        case "PF4" | "A4" | 4 | 58:
            return 0x44
        case "PF5" | "A5" | 5 | 59:
            return 0x45
        case "PF6" | "A6" | 6 | 60:
            return 0x46
        case "PF7" | "A7" | 7 | 61:
            return 0x47
        case "PK0" | "A8" | 8 | 62:
            return 0x60
        case "PK1" | "A9" | 9 | 63:
            return 0x61
        case "PK2" | "A10" | 10 | 64:
            return 0x62
        case "PK3" | "A11" | 11 | 65:
            return 0x63
        case "PK4" | "A12" | 12 | 66:
            return 0x64
        case "PK5" | "A13" | 13 | 67:
            return 0x65
        case "PK6" | "A14" | 14 | 68:
            return 0x66
        case "PK7" | "A15" | 15 | 69:
            return 0x67
        case "VBG":
            # The 1.1 V bandgap against AVcc: MUX5:0 = 011110.
            return 0x5E
        case _:
            raise CompileError(
                "this pin has no ADC channel. On the ATmega2560 the analog inputs are PF0 "
                "to PF7 and PK0 to PK7, spelled by register name, by Arduino Mega name "
                "(\"A0\" to \"A15\"), by board number (54 to 69) or by channel number (0 to "
                "15); the internal source is \"VBG\" (the 1.1 V bandgap). This part has no "
                "temperature sensor. Pass one of those, or read the signal through a pin "
                "that has a channel.")


# ADMUX and MUX5 together: one without the other selects a different input.
@inline
def adc_select(admux_val: uint8):
    if admux_val & 0x20:
        ADCSRB[3] = 1
    else:
        ADCSRB[3] = 0
    ADMUX.value = admux_val & 0xDF


@inline
def adc_init(admux_val: uint8):
    # Prescaler 128 (ADPS = 111): 125 kHz at 16 MHz.
    adc_select(admux_val)
    ADCSRA.value = 0x87


# The supply rail in millivolts, measured against the 1.1 V bandgap. Same arithmetic as
# the ATmega328P's; the bandgap is at another mux position and MUX5 has to be clear.
def adc_measure_vcc_mv() -> uint16:
    ADCSRB[3] = 0
    ADMUX.value = 0x5E
    ADCSRA[6] = 1
    while ADCSRA[6]:
        pass
    lo0: uint8 = ADCL.value
    hi0: uint8 = ADCH.value
    ADCSRA[6] = 1
    while ADCSRA[6]:
        pass
    lo: uint8 = ADCL.value
    hi: uint8 = ADCH.value
    raw: uint16 = lo + hi * 256
    if raw == 0:
        return 0
    return uint16(1125300 // raw)
