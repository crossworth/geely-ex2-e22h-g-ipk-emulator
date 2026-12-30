/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_I2S_H
#define HW_ARM_IPK_I2S_H

#include "hw/qdev-core.h"

#define TYPE_IPK_I2S "ipk-i2s"

void ipk_i2s_set_nco(DeviceState *dev, uint32_t nco);

#endif
