/*
 * Decoded Utgard render states and job-local texture memory.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#ifndef HW_ARM_IPK_MALI_FRAGMENT_H
#define HW_ARM_IPK_MALI_FRAGMENT_H

#include "ipk-mali.h"

typedef struct MaliTexture MaliTexture;
typedef float MaliColor __attribute__((vector_size(16)));

/* Render state and texture memory belong to the active pixel-processor job. */
typedef struct MaliFragmentJob {
    MaliMmu *mmu;
    GHashTable *states, *textures;
    size_t texture_bytes;
} MaliFragmentJob;

typedef struct MaliVarying {
    hwaddr base;
    unsigned stride, offset, lanes;
    bool half;
} MaliVarying;

typedef struct MaliFragmentOperand {
    uint8_t reg, swizzle;
    bool absolute, negate;
} MaliFragmentOperand;

typedef struct MaliFragment {
    MaliVarying varying;
    const MaliTexture *texture;
    MaliFragmentOperand mul_arg[2];
    float uniform[4], blend_color[4];
    uint32_t blend;
    unsigned varying_reg, varying_mask, first_lane, color_reg;
    unsigned mul_dest, mul_mask, mul_scale, mul_modifier;
    bool multiply, has_uniform, tinted_texture;
} MaliFragment;

typedef struct MaliRasterVertex {
    float x, y, inv_w, color[4];
} MaliRasterVertex;

typedef struct MaliRasterTriangle {
    const MaliFragment *fragment;
    MaliRasterVertex vertices[3];
    unsigned clip[4];
} MaliRasterTriangle;

typedef struct MaliRasterTile {
    hwaddr list;
    unsigned x, y, cols, rows;
    unsigned first, count;
    uint32_t pixels[MALI_TILE_SIDE * MALI_TILE_SIDE];
} MaliRasterTile;

void mali_fragment_job_clear(MaliFragmentJob *job);
MaliJobResult mali_fragment_get(MaliFragmentJob *job, hwaddr address,
                                const MaliFragment **fragment);
uint32_t mali_fragment_pixel(const MaliFragment *fragment, MaliColor varying,
                             uint32_t destination);
MaliJobResult mali_raster_prepare(MaliFragmentJob *job, hwaddr block,
                                  GArray *triangles, unsigned *budget);
void mali_raster_draw(const MaliRasterTriangle *triangles, MaliRasterTile *tile,
                      uint32_t clear);

#endif
