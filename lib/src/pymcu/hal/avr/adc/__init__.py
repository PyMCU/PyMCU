# -----------------------------------------------------------------------------
# PyMCU Standard Library & HAL Definitions
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# Licensed under the MIT License. See LICENSE for details.
# -----------------------------------------------------------------------------
#
# AVR ADC facade -- pymcu.hal.avr.adc
# Module-level conditional import selects the chip implementation.
# -----------------------------------------------------------------------------
from pymcu.chips import __CHIP__
from pymcu.types import uint8, uint16, inline, Callable, const
from pymcu.exceptions import CompileError

if __CHIP__.name == "attiny2313" or __CHIP__.name == "attiny4313":
    # These parts have NO analog-to-digital converter. They used to fall through to the else
    # and compile the ATmega328P's, so a program built clean and wrote ADMUX and ADCSRA to
    # 0x7C and 0x7A, addresses that are not converter registers on this die. The ROM
    # snapshot's foreign-register check is what found it: producing a binary is not producing
    # a binary for this chip.
    raise CompileError(
        "this chip has no ADC. The ATtiny 2313 and 4313 have no analog-to-digital converter, "
        "so pymcu.hal.adc cannot read one. Use a part that has one (the ATtiny 25/45/85 and "
        "the ATmega parts do), or read the signal with an external converter over SPI or I2C.")
elif __CHIP__.name == "attiny85" or __CHIP__.name == "attiny45" or __CHIP__.name == "attiny25":
    from pymcu.hal.avr.adc.attiny85 import adc_channel_admux, adc_init, adc_select, adc_start, adc_read, adc_start_int, adc_read_result, adc_irq_setup, adc_read_u16, adc_reference_millivolts, adc_reference_volts, adc_measure_vcc_mv
elif __CHIP__.name == "atmega32u4":
    # Starting a conversion and reading it back are the ATmega328P's, register for register.
    # Which input is converted is not: twelve channels behind a six-bit mux.
    from pymcu.hal.avr.adc.atmega328p import adc_start, adc_read, adc_start_int, adc_read_result, adc_irq_setup, adc_read_u16, adc_reference_millivolts, adc_reference_volts
    from pymcu.hal.avr.adc.atmega32u4 import adc_channel_admux, adc_init, adc_select, adc_measure_vcc_mv
elif __CHIP__.name == "atmega2560":
    # As on the ATmega32U4: the conversion is the 328P's, the choice of input is not.
    from pymcu.hal.avr.adc.atmega328p import adc_start, adc_read, adc_start_int, adc_read_result, adc_irq_setup, adc_read_u16, adc_reference_millivolts, adc_reference_volts
    from pymcu.hal.avr.adc.atmega2560 import adc_channel_admux, adc_init, adc_select, adc_measure_vcc_mv
else:
    from pymcu.hal.avr.adc.atmega328p import adc_channel_admux, adc_init, adc_select, adc_start, adc_read, adc_start_int, adc_read_result, adc_irq_setup, adc_read_u16, adc_reference_millivolts, adc_reference_volts, adc_measure_vcc_mv


class AnalogPin:
    """Analog input pin, zero-cost abstraction (all methods @inline)."""

    # Unannotated: the channel is named by register name, Arduino name, board number or
    # channel number, so `str` was wrong for four of the six spellings. Declaring it `const`
    # would say what the match needs, but the declaration check is stricter than the fold and
    # refuses machine.ADC(Pin(...)), which folds and works (PyMCU#318).
    def __init__(self, channel):
        self._admux = adc_channel_admux(channel)
        adc_init(self._admux)

    @inline
    def start(self):
        adc_select(self._admux)
        adc_start()

    @inline
    def read(self) -> uint16:
        adc_select(self._admux)
        return adc_read()

    @inline
    def start_conversion(self):
        adc_select(self._admux)
        adc_start_int()

    @inline
    def read_result(self) -> uint16:
        return adc_read_result()

    @inline
    def irq(self, handler: Callable):
        adc_irq_setup(handler)

    @inline
    def read_u16(self) -> uint16:
        adc_select(self._admux)
        return adc_read_u16()

    # The voltage this converter measures against, in millivolts. A compile-time constant:
    # the caller that turns a reading into volts pays nothing for asking.
    @inline
    def reference_millivolts(self) -> uint16:
        return adc_reference_millivolts()

    # The same reference in volts. A float literal, so the volts = value * vref / 65535 a
    # CircuitPython program writes folds its constants instead of calling __divsf3.
    @inline
    def reference_volts(self) -> float:
        return adc_reference_volts()

    # The supply rail in millivolts, measured against the internal bandgap. Costs two
    # conversions and leaves ADMUX on the bandgap channel, so re-select before reading a pin.
    @inline
    def measure_supply_millivolts(self) -> uint16:
        return adc_measure_vcc_mv()
