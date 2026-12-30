/*
 * Mali Utgard triangle setup, varying load and tile rasterization.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include <math.h>
#if defined(__AARCH64EL__) && defined(__ARM_NEON) && defined(__clang__)
#include <arm_neon.h>
#define MALI_RASTER_NEON 1
#endif
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "fpu/softfloat.h"
#include "ipk-mali-fragment.h"

typedef struct Edge {
    float dx, dy, origin;
    bool inclusive;
} Edge;

static MaliJobResult raster_vertex(MaliMmu *mmu, hwaddr positions,
                                    unsigned index, const MaliVarying *v,
                                    MaliRasterVertex *vertex)
{
    uint8_t pos[16], color[16];
    unsigned bytes = v->half ? 2 : 4;
    float_status fp = { 0 };

    if (!mali_access(mmu, positions + 16ULL * index, pos, sizeof(pos), false) ||
        !mali_access(mmu, v->base + (hwaddr)index * v->stride + v->offset,
                     color, bytes * v->lanes, false)) {
        return MALI_JOB_BUS_ERROR;
    }
    vertex->x = mali_float(ldl_le_p(pos));
    vertex->y = mali_float(ldl_le_p(pos + 4));
    vertex->inv_w = mali_float(ldl_le_p(pos + 12));
    if (!isfinite(vertex->x) || !isfinite(vertex->y) || !isfinite(vertex->inv_w)) {
        return MALI_JOB_INVALID;
    }
    for (unsigned i = 0; i < v->lanes; i++) {
        uint32_t bits = v->half ?
            float32_val(float16_to_float32(lduw_le_p(color + 2 * i), true, &fp)) :
            ldl_le_p(color + 4 * i);

        vertex->color[i] = mali_float(bits);
    }
    for (unsigned i = v->lanes; i < 4; i++) {
        vertex->color[i] = i == 3;
    }
    return MALI_JOB_DONE;
}

static MaliColor raster_interpolate(const MaliRasterVertex *v, const float *lambda)
{
    MaliColor color;
    float weight[3];
    float divisor;

    for (unsigned i = 0; i < 3; i++) {
        weight[i] = lambda[i] * v[i].inv_w;
    }
    divisor = weight[0] + weight[1] + weight[2];
    for (unsigned i = 0; i < 4; i++) {
        color[i] = (weight[0] * v[0].color[i] + weight[1] * v[1].color[i] +
                    weight[2] * v[2].color[i]) / divisor;
    }
    return color;
}

static void raster_triangle(const MaliRasterTriangle *triangle, MaliRasterTile *tile)
{
    const MaliRasterVertex *v = triangle->vertices;
    const unsigned *clip = triangle->clip;
    Edge edges[3];
    float area, sign;
    unsigned x0 = MAX(tile->x, clip[0]), y0 = MAX(tile->y, clip[1]);
    unsigned x1 = MIN(tile->x + tile->cols, clip[2]);
    unsigned y1 = MIN(tile->y + tile->rows, clip[3]);

    area = (v[1].x - v[0].x) * (v[2].y - v[0].y) -
        (v[2].x - v[0].x) * (v[1].y - v[0].y);
    if (!area || !isfinite(area)) {
        return;
    }
    sign = area > 0 ? 1 : -1;
    for (unsigned i = 0; i < 3; i++) {
        const MaliRasterVertex *a = &v[(i + 1) % 3], *b = &v[(i + 2) % 3];
        float dx = (a->y - b->y) * sign, dy = (b->x - a->x) * sign;

        edges[i] = (Edge) { dx, dy, (a->x * b->y - b->x * a->y) * sign,
                            dx < 0 || (dx == 0 && dy < 0) };
    }
#ifdef MALI_RASTER_NEON
    const float32x4_t dx = { edges[0].dx, edges[1].dx, edges[2].dx, 0 };
    const float32x4_t dy = { edges[0].dy, edges[1].dy, edges[2].dy, 0 };
    const float32x4_t origin = { edges[0].origin, edges[1].origin, edges[2].origin, 0 };
    const int32x4_t excluded = { -!edges[0].inclusive, -!edges[1].inclusive,
                                -!edges[2].inclusive, 0 };
#endif
    for (unsigned y = y0; y < y1; y++) {
#ifdef MALI_RASTER_NEON
        const float32x4_t row = dy * (y + 0.5f);
#endif
        for (unsigned x = x0; x < x1; x++) {
            float lambda[3];
#ifdef MALI_RASTER_NEON
            /* One lane per edge, preserving the scalar edge equation. */
            const float32x4_t distance = dx * (x + 0.5f) + row + origin;
            const int32x4_t outside = (distance < 0.0f) | ((distance == 0.0f) & excluded);
            bool inside = vmaxvq_u32((uint32x4_t)outside) == 0;

            memcpy(lambda, &distance, sizeof(lambda));
