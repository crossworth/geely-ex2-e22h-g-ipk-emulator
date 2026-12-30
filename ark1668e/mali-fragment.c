/*
 * Mali Utgard fragment instructions, texture sampling and color blending.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include <math.h>
#if defined(__AARCH64EL__) && defined(__ARM_NEON)
#include <arm_neon.h>
#define MALI_NEON 1
#endif
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/log.h"
#include "qemu/units.h"
#include "fpu/softfloat.h"
#include "ipk-mali-fragment.h"

enum {
    TEX_L8 = 9, TEX_A8, TEX_I8, TEX_LA88 = 17,
    TEX_RGB888 = 21, TEX_RGBA8888, TEX_RGBX8888,
    TEX_LINEAR = 0, TEX_TILED = 3,
    TEX_REPEAT = 0, TEX_EDGE = 1, TEX_MIRROR_REPEAT = 4, TEX_MIRROR_EDGE = 5,
    TEX_CACHE_LIMIT = 96 * MiB,
    PP_VARY = BIT(0), PP_SAMPLER = BIT(1), PP_UNIFORM = BIT(2),
    PP_MUL = BIT(3),
    PP_DIRECT_COLOR = 0xfc3b1ad2,
    PP_SOURCE_OVER = 0xfc8bc412,
};

struct MaliTexture {
    unsigned width, height, format, bytes, stride, wrap_s, wrap_t;
    bool tiled, swap_rb, unnormalized, linear, row_major, linear_edge;
#ifdef MALI_NEON
    float32x2_t coordinate_scale, edge_limit;
#endif
    uint32_t data[];
};

typedef uint8_t MaliColorBytes __attribute__((vector_size(4)));

/* The packed fields within an instruction or texture descriptor are LE. */
static uint64_t pp_bits(const uint8_t *bytes, unsigned bit, unsigned width)
{
    unsigned shift = bit % 8;
    uint64_t value = 0;

    bytes += bit / 8;
    for (unsigned i = 0; i < DIV_ROUND_UP(width + shift, 8); i++) {
        value |= (uint64_t)bytes[i] << (8 * i);
    }
    return extract64(value, shift, width);
}

static bool pp_pointer(MaliMmu *mmu, hwaddr list, unsigned index, hwaddr *addr)
{
    uint8_t word[4];

    if (!mali_access(mmu, list + 4 * index, word, sizeof(word), false)) {
        return false;
    }
    *addr = ldl_le_p(word);
    return true;
}

static bool texture_wrap_supported(unsigned wrap)
{
    return wrap == TEX_REPEAT || wrap == TEX_EDGE ||
        wrap == TEX_MIRROR_REPEAT || wrap == TEX_MIRROR_EDGE;
}

static const uint8_t *texture_address(const MaliTexture *t, unsigned x,
                                      unsigned y)
{
    unsigned offset = y * t->stride + x * t->bytes;

    if (t->tiled) {
        unsigned block = (y / MALI_TILE_SIDE) * t->stride + x / MALI_TILE_SIDE;
        unsigned pixel = mali_tiled_index(x % MALI_TILE_SIDE, y % MALI_TILE_SIDE);

        offset = (block * MALI_TILE_SIDE * MALI_TILE_SIDE + pixel) * t->bytes;
    }
    return (const uint8_t *)t->data + offset;
}

static uint32_t texture_rgba(const MaliTexture *t, const uint8_t *p)
{
    switch (t->format) {
    case TEX_L8:
        return p[0] * 0x010101u | 0xff000000u;
    case TEX_LA88:
        return p[0] * 0x010101u | (uint32_t)p[1] << 24;
    case TEX_I8:
        return p[0] * 0x01010101u;
    case TEX_A8:
        return (uint32_t)p[0] << 24;
    default:
        return p[t->swap_rb ? 0 : 2] | (unsigned)p[1] << 8 |
            (unsigned)p[t->swap_rb ? 2 : 0] << 16 |
            (uint32_t)(t->format == TEX_RGBA8888 ? p[3] : 255) << 24;
    }
}

