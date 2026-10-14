# -----------------------------------------------------------------------------
# PyMCU Standard Library & HAL Definitions
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# Licensed under the MIT License. See LICENSE for details.
# -----------------------------------------------------------------------------
#
# Facts about the CPU of the part that a layer needs and the layer must not decide for itself.
#
# mpy_arch() is the native .mpy architecture the part's build can load, spelled as mpy-cross
# takes it for -march, or None where it cannot load native code from .mpy files at all. It is
# what CircuitPython's microcontroller.cpu.architecture reports.
from pymcu.chips import __CHIP__
from pymcu.types import inline

if __CHIP__.name == "rp2040":
    from pymcu.hal.rp2040.cpu import mpy_arch
elif __CHIP__.name == "rp2350":
    from pymcu.hal.rp2350.cpu import mpy_arch
else:
    # An AVR, a PIC and a CH32V003 have no .mpy loader: the answer is None, as it is for any
    # CircuitPython build without native-code loading.
    @inline
    def mpy_arch():
        return None