#else
            bool inside = true;

            for (unsigned i = 0; i < 3; i++) {
                const Edge *e = &edges[i];
                float w = e->dx * (x + 0.5f) + e->dy * (y + 0.5f) + e->origin;

                if (w < 0 || (w == 0 && !e->inclusive)) {
                    inside = false;
                    break;
                }
                lambda[i] = w;
            }
#endif
            if (inside) {
                unsigned offset = (y - tile->y) * MALI_TILE_SIDE + x - tile->x;

                MaliColor color = raster_interpolate(v, lambda);
                tile->pixels[offset] = mali_fragment_pixel(triangle->fragment, color,
                                                            tile->pixels[offset]);
            }
        }
    }
}

void mali_raster_draw(const MaliRasterTriangle *triangles, MaliRasterTile *tile,
                      uint32_t clear)
{
    if (tile->count) {
        for (unsigned i = 0; i < ARRAY_SIZE(tile->pixels); i++) {
            tile->pixels[i] = clear;
        }
        for (unsigned i = 0; i < tile->count; i++) {
            raster_triangle(&triangles[tile->first + i], tile);
        }
    }
}

MaliJobResult mali_raster_prepare(MaliFragmentJob *job, hwaddr block,
                                  GArray *triangles, unsigned *budget)
{
    MaliMmu *mmu = job->mmu;
    uint8_t header[4], record[16];
    hwaddr cursor = block + MALI_PLB_HEADER, end;
    hwaddr chunk_end = block + MALI_PLB_CHUNK, positions = 0;
    MaliRasterTriangle triangle = { 0 };

    if (!mali_access(mmu, block, header, sizeof(header), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    end = ldl_le_p(header);
    if (cursor == end) {
        return MALI_JOB_DONE;
    }
    if (end & 3) {
        return MALI_JOB_INVALID;
    }
    while (cursor != end) {
        uint32_t tag;
        MaliJobResult result;

        if (!*budget || cursor + 4 > chunk_end) {
            return MALI_JOB_INVALID;
        }
        --*budget;
        if (!mali_access(mmu, cursor, record, 4, false)) {
            return MALI_JOB_BUS_ERROR;
        }
        tag = ldl_le_p(record);
        if ((tag & 7) == MALI_PLB_NEXT) {
            cursor = tag & ~7u;
            chunk_end = cursor + MALI_PLB_CHUNK;
            continue;
        }
        if (cursor + sizeof(record) > chunk_end ||
            (end >= cursor && end < cursor + sizeof(record))) {
            return MALI_JOB_INVALID;
        }
        if (!mali_access(mmu, cursor + 4, record + 4, sizeof(record) - 4, false)) {
            return MALI_JOB_BUS_ERROR;
        }
        switch (tag & 7) {
        case MALI_PLB_STATE:
            result = mali_fragment_get(job, tag & ~7u, &triangle.fragment);
            positions = ldl_le_p(record + 4);
            for (unsigned i = 0; i < ARRAY_SIZE(triangle.clip); i++) {
                triangle.clip[i] = lduw_le_p(record + 8 + 2 * i);
            }
            break;
        case MALI_PLB_TRIANGLE:
            if (!positions) {
                return MALI_JOB_INVALID;
            }
            for (unsigned i = 0; i < ARRAY_SIZE(triangle.vertices); i++) {
                uint32_t index = ldl_le_p(record + 4 + 4 * i);

                result = raster_vertex(mmu, positions, index, &triangle.fragment->varying,
                                       &triangle.vertices[i]);
                if (result != MALI_JOB_DONE) {
                    return result;
                }
            }
            g_array_append_val(triangles, triangle);
            result = MALI_JOB_DONE;
            break;
        default:
            return MALI_JOB_INVALID;
        }
        if (result != MALI_JOB_DONE) {
            return result;
        }
        cursor += sizeof(record);
    }
    return MALI_JOB_DONE;
}