static MaliTexture *texture_row_major(const MaliTexture *source, size_t capacity)
{
    size_t bytes = (size_t)source->width * source->height * sizeof(uint32_t);
    MaliTexture *t;

    if (bytes > capacity) {
        return NULL;
    }
    t = g_try_malloc(sizeof(*t) + bytes);
    if (!t) {
        return NULL;
    }
    *t = *source;
    t->row_major = true;
    t->linear_edge = t->linear && t->wrap_s == TEX_EDGE && t->wrap_t == TEX_EDGE;
#ifdef MALI_NEON
    if (t->linear_edge) {
        t->coordinate_scale = (float32x2_t) { t->width, t->height };
        t->edge_limit = (float32x2_t) { t->width - 1, t->height - 1 };
    }
#endif
    for (unsigned y = 0; y < t->height; y++) {
        uint32_t *row = t->data + y * t->width;
        const uint8_t *data = (const uint8_t *)source->data;

        if (!source->tiled) {
            const uint8_t *pixel = data + y * source->stride;

            for (unsigned x = 0; x < t->width; x++, pixel += source->bytes) {
                row[x] = texture_rgba(source, pixel);
            }
        } else {
            unsigned tile_bytes = MALI_TILE_SIDE * MALI_TILE_SIDE * source->bytes;
            const uint8_t *tile = data + (y / MALI_TILE_SIDE) * source->stride * tile_bytes;
            unsigned offsets[MALI_TILE_SIDE];

            for (unsigned x = 0; x < MALI_TILE_SIDE; x++) {
                offsets[x] = mali_tiled_index(x, y % MALI_TILE_SIDE) * source->bytes;
            }
            for (unsigned x = 0; x < t->width; x += MALI_TILE_SIDE, tile += tile_bytes) {
                unsigned cols = MIN(MALI_TILE_SIDE, t->width - x);

                if (source->bytes == sizeof(uint32_t)) {
                    uint32_t swap_mask = source->swap_rb ? 0 : 0x00ff00ffu;
                    uint32_t opaque = source->format == TEX_RGBX8888 ? 0xff000000u : 0;

                    for (unsigned i = 0; i < cols; i++) {
                        uint32_t pixel = ldl_le_p(tile + offsets[i]);
                        uint32_t swapped = (pixel ^ ror32(pixel, 16)) & swap_mask;

                        row[x + i] = (pixel ^ swapped) | opaque;
                    }
                } else {
                    for (unsigned i = 0; i < cols; i++) {
                        row[x + i] = texture_rgba(source, tile + offsets[i]);
                    }
                }
            }
        }
    }
    return t;
}

