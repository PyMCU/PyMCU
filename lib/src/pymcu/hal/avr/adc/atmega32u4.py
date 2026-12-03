from pymcu.types import uint8, uint16, inline
from pymcu.chips.atmega32u4 import ADMUX, ADCSRA, ADCSRB, ADCL, ADCH
from pymcu.exceptions import CompileError


# ATmega32U4 analog inputs. The part has twelve, on three ports, and its mux is six bits
# wide: MUX4:0 are in ADMUX and MUX5 is bit 5 of ADCSRB. The ATmega328P's table knows
# neither, so a Leonardo that asked for A0 was refused and one that asked for channel 0
# by number read PF0 through a table written for PC0.
#
# The value returned here is ADMUX with MUX5 carried in bit 5. That bit is ADLAR in the
# register and this HAL never left-adjusts, so adc_select() takes it out and writes it to
# ADCSRB, where MUX5 happens to sit at the same bit position.
#
# A pin is named as pymcu.hal.gpio.Pin takes it: the register name ("PF7"), the Arduino
# Leonardo and Micro analog name ("A0"), their board number (18) or the converter's own
# channel number (7). Channels 2 and 3 do not exist on this part.
#
# External channels: REFS1:0 = 01 (AVcc). Datasheet table 24-4.
@inline
def adc_channel_admux(channel) -> uint8:
    match channel:
        case "PF7" | "A0" | 7 | 18:
            return 0x47
        case "PF6" | "A1" | 6 | 19:
            return 0x46
        case "PF5" | "A2" | 5 | 20:
            return 0x45
        case "PF4" | "A3" | 4 | 21:
            return 0x44
        case "PF1" | "A4" | 1 | 22:
            return 0x41
        case "PF0" | "A5" | 0 | 23:
            return 0x40
        case "PD4" | "A6" | 8 | 24:
            return 0x60
        case "PD7" | "A7" | 10 | 25:
            return 0x62
        case "PB4" | "A8" | 11 | 26:
            return 0x63
        case "PB5" | "A9" | 12 | 27:
            return 0x64
        case "PB6" | "A10" | 13 | 28:
            return 0x65
        case "PD6" | "A11" | 9 | 29:
            return 0x61
        case "TEMP":
            # Die temperature sensor: MUX5:0 = 100111, and the datasheet requires the
            # internal 2.56 V reference for it (REFS1:0 = 11).
            return 0xE7
        case "VBG":
            # The 1.1 V bandgap against AVcc: MUX5:0 = 011110.
            return 0x5E
        case _:
            raise CompileError(
                "this pin has no ADC channel. On the ATmega32U4 the analog inputs are PF0, "
                "PF1, PF4 to PF7, PD4, PD6, PD7 and PB4 to PB6, spelled by register name, "
                "by Arduino Leonardo name (\"A0\" to \"A11\"), by board number (18 to 29) "
                "or by channel number (0, 1, 4 to 13); the internal sources are \"TEMP\" "
                "(the die temperature sensor) and \"VBG\" (the 1.1 V bandgap). Pass one of "
                "those, or read the signal through a pin that has a channel.")


# ADMUX and MUX5 together: one without the other selects a different input.
@inline
def adc_select(admux_val: uint8):
    if admux_val & 0x20:
        ADCSRB[5] = 1
    else:
        ADCSRB[5] = 0
    ADMUX.value = admux_val & 0xDF


@inline
def adc_init(admux_val: uint8):
    # Prescaler 128 (ADPS = 111): 125 kHz at 16 MHz.
    adc_select(admux_val)
    ADCSRA.value = 0x87


# The supply rail in millivolts, measured against the 1.1 V bandgap. Same arithmetic as
# the ATmega328P's; the bandgap is at another mux position and MUX5 has to be clear.
def adc_measure_vcc_mv() -> uint16:
    ADCSRB[5] = 0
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
