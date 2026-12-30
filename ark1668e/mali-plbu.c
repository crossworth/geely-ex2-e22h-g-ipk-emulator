/*
 * Mali Utgard polygon-list builder.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include <math.h>
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/log.h"
#include "ipk-mali.h"

enum {
    MAX_TILES = 256,
    MAX_RECORDS = 128 * 1024,
    PLBU_ARRAY = 0x28000000,
    PLBU_END = 0x50000000,
};

typedef struct Plbu {
    hwaddr array, rsw, positions, heap, heap_end;
    hwaddr indices;
    unsigned blocks, cols, rows, stride, shift_x, shift_y;
    unsigned clip[4], setup, budget;
    bool has_clip;
} Plbu;

static MaliJobResult plbu_block(MaliMmu *mmu, const Plbu *p, unsigned index,
                                hwaddr *block)
{
    uint8_t pointer[4];

    if (index >= p->blocks) {
        return MALI_JOB_INVALID;
    }
    if (!mali_access(mmu, p->array + 4 * index, pointer, sizeof(pointer), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    *block = ldl_le_p(pointer);
    return (*block & 31) || *block > UINT32_MAX - MALI_PLB_CHUNK ?
        MALI_JOB_INVALID : MALI_JOB_DONE;
}

static MaliJobResult plbu_init_blocks(MaliMmu *mmu, const Plbu *p)
{
    if (p->blocks > MAX_TILES * MAX_TILES || (p->array & 3)) {
        return MALI_JOB_INVALID;
    }
    for (unsigned i = 0; i < p->blocks; i++) {
        uint8_t header[MALI_PLB_HEADER] = { 0 };
        hwaddr block;
        MaliJobResult result = plbu_block(mmu, p, i, &block);

        if (result != MALI_JOB_DONE) {
            return result;
        }
        stl_le_p(header, block + MALI_PLB_HEADER);
        stl_le_p(header + 4, block + MALI_PLB_CHUNK);
        if (!mali_access(mmu, block, header, sizeof(header), true)) {
            return MALI_JOB_BUS_ERROR;
        }
    }
    return MALI_JOB_DONE;
}

static MaliJobResult plbu_add(MaliMmu *mmu, Plbu *p, unsigned index,
                              const unsigned *vertices, bool front,
                              uint32_t lower, uint32_t upper)
{
    uint8_t header[MALI_PLB_HEADER], records[32], link[4];
    hwaddr block, next, end;
    unsigned bytes = 0;
    MaliJobResult result;

    if (!p->budget) {
        return MALI_JOB_INVALID;
    }
    p->budget--;
    result = plbu_block(mmu, p, index, &block);
    if (result != MALI_JOB_DONE) {
        return result;
    }
    if (!mali_access(mmu, block, header, sizeof(header), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    next = ldl_le_p(header);
    end = ldl_le_p(header + 4);
    if ((next & 3) || (end & 3) || next >= end || end - next > MALI_PLB_CHUNK) {
        return MALI_JOB_INVALID;
    }
    if (ldl_le_p(header + 8) != p->rsw ||
        ldl_le_p(header + 12) != p->positions ||
        ldl_le_p(header + 16) != lower || ldl_le_p(header + 20) != upper) {
        stl_le_p(records, p->rsw | MALI_PLB_STATE);
        stl_le_p(records + 4, p->positions);
        stl_le_p(records + 8, lower);
        stl_le_p(records + 12, upper);
        bytes = 16;
    }
    stl_le_p(records + bytes, MALI_PLB_TRIANGLE | (front ? BIT(3) : 0));
    for (unsigned i = 0; i < 3; i++) {
        stl_le_p(records + bytes + 4 * (i + 1), vertices[i]);
    }
    bytes += 16;

    /* Retain room for the next-chunk record at the end of every chunk. */
    if (end - next < bytes + sizeof(link)) {
        if ((p->heap & 31) || p->heap + MALI_PLB_CHUNK > p->heap_end) {
            return MALI_JOB_INVALID;
        }
        stl_le_p(link, p->heap | MALI_PLB_NEXT);
        if (!mali_access(mmu, next, link, sizeof(link), true)) {
            return MALI_JOB_BUS_ERROR;
        }
        next = p->heap;
        end = p->heap + MALI_PLB_CHUNK;
        p->heap = end;
    }
    stl_le_p(header, next + bytes);
    stl_le_p(header + 4, end);
    stl_le_p(header + 8, p->rsw);
    stl_le_p(header + 12, p->positions);
    stl_le_p(header + 16, lower);
    stl_le_p(header + 20, upper);
    if (!mali_access(mmu, next, records, bytes, true) ||
        !mali_access(mmu, block, header, sizeof(header), true)) {
        return MALI_JOB_BUS_ERROR;
    }
    return MALI_JOB_DONE;
}