static MaliJobResult texture_get(MaliFragmentJob *job, hwaddr address,
                                 const MaliTexture **texture)
{
    gpointer key = GUINT_TO_POINTER((uint32_t)address);
    MaliTexture spec = { 0 }, *loaded, *converted;
    uint8_t descriptor[32];
    uint32_t mode, flags, layout;
    hwaddr image;
    size_t bytes;

    if (!job->textures) {
        job->textures = g_hash_table_new_full(g_direct_hash, g_direct_equal, NULL, g_free);
    }
    loaded = g_hash_table_lookup(job->textures, key);
    if (loaded) {
        *texture = loaded;
        return MALI_JOB_DONE;
    }
    if (!mali_access(job->mmu, address, descriptor, sizeof(descriptor), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    spec.format = descriptor[0] & 63;
    switch (spec.format) {
    case TEX_L8:
    case TEX_A8:
    case TEX_I8:
        spec.bytes = 1;
        break;
    case TEX_LA88:
        spec.bytes = 2;
        break;
    case TEX_RGB888:
        spec.bytes = 3;
        break;
    case TEX_RGBA8888:
    case TEX_RGBX8888:
        spec.bytes = 4;
        break;
    default:
        qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported texture format %u\n", spec.format);
        return MALI_JOB_INVALID;
    }
    mode = ldl_le_p(descriptor + 4);
    flags = ldl_le_p(descriptor + 8);
    layout = pp_bits(descriptor, 205, 2);
    spec.width = pp_bits(descriptor, 86, 13);
    spec.height = pp_bits(descriptor, 99, 13);
    spec.tiled = layout == TEX_TILED;
    spec.swap_rb = descriptor[0] & BIT(7);
    spec.unnormalized = mode & BIT(7);
    spec.linear = !(flags & BIT(12));
    spec.wrap_s = extract32(flags, 13, 3);
    spec.wrap_t = extract32(flags, 16, 3);
    if ((!spec.tiled && layout != TEX_LINEAR) || (mode & BIT(9)) ||
        pp_bits(descriptor, 44, 25) ||
        !!(flags & BIT(11)) != !!(flags & BIT(12)) ||
        !spec.width || !spec.height || spec.width > 4096 || spec.height > 4096 ||
        !texture_wrap_supported(spec.wrap_s) || !texture_wrap_supported(spec.wrap_t)) {
        qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported texture descriptor "
                      "%08x %08x %08x %08x layout %u\n",
                      ldl_le_p(descriptor), mode, flags, ldl_le_p(descriptor + 12), layout);
        return MALI_JOB_INVALID;
    }
    if (spec.tiled) {
        spec.stride = DIV_ROUND_UP(spec.width, MALI_TILE_SIDE);
        bytes = (size_t)spec.stride * DIV_ROUND_UP(spec.height, MALI_TILE_SIDE) *
            MALI_TILE_SIDE * MALI_TILE_SIDE * spec.bytes;
    } else {
        spec.stride = flags & BIT(8) ? pp_bits(descriptor, 16, 15) :
            spec.width * spec.bytes;
        if (spec.stride < spec.width * spec.bytes) {
            return MALI_JOB_INVALID;
        }
        bytes = (size_t)spec.stride * (spec.height - 1) + spec.width * spec.bytes;
    }
    if (bytes > TEX_CACHE_LIMIT - job->texture_bytes) {
        return MALI_JOB_INVALID;
    }
    image = pp_bits(descriptor, 216, 32) & ~63u;
    loaded = g_try_malloc(sizeof(spec) + bytes);
    if (!loaded) {
        return MALI_JOB_INVALID;
    }
    *loaded = spec;
    if (!mali_access(job->mmu, image, loaded->data, bytes, false)) {
        g_free(loaded);
        return MALI_JOB_BUS_ERROR;
    }
    converted = texture_row_major(loaded, bytes);
    if (converted) {
        g_free(loaded);
        loaded = converted;
        bytes = (size_t)spec.width * spec.height * sizeof(uint32_t);
    }
    job->texture_bytes += bytes;
    g_hash_table_insert(job->textures, key, loaded);
    *texture = loaded;
    return MALI_JOB_DONE;
}

static float texture_coord(float value, unsigned size, unsigned wrap, bool normalized)
{
    float coord = normalized ? value * size : value;

    if (!isfinite(coord)) {
        return 0;
    }
    if (wrap == TEX_REPEAT || wrap == TEX_MIRROR_REPEAT) {
        float period = wrap == TEX_REPEAT ? size : 2 * size;

        if (coord < 0 || coord >= period) {
            coord = fmodf(coord, period);
            coord += coord < 0 ? period : 0;
        }
        return coord;
    }
    if (wrap == TEX_MIRROR_EDGE) {
        coord = fabsf(coord);
    }
    return fmaxf(0, fminf(coord, size));
}

static unsigned texture_index(int index, unsigned size, unsigned wrap)
{
    if (wrap == TEX_REPEAT) {
        return index < 0 ? size - 1 : index >= size ? 0 : index;
    }
    if (wrap == TEX_MIRROR_REPEAT && index >= (int)size) {
        index = 2 * size - 1 - index;
    }
    return CLAMP(index, 0, (int)size - 1);
}

static inline MaliColor pixel_channels(uint32_t pixel)
{
#if __has_builtin(__builtin_convertvector)
    uint32_t le = cpu_to_le32(pixel);
    MaliColorBytes channels;

    memcpy(&channels, &le, sizeof(channels));
    MaliColor color = __builtin_convertvector(channels, MaliColor);
#else
    MaliColor color = {
        pixel & 255, (pixel >> 8) & 255, (pixel >> 16) & 255, pixel >> 24,
    };
#endif
    return color;
}

static inline MaliColor texture_unorm(uint32_t pixel)
{
    return pixel_channels(pixel) * (1.0f / 255.0f);
}

static inline MaliColor texture_bilinear(uint32_t p00, uint32_t p10,
                                         uint32_t p01, uint32_t p11,
                                         float fx, float fy)
{
    MaliColor c00, c10, c01, c11, a, b;

    if (p00 == p10 && p00 == p01 && p00 == p11) {
        return texture_unorm(p00);
    }
#ifdef MALI_NEON
    uint32x2_t pixels0 = { cpu_to_le32(p00), cpu_to_le32(p10) };
    uint32x2_t pixels1 = { cpu_to_le32(p01), cpu_to_le32(p11) };
    uint16x8_t channels0 = vmovl_u8(vreinterpret_u8_u32(pixels0));
    uint16x8_t channels1 = vmovl_u8(vreinterpret_u8_u32(pixels1));
    const float scale = 1.0f / 255.0f;

    c00 = vcvtq_f32_u32(vmovl_u16(vget_low_u16(channels0))) * scale;
    c10 = vcvtq_f32_u32(vmovl_high_u16(channels0)) * scale;
    c01 = vcvtq_f32_u32(vmovl_u16(vget_low_u16(channels1))) * scale;
    c11 = vcvtq_f32_u32(vmovl_high_u16(channels1)) * scale;
#else
    c00 = texture_unorm(p00);
    c10 = texture_unorm(p10);
    c01 = texture_unorm(p01);
    c11 = texture_unorm(p11);
#endif
    a = c00 + (c10 - c00) * fx;
    b = c01 + (c11 - c01) * fx;
    return a + (b - a) * fy;
}

/* Keep the general addressing code out of the common clamp-to-edge path. */
static G_GNUC_NO_INLINE MaliColor texture_sample_general(const MaliTexture *t,
                                                        MaliColor coord)
{
    float u = texture_coord(coord[0], t->width, t->wrap_s, !t->unnormalized);
    float v = texture_coord(coord[1], t->height, t->wrap_t, !t->unnormalized);
    float x = floorf(u - (t->linear ? 0.5f : 0));
    float y = floorf(v - (t->linear ? 0.5f : 0));
    unsigned x0 = texture_index(x, t->width, t->wrap_s);
    unsigned y0 = texture_index(y, t->height, t->wrap_t);
    if (!t->linear) {
        uint32_t pixel = t->row_major ? t->data[y0 * t->width + x0] :
            texture_rgba(t, texture_address(t, x0, y0));

        return texture_unorm(pixel);
    }

    unsigned x1 = texture_index(x + 1, t->width, t->wrap_s);
    unsigned y1 = texture_index(y + 1, t->height, t->wrap_t);
    float fx = u - 0.5f - x, fy = v - 0.5f - y;

    if (t->row_major) {
        const uint32_t *row0 = t->data + y0 * t->width;
        const uint32_t *row1 = t->data + y1 * t->width;

        return texture_bilinear(row0[x0], row0[x1], row1[x0], row1[x1], fx, fy);
    }
    return texture_bilinear(texture_rgba(t, texture_address(t, x0, y0)),
                            texture_rgba(t, texture_address(t, x1, y0)),
                            texture_rgba(t, texture_address(t, x0, y1)),
                            texture_rgba(t, texture_address(t, x1, y1)), fx, fy);
}

#ifndef MALI_NEON
static inline float texture_linear_edge(float value, unsigned size, bool unnorm)
{
    float coord = unnorm ? value : value * size;

    return isfinite(coord) ? fmaxf(0, fminf(coord - 0.5f, size - 1)) : 0;
}
#endif

static inline MaliColor texture_sample(const MaliTexture *t, MaliColor coord)
{
    unsigned x0, y0, x1, y1;
    float fx, fy;

    if (!t->linear_edge) {
        return texture_sample_general(t, coord);
    }

#ifdef MALI_NEON
    uint32x2_t dimensions = { t->width, t->height };
    uint32x2_t maximum = dimensions - 1;
    float32x2_t offset = vget_low_f32(coord);
    uint32x2_t lo, hi;

    if (!t->unnormalized) {
        offset *= t->coordinate_scale;
    }
    /* Nonfinite coordinates address texel zero on both axes. */
    uint32x2_t finite = vclt_f32(vabs_f32(offset), vdup_n_f32(INFINITY));
    offset = vbsl_f32(finite, offset, vdup_n_f32(0));
    offset = vmax_f32(vdup_n_f32(0), vmin_f32(offset - 0.5f, t->edge_limit));
    lo = vcvt_u32_f32(offset);
    hi = vmin_u32(lo + 1, maximum);
    float32x2_t fraction = offset - vcvt_f32_u32(lo);

    x0 = vget_lane_u32(lo, 0);
    y0 = vget_lane_u32(lo, 1);
    x1 = vget_lane_u32(hi, 0);
    y1 = vget_lane_u32(hi, 1);
    fx = vget_lane_f32(fraction, 0);
    fy = vget_lane_f32(fraction, 1);
#else
    float x = texture_linear_edge(coord[0], t->width, t->unnormalized);
    float y = texture_linear_edge(coord[1], t->height, t->unnormalized);

    x0 = x;
    y0 = y;
    x1 = MIN(x0 + 1, t->width - 1);
    y1 = MIN(y0 + 1, t->height - 1);
    fx = x - x0;
    fy = y - y0;
#endif

    const uint32_t *row0 = t->data + y0 * t->width;
    const uint32_t *row1 = t->data + y1 * t->width;

    return texture_bilinear(row0[x0], row0[x1], row1[x0], row1[x1], fx, fy);
}

static unsigned varying_format(const uint8_t *rsw, unsigned slot)
{
    return slot < 11 ? extract32(ldl_le_p(rsw + 40), 3 * slot, 2) :
        extract32(ldl_le_p(rsw + 60), 1, 2);
}

static bool fragment_varying(const uint8_t *rsw, uint32_t load, MaliFragment *f)
{
    MaliVarying *v = &f->varying;
    unsigned alignment = extract32(load, 5, 2);
    unsigned base = extract32(load, 18, 6);
    unsigned slot, format;

    if ((load & 15) || extract32(load, 10, 4) != 15 || alignment == 2) {
        return false;
    }
    slot = alignment == 3 ? base : base >> alignment;
    f->first_lane = alignment == 3 ? 0 : (base & ((1 << alignment) - 1)) * 2;
    if (alignment == 0) {
        slot = base >> 2;
        f->first_lane = base & 3;
    }
    if (slot >= 12) {
        return false;
    }
    f->varying_reg = extract32(load, 24, 4);
    f->varying_mask = load >> 28;
    v->base = ldl_le_p(rsw + 60) & ~7u;
    v->stride = (ldl_le_p(rsw + 52) & 31) * 8;
    for (unsigned k = 0; k < slot; k++) {
        if (varying_format(rsw, k) & BIT(1)) {
            v->offset += 8;
        } else {
            v->offset = ROUND_UP(v->offset, 16) + 16;
        }
    }
    format = varying_format(rsw, slot);
    v->half = format & BIT(1);
    v->lanes = format & BIT(0) ? 2 : 4;
    if (!v->half) {
        v->offset = ROUND_UP(v->offset, 16);
    }
    return (f->varying_reg < 12 || f->varying_reg == 15) &&
        f->first_lane < v->lanes && f->varying_mask &&
        v->offset + v->lanes * (v->half ? 2 : 4) <= v->stride;
}

static bool fragment_operand(MaliFragmentOperand *arg, uint64_t word,
                             unsigned shift, unsigned regs)
{
    arg->reg = extract64(word, shift, 4);
    arg->swizzle = extract64(word, shift + 4, 8);
    arg->absolute = word & (1ULL << (shift + 12));
    arg->negate = word & (1ULL << (shift + 13));
    return regs & BIT(arg->reg);
}

static bool fragment_blend_valid(uint32_t w)
{
    for (unsigned i = 0; i <= 3; i += 3) {
        unsigned op = extract32(w, i, 3);

        if (op == 3 || op >= 6) {
            return false;
        }
    }
    return extract32(w, 6, 3) <= 4 && extract32(w, 11, 3) <= 4 &&
        extract32(w, 16, 3) <= 4 && extract32(w, 20, 3) <= 4;
}

static MaliJobResult fragment_decode(MaliFragmentJob *job, hwaddr address,
                                     MaliFragment *f)
{
    uint8_t rsw[64], shader[31 * 4], value[8];
    uint32_t instruction, code, state;
    unsigned words, units, regs = 0;
    unsigned bit = 32;
    hwaddr pointer;

    if (!mali_access(job->mmu, address, rsw, sizeof(rsw), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    code = ldl_le_p(rsw + 36);
    state = ldl_le_p(rsw + 32);
    f->blend = ldl_le_p(rsw + 8);
    f->color_reg = state >> 28;
    f->blend_color[0] = rsw[4] / 255.0f;
    f->blend_color[1] = rsw[2] / 255.0f;
    f->blend_color[2] = rsw[0] / 255.0f;
    f->blend_color[3] = rsw[6] / 255.0f;
    if (!fragment_blend_valid(f->blend) || ldl_le_p(rsw + 12) != 0x3e ||
        ldl_le_p(rsw + 20) != 0xff000007 || ldl_le_p(rsw + 24) != 0xff000007 ||
        (ldl_le_p(rsw + 28) & 0xff0000) || (state & 7) != 7) {
        qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported render state "
                      "(blend %08x depth %08x stencil %08x samples %08x fragment %08x)\n",
                      f->blend, ldl_le_p(rsw + 12), ldl_le_p(rsw + 28), state, code);
        return MALI_JOB_INVALID;
    }
    words = code & 31;
    if (!words) {
        return MALI_JOB_INVALID;
    }
    if (!mali_access(job->mmu, code & ~31u, shader, words * 4, false)) {
        return MALI_JOB_BUS_ERROR;
    }
    instruction = ldl_le_p(shader);
    units = extract32(instruction, 7, 12);
    if ((instruction & 31) != words || !(instruction & BIT(5)) ||
        (units & ~(PP_VARY | PP_SAMPLER | PP_UNIFORM | PP_MUL)) || !(units & PP_VARY) ||
        32 + 34 + (units & PP_SAMPLER ? 62 : 0) + (units & PP_UNIFORM ? 41 : 0) +
        (units & PP_MUL ? 43 : 0) > words * 32) {
        goto unsupported;
    }
    if (!fragment_varying(rsw, pp_bits(shader, bit, 32), f)) {
        goto unsupported;
    }
    bit += 34;
    if (f->varying_reg < 12) {
        regs |= BIT(f->varying_reg);
    }
    if (units & PP_SAMPLER) {
        uint64_t sampler = pp_bits(shader, bit, 42);
        unsigned index = extract64(sampler, 30, 12);
        MaliJobResult result;

        bit += 62;
        if (f->varying_reg != 15 || extract64(sampler, 17, 2) ||
            extract64(sampler, 24, 5) == 31 || (sampler & BIT(29)) ||
            index >= extract32(ldl_le_p(rsw + 52), 14, 5)) {
            goto unsupported;
        }
        if (!pp_pointer(job->mmu, ldl_le_p(rsw + 48) & ~15u, index, &pointer)) {
            return MALI_JOB_BUS_ERROR;
        }
        result = texture_get(job, pointer, &f->texture);
        if (result != MALI_JOB_DONE) {
            return result;
        }
        regs |= BIT(14);
    }
    if (units & PP_UNIFORM) {
        uint64_t uniform = pp_bits(shader, bit, 41);
        unsigned index = extract64(uniform, 25, 16);
        float_status fp = { 0 };

        bit += 41;
        if ((uniform & 3) || extract64(uniform, 10, 2) != 2 ||
            (uniform & BIT(24))) {
            goto unsupported;
        }
        if (!pp_pointer(job->mmu, ldl_le_p(rsw + 44) & ~15u, 0, &pointer) ||
            !mali_access(job->mmu, pointer + 8 * index, value, sizeof(value), false)) {
            return MALI_JOB_BUS_ERROR;
        }
        for (unsigned i = 0; i < 4; i++) {
            f->uniform[i] = mali_float(float32_val(float16_to_float32(
                                        lduw_le_p(value + 2 * i), true, &fp)));
        }
        f->has_uniform = true;
        regs |= BIT(15);
    }
    if (units & PP_MUL) {
        uint64_t mul = pp_bits(shader, bit, 43);

        f->mul_scale = extract64(mul, 38, 5);
        f->mul_dest = extract64(mul, 28, 4);
        f->mul_mask = extract64(mul, 32, 4);
        f->mul_modifier = extract64(mul, 36, 2);
        if (f->mul_dest >= 12 || !f->mul_mask ||
            f->mul_scale == 4 || (f->mul_scale > 7 && f->mul_scale != 31) ||
            !fragment_operand(&f->mul_arg[0], mul, 0, regs) ||
            (f->mul_scale != 31 && !fragment_operand(&f->mul_arg[1], mul, 14, regs))) {
            goto unsupported;
        }
        f->multiply = true;
        regs |= BIT(f->mul_dest);
        f->tinted_texture = f->texture && f->has_uniform &&
            (f->varying_mask & 3) == 3 && !f->first_lane &&
            f->mul_dest == f->color_reg && f->mul_mask == 15 &&
            !f->mul_scale && !f->mul_modifier &&
            (BIT(f->mul_arg[0].reg) | BIT(f->mul_arg[1].reg)) == (BIT(14) | BIT(15)) &&
            f->mul_arg[0].swizzle == 0xe4 && f->mul_arg[1].swizzle == 0xe4 &&
            !f->mul_arg[0].absolute && !f->mul_arg[1].absolute &&
            !f->mul_arg[0].negate && !f->mul_arg[1].negate;
    }
    if (regs & BIT(f->color_reg)) {
        return MALI_JOB_DONE;
    }
unsupported:
    qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported fragment %08x control %08x "
                  "varying %08x\n", code, instruction,
                  words > 1 ? ldl_le_p(shader + 4) : 0);
    return MALI_JOB_INVALID;
}

MaliJobResult mali_fragment_get(MaliFragmentJob *job, hwaddr address,
                                const MaliFragment **fragment)
{
    gpointer key = GUINT_TO_POINTER((uint32_t)address);
    MaliFragment *state;
    MaliJobResult result;

    if (!job->states) {
        job->states = g_hash_table_new_full(g_direct_hash, g_direct_equal, NULL, g_free);
    }
    state = g_hash_table_lookup(job->states, key);
    if (!state) {
        if (g_hash_table_size(job->states) >= 16384) {
            return MALI_JOB_INVALID;
        }
        state = g_new0(MaliFragment, 1);
        result = fragment_decode(job, address, state);
        if (result != MALI_JOB_DONE) {
            g_free(state);
            return result;
        }
        g_hash_table_insert(job->states, key, state);
    }
    *fragment = state;
    return MALI_JOB_DONE;
}

void mali_fragment_job_clear(MaliFragmentJob *job)
{
    g_clear_pointer(&job->states, g_hash_table_unref);
    g_clear_pointer(&job->textures, g_hash_table_unref);
}

static float blend_factor(unsigned code, const float *src, const float *dst,
                          const float *constant, unsigned channel)
{
    unsigned c = code & BIT(4) ? 3 : channel;
    float factor = 0;

    switch (code & 7) {
    case 0: factor = src[c]; break;
    case 1: factor = dst[c]; break;
    case 2: factor = constant[c]; break;
    case 4: factor = channel == 3 ? 1 : fminf(src[3], 1 - dst[3]); break;
    }
    return code & BIT(3) ? 1 - factor : factor;
}

static unsigned unorm8(float value)
{
    return fmaxf(0, fminf(value, 1)) * 255 + 0.5f;
}

#ifdef MALI_NEON
static inline MaliColor fragment_clamp(MaliColor value)
{
    return vmaxnmq_f32(vdupq_n_f32(0), vminnmq_f32(value, vdupq_n_f32(1)));
}

static inline uint32_t fragment_pack_vector(MaliColor value)
{
    uint32x4_t bytes = vcvtq_u32_f32(fragment_clamp(value) * 255.0f + 0.5f);
    uint16x4_t lower = vmovn_u32(bytes);
    uint8x8_t packed = vmovn_u16(vcombine_u16(lower, lower));

    return le32_to_cpu(vget_lane_u32(vreinterpret_u32_u8(packed), 0));
}
#endif

static inline MaliColor fragment_color(const float *value)
{
    MaliColor color;

    memcpy(&color, value, sizeof(color));
    return color;
}

static uint32_t fragment_pack(MaliColor value)
{
#ifdef MALI_NEON
    return fragment_pack_vector(value);
#else
    return unorm8(value[0]) | unorm8(value[1]) << 8 |
        unorm8(value[2]) << 16 | unorm8(value[3]) << 24;
#endif
}

static G_GNUC_NO_INLINE uint32_t fragment_blend_general(const MaliFragment *f,
                                                       MaliColor value,
                                                       uint32_t destination)
{
    float src[4], dst[4];
    uint32_t color = destination;

    for (unsigned i = 0; i < 4; i++) {
        src[i] = fmaxf(0, fminf(value[i], 1));
        dst[i] = extract32(destination, 8 * i, 8) / 255.0f;
    }
    for (unsigned i = 0; i < 4; i++) {
        unsigned op, s, d;
        float a, b, out;

        if (!(f->blend & BIT(28 + i))) {
            continue;
        }
        if (i < 3) {
            op = f->blend & 7;
            s = extract32(f->blend, 6, 5);
            d = extract32(f->blend, 11, 5);
        } else {
            op = extract32(f->blend, 3, 3);
            s = extract32(f->blend, 16, 4);
            d = extract32(f->blend, 20, 4);
        }
        a = src[i] * blend_factor(s, src, dst, f->blend_color, i);
        b = dst[i] * blend_factor(d, src, dst, f->blend_color, i);
        switch (op) {
        case 0: out = a - b; break;
        case 1: out = b - a; break;
        case 2: out = a + b; break;
        case 4: out = fminf(src[i], dst[i]); break;
        default: out = fmaxf(src[i], dst[i]); break;
        }
        color = deposit32(color, 8 * i, 8, unorm8(out));
    }
    return color;
}

static inline uint32_t fragment_blend(const MaliFragment *f, MaliColor value,
                                      uint32_t destination)
{
    if (f->blend == PP_DIRECT_COLOR) {
        return fragment_pack(value);
    }
    if (f->blend == PP_SOURCE_OVER) {
        float alpha = fmaxf(0, fminf(value[3], 1));
        float rest;

        if (alpha == 0) {
            return destination;
        }
        if (alpha == 1) {
            return fragment_pack(value);
        }

        rest = (1 - alpha) / 255.0f;
#ifdef MALI_NEON
        MaliColor covered = fragment_clamp(value) * alpha;

        covered[3] = alpha;
        return fragment_pack_vector(covered + pixel_channels(destination) * rest);
#else
        uint32_t color = unorm8(alpha + (destination >> 24) * rest) << 24;
        for (unsigned i = 0; i < 3; i++) {
            float covered = fmaxf(0, fminf(value[i], 1)) * alpha;

            color |= unorm8(covered + extract32(destination, i * 8, 8) * rest) << (i * 8);
        }
        return color;
#endif
    }
    return fragment_blend_general(f, value, destination);
}

static float fragment_arg(const MaliFragmentOperand *arg, const float *val, unsigned lane)
{
    float result = val[extract32(arg->swizzle, 2 * lane, 2)];

    if (arg->absolute) {
        result = fabsf(result);
    }
    return arg->negate ? -result : result;
}

/* Keep the interpreter's register array off the common pixel paths. */
static G_GNUC_NO_INLINE uint32_t fragment_evaluate(const MaliFragment *f,
                                                   MaliColor varying,
                                                   uint32_t destination)
{
    unsigned lane = f->first_lane;
    float input[4] = { 0 }, texel[4], output[4] = { 0 };
    const float *source[16] = { 0 };

    for (unsigned i = 0; i < 4; i++) {
        if (f->varying_mask & BIT(i)) {
            input[i] = varying[lane++ & 3];
        }
    }
    source[f->varying_reg] = input;
    if (f->texture) {
        MaliColor color = texture_sample(f->texture, fragment_color(input));

        memcpy(texel, &color, sizeof(texel));
        source[14] = texel;
    }
    if (f->has_uniform) {
        source[15] = f->uniform;
    }
    if (f->multiply) {
        const MaliFragmentOperand *a = &f->mul_arg[0], *b = &f->mul_arg[1];

        if (source[f->mul_dest]) {
            memcpy(output, source[f->mul_dest], sizeof(output));
        }
        for (unsigned i = 0; i < 4; i++) {
            if (f->mul_mask & BIT(i)) {
                float v = fragment_arg(a, source[a->reg], i);

                if (f->mul_scale != 31) {
                    static const float scale[] = { 1, 2, 4, 8, 1, .125, .25, .5 };

                    v *= fragment_arg(b, source[b->reg], i) * scale[f->mul_scale];
                }
                switch (f->mul_modifier) {
                case 1: v = fminf(fmaxf(v, 0), 1); break;
                case 2: v = fmaxf(0, v); break;
                case 3: v = nearbyintf(v); break;
                }
                output[i] = v;
            }
        }
        source[f->mul_dest] = output;
    }
    return fragment_blend(f, fragment_color(source[f->color_reg]), destination);
}

uint32_t mali_fragment_pixel(const MaliFragment *f, MaliColor varying,
                             uint32_t destination)
{
    if (!f->multiply && !f->texture && f->varying_mask == 15 && !f->first_lane) {
        return fragment_blend(f, varying, destination);
    }
    if (f->tinted_texture) {
        if (f->blend == PP_SOURCE_OVER && f->uniform[3] == 0) {
            return destination;
        }
        return fragment_blend(f, texture_sample(f->texture, varying) *
                              fragment_color(f->uniform), destination);
    }
    return fragment_evaluate(f, varying, destination);
}
