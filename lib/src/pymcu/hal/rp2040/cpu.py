# -----------------------------------------------------------------------------
# PyMCU Standard Library & HAL Definitions
# Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
#
# SPDX-License-Identifier: MIT
# Licensed under the MIT License. See LICENSE for details.
# -----------------------------------------------------------------------------
from pymcu.types import inline


@inline
def mpy_arch():
    # Cortex-M0+ (Thumb-1): py/persistentcode.h picks MP_NATIVE_ARCH_ARMV6M.
    return "armv6m"
