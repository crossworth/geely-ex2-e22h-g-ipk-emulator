/*
 * Shared ARK1668E Mali job interfaces.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#ifndef HW_ARM_IPK_MALI_H
#define HW_ARM_IPK_MALI_H

#include "exec/hwaddr.h"

typedef struct MaliMmu MaliMmu;

enum {
    MALI_TILE_SIDE = 16,
    MALI_PLB_CHUNK = 512,
    MALI_PLB_HEADER = 32,
    MALI_PLB_STATE = 1,
    MALI_PLB_TRIANGLE = 2,
    MALI_PLB_NEXT = 3,
    MALI_GP_JUMP = 0xf0000000,
    MALI_GP_MAX_COMMANDS = 32768,
};

typedef enum MaliJobResult {
    MALI_JOB_DONE,
    MALI_JOB_INVALID,
    MALI_JOB_BUS_ERROR,
} MaliJobResult;

bool mali_access(MaliMmu *mmu, hwaddr addr, void *bytes, unsigned size,
                 bool write);
MaliJobResult mali_vertex_list(MaliMmu *mmu, hwaddr start, hwaddr end);
MaliJobResult mali_primitive_list(MaliMmu *mmu, hwaddr start, hwaddr end,
                                  hwaddr heap, hwaddr heap_end);
static inline unsigned mali_tiled_index(unsigned x, unsigned y)
{
    static const uint8_t spread[] = {
        0, 1, 4, 5, 16, 17, 20, 21, 64, 65, 68, 69, 80, 81, 84, 85,
    };

    return spread[x ^ y] | (spread[y] << 1);
}

static inline float mali_float(uint32_t bits)
{
    float value;

    memcpy(&value, &bits, sizeof(value));
    return value;
}

static inline uint32_t mali_float_bits(float value)
{
    uint32_t bits;

    memcpy(&bits, &value, sizeof(bits));
    return bits;
}

#endif
