/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_AXI_DMAC_H
#define HW_ARM_IPK_AXI_DMAC_H

#include "hw/qdev-core.h"

#define TYPE_IPK_AXI_DMAC "ipk-axi-dmac"

void ipk_axi_dmac_service(DeviceState *dev);

#endif