static MaliJobResult plbu_triangle(MaliMmu *mmu, Plbu *p,
                                   const unsigned *vertices, const unsigned *clip)
{
    float x[3], y[3], left, right, bottom, top, area;
    unsigned lo_x, hi_x, lo_y, hi_y;
    uint32_t lower = clip[0] | (clip[1] << 16);
    uint32_t upper = clip[2] | (clip[3] << 16);

    for (unsigned i = 0; i < 3; i++) {
        uint8_t pos[8];

        if (!mali_access(mmu, p->positions + 16ULL * vertices[i],
                         pos, sizeof(pos), false)) {
            return MALI_JOB_BUS_ERROR;
        }
        x[i] = mali_float(ldl_le_p(pos));
        y[i] = mali_float(ldl_le_p(pos + 4));
        if (!isfinite(x[i]) || !isfinite(y[i])) {
            return MALI_JOB_INVALID;
        }
    }
    area = (x[1] - x[0]) * (y[2] - y[0]) - (x[2] - x[0]) * (y[1] - y[0]);
    if (!area || (p->setup & (area < 0 ? BIT(17) : BIT(18)))) {
        return MALI_JOB_DONE;
    }
    left = fmaxf(fminf(fminf(x[0], x[1]), x[2]), clip[0]);
    bottom = fmaxf(fminf(fminf(y[0], y[1]), y[2]), clip[1]);
    right = fminf(fmaxf(fmaxf(x[0], x[1]), x[2]), clip[2]);
    top = fminf(fmaxf(fmaxf(y[0], y[1]), y[2]), clip[3]);
    if (left >= right || bottom >= top) {
        return MALI_JOB_DONE;
    }
    lo_x = (unsigned)left / MALI_TILE_SIDE >> p->shift_x;
    hi_x = ((unsigned)ceilf(right) - 1) / MALI_TILE_SIDE >> p->shift_x;
    lo_y = (unsigned)bottom / MALI_TILE_SIDE >> p->shift_y;
    hi_y = ((unsigned)ceilf(top) - 1) / MALI_TILE_SIDE >> p->shift_y;
    for (unsigned row = lo_y; row <= hi_y; row++) {
        for (unsigned col = lo_x; col <= hi_x; col++) {
            MaliJobResult result = plbu_add(mmu, p, row * p->stride + col,
                                            vertices, area > 0, lower, upper);

            if (result != MALI_JOB_DONE) {
                return result;
            }
        }
    }
    return MALI_JOB_DONE;
}

static MaliJobResult plbu_draw(MaliMmu *mmu, Plbu *p, uint32_t arg, uint32_t op)
{
    unsigned count = ((op & 255) << 8) | (arg >> 24);
    unsigned start = arg & 0xffffff;
    unsigned mode = extract32(op, 16, 5);
    unsigned index_size = op & BIT(21) ? 1 << extract32(p->setup, 10, 2) : 0;
    unsigned clip[4] = { 0, 0, p->cols * MALI_TILE_SIDE, p->rows * MALI_TILE_SIDE };
    unsigned step = mode == 4 ? 3 : 1;

    if ((mode < 4 || mode > 6) || index_size > 4 ||
        !p->rsw || (p->rsw & 63) || !p->positions ||
        !p->cols || !p->rows || !p->stride || p->stride > MAX_TILES ||
        !p->blocks || ((p->cols - 1) >> p->shift_x) >= p->stride) {
        return MALI_JOB_INVALID;
    }
    if (p->has_clip) {
        clip[0] = p->clip[0];
        clip[1] = p->clip[1];
        clip[2] = MIN(clip[2], p->clip[2]);
        clip[3] = MIN(clip[3], p->clip[3]);
    }
    for (unsigned i = 0; i + 2 < count; i += step) {
        unsigned vertices[] = { start + i, start + i + 1, start + i + 2 };
        MaliJobResult result;

        if (!p->budget) {
            return MALI_JOB_INVALID;
        }
        p->budget--;
        if (mode == 5 && (i & 1)) {
            vertices[0]++;
            vertices[1]--;
        } else if (mode == 6) {
            vertices[0] = start;
        }
        if (index_size) {
            for (unsigned j = 0; j < 3; j++) {
                uint8_t bytes[4] = { 0 };

                if (!mali_access(mmu, p->indices + (hwaddr)vertices[j] * index_size,
                                 bytes, index_size, false)) {
                    return MALI_JOB_BUS_ERROR;
                }
                vertices[j] = ldl_le_p(bytes);
            }
        }
        result = plbu_triangle(mmu, p, vertices, clip);
        if (result != MALI_JOB_DONE) {
            return result;
        }
    }
    return MALI_JOB_DONE;
}

MaliJobResult mali_primitive_list(MaliMmu *mmu, hwaddr start, hwaddr end,
                                  hwaddr heap, hwaddr heap_end)
{
    Plbu p = { .heap = heap, .heap_end = heap_end, .budget = MAX_RECORDS };
    hwaddr pc = start;

    if ((start & 7) || (end & 7)) {
        return MALI_JOB_INVALID;
    }
    for (unsigned commands = 0; pc != end && commands < MALI_GP_MAX_COMMANDS;
         commands++) {
        uint8_t entry[8];
        uint32_t arg, op;
        MaliJobResult result = MALI_JOB_DONE;

        if (!mali_access(mmu, pc, entry, sizeof(entry), false)) {
            return MALI_JOB_BUS_ERROR;
        }
        arg = ldl_le_p(entry);
        op = ldl_le_p(entry + 4);
        pc += sizeof(entry);
        if (op == MALI_GP_JUMP && !(arg & 7)) {
            pc = arg;
            continue;
        }
        if ((op & 0xff000000) == PLBU_ARRAY) {
            p.array = arg;
            p.blocks = (op & 0xffffff) + 1;
            result = plbu_init_blocks(mmu, &p);
        } else if (op >> 28 == 8) {
            p.rsw = arg;
            p.positions = (op & 0x0fffffff) << 4;
        } else if (op >> 28 == 7) {
            p.clip[0] = ((op & 0x1fff) << 2) | (arg >> 30);
            p.clip[1] = arg & 0x7fff;
            p.clip[2] = extract32(op, 13, 15) + 1;
            p.clip[3] = extract32(arg, 15, 15) + 1;
            p.has_clip = true;
        } else if (op >> 28 == 0 || op >> 28 == 2) {
            result = plbu_draw(mmu, &p, arg, op);
        } else {
            switch (op) {
            case PLBU_END:
                return MALI_JOB_DONE;
            case 0x10000100: /* Indexed positions */
                p.positions = arg;
                break;
            case 0x10000101: /* Indices */
                p.indices = arg;
                break;
            case 0x10000109: /* Tile grid dimensions */
                p.cols = (arg >> 24) + 1;
                p.rows = extract32(arg, 8, 8) + 1;
                break;
            case 0x1000010b: /* Primitive setup */
                p.setup = arg;
                break;
            case 0x1000010c: /* Block step */
                p.shift_x = arg & 15;
                p.shift_y = extract32(arg, 16, 4);
                break;
            case 0x30000000: /* Block stride */
                p.stride = arg;
                break;
            case 0x10000105: /* Viewport */
            case 0x10000106:
            case 0x10000107:
            case 0x10000108:
            case 0x1000010a:
            case 0x1000010e: /* Depth range is already in the vertex transform. */
            case 0x1000010f:
            case 0x60000000: /* The vertex list has run before binning starts. */
                break;
            default:
                qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported PLBU command "
                              "%08x %08x\n", arg, op);
                return MALI_JOB_INVALID;
            }
        }
        if (result != MALI_JOB_DONE) {
            return result;
        }
    }
    return start == end ? MALI_JOB_DONE : MALI_JOB_INVALID;
}
