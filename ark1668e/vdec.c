/*
 * ARK1668E Hantro G1 decoder register interface.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "exec/address-spaces.h"
#include "hw/irq.h"
#include "hw/sysbus.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/main-loop.h"
#include "qemu/module.h"
#include "qemu/units.h"
#include "system/dma.h"
#include "ipk-yuv.h"
#ifdef __APPLE__
#include "ipk-vdec-h264.h"
#include "ipk-vdec-jpeg.h"
#include "ipk-vdec-vt.h"
#endif

#define TYPE_IPK_VDEC "ipk-vdec"
OBJECT_DECLARE_SIMPLE_TYPE(IpkVdec, IPK_VDEC)

enum {
    ID = 0,
    DEC_INTERRUPT = 1,
    DEC_CONFIG = 2,
    DEC_CONTROL = 3,
    DEC_SIZE = 4,
    JPEG_CONTROL = 5,
    STREAM_LENGTH = 6,
    JPEG_FORMAT_EXT = 7,
    JPEG_RESTART = 8,
    STREAM = 12,
    OUTPUT_Y = 13,
    OUTPUT_UV = 14,
    JPEG_SLICE = 15,
    JPEG_TABLES = 40,
    JPEG_COEFFICIENTS = 41,
    SYNTH_CONFIG = 50,
    SYNTH_CONFIG_2 = 54,
    FUSE_CONFIG = 57,
    PP_INTERRUPT = 60,
    PP_FUSE = 99,
    PP_SYNTH_CONFIG = 100,
    REG_COUNT = 101,
    MMIO_SIZE = 0x1000,
    ASIC_ID = 0x67318882,
    DEC_ENABLE = 1,
    IRQ_DISABLE = 1 << 4,
    DEC_ABORT = 1 << 5,
    IRQ_PENDING = 1 << 8,
    DEC_READY = 1 << 12,
    DEC_BUS_ERROR = 1 << 13,
    DEC_BUFFER_EMPTY = 1 << 14,
    DEC_STREAM_ERROR = 1 << 16,
    DEC_OUTPUT_DISABLE = 1 << 15,
    H264 = 0,
    H264_AUX_BASE = 40,
    H264_NATIVE_OUTPUT = BIT(19) | BIT(8),
    H264_TILED_OUTPUT = BIT(17) | BIT(7),
    H264_SEPARATE_CHROMA = BIT(24),
    H264_SCALING_MATRIX = BIT(24),
    JPEG = 3,
    JPEG_PROGRESSIVE = BIT(24),
    JPEG_PROGRESSIVE_CAP = BIT(22),
    JPEG_PROGRESSIVE_FUSE = BIT(24),
    JPEG_400 = 0,
    JPEG_420 = 2,
    JPEG_422 = 3,
    JPEG_444 = 4,
    JPEG_440 = 5,
    JPEG_411 = 6,
    JPEG_EXTENSIONS = BIT(31),
    JPEG_STREAM_ALL = BIT(6),
    JPEG_FILL_RIGHT = BIT(7),
    JPEG_STREAM_START = 0x3fu << 26,
    JPEG_FILL_DOWN = BIT(26),
    JPEG_WIDTH_DIV8 = BIT(25),
    JPEG_HEIGHT_DIV8 = BIT(24),
    /* Covers the largest supported baseline frame including byte stuffing. */
    MAX_JPEG_BYTES = 32 * MiB,
    MAX_WIDTH = 1920,
    MAX_HEIGHT = 1088,
};

/* Word indices within the post-processor register bank. */
enum {
    PP_DEVICE_CONFIG = 1,
    PP_DEINTERLACE = 2,
    PP_INPUT_Y = 3,
    PP_INPUT_CB = 4,
    PP_INPUT_CR = 5,
    PP_OUTPUT = 6,
    PP_OUTPUT_UV = 7,
    PP_CONTRAST = 8,
    PP_ORDER = 9,
    PP_COLOR = 10,
    PP_CROP_X_ROTATION = 11,
    PP_INPUT_SIZE = 12,
    PP_RANGE = 19,
    PP_SCALE = 20,
    PP_INVERSE_SCALE = 21,
    PP_RED_MASK = 22,
    PP_GREEN_MASK = 23,
    PP_BLUE_MASK = 24,
    PP_CONTROL = 25,
    PP_EXT_FORMAT = 26,
    PP_ORIGINAL_WIDTH = 28,
    PP_MASK2 = 29,
    PP_CROSS = 30,
    PP_DITHER = 31,
    PP_DISPLAY = 32,
    PP_ENABLE = 1,
    PP_PIPELINE = 1 << 1,
    PP_IN_NATIVE_ORDER = BIT(7) | BIT(10),
    PP_OUT_NATIVE_ORDER = BIT(5) | BIT(6),
    PP_INPUT_YUYV = 0,
    PP_INPUT_NV12 = 1,
    PP_INPUT_YUV420P = 2,
    PP_INPUT_YUV400 = 3,
    PP_INPUT_NV16 = 4,
    PP_INPUT_YUV440SP = 6,
    PP_INPUT_EXTENSION = 7,
    PP_INPUT_NV24 = PP_INPUT_EXTENSION,
    PP_INPUT_YUV411SP = 8,
    PP_OUTPUT_RGB = 0,
    PP_OUTPUT_YUYV = 3,
    PP_OUTPUT_NV12 = 5,
    PP_ROTATE_RIGHT = 1,
    PP_ROTATE_LEFT = 2,
    PP_FLIP_HORIZONTAL = 3,
    PP_FLIP_VERTICAL = 4,
    PP_ROTATE_180 = 5,
    PP_SCALE_FRACTION = 16,
    PP_SCALE_ONE = 1 << PP_SCALE_FRACTION,
    PP_SCALE_CAPABILITY = 1 << 26,
};

struct IpkVdec {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq;
    QEMUBH *job;
    QEMUBH *pp_job;
    uint32_t reg[REG_COUNT];
    uint32_t latched[PP_INTERRUPT + 1];
    uint32_t pp_latched[PP_FUSE - PP_INTERRUPT];
    GByteArray *jpeg_input;
#ifdef __APPLE__
    IpkVtDecoder *jpeg;
    IpkVtDecoder *h264;
    uint32_t h264_context;
#endif
};

typedef struct IpkPpLayout {
    unsigned x, y, width, height, stride;
    IpkYuvFormat format;
} IpkPpLayout;

typedef struct IpkPpColor {
    unsigned a1, a2, b, c, d, e;
    unsigned low, high;
    int middle_offset, high_offset, brightness, black;
    unsigned pad[3];
    uint32_t mask[3], alpha;
} IpkPpColor;

static void pp_rgb_setup(IpkPpColor *color, const uint32_t *reg)
{
    uint32_t level = reg[PP_ORDER], coeff = reg[PP_COLOR];
    uint32_t crop = reg[PP_CROP_X_ROTATION], contrast = reg[PP_CONTRAST];

    *color = (IpkPpColor) {
        .a1 = extract32(level, 8, 10),
        .a2 = extract32(level, 18, 10),
        .b = extract32(coeff, 0, 10),
        .c = extract32(coeff, 10, 10),
        .d = extract32(coeff, 20, 10),
        .e = extract32(crop, 0, 10),
        .low = extract32(contrast, 24, 8),
        .high = extract32(level, 0, 8),
        .middle_offset = sextract32(contrast, 0, 10),
        .high_offset = sextract32(contrast, 10, 10),
        .brightness = sextract32(crop, 10, 8),
        .black = reg[PP_RANGE] & BIT(29) ? 0 : 16,
        .pad = {
            extract32(reg[PP_RANGE], 23, 5),
            extract32(reg[PP_RANGE], 18, 5),
            extract32(reg[PP_SCALE], 18, 5),
        },
        .mask = { reg[PP_RED_MASK], reg[PP_GREEN_MASK], reg[PP_BLUE_MASK] },
        .alpha = reg[PP_RED_MASK] & reg[PP_GREEN_MASK] & reg[PP_BLUE_MASK],
    };
}

static uint32_t pp_rgb_pixel(const IpkPpColor *color, IpkYuv sample)
{
    int y = sample.y - color->black;
    int u = sample.u - 128;
    int v = sample.v - 128;
    int offset = 0;
    int a = color->a1;
    int luma;
    int channel[3];
    uint32_t result = color->alpha;

    if (y >= (int)color->high) {
        offset = color->high_offset;
    } else if (y >= (int)color->low) {
        offset = color->middle_offset;
        a = color->a2;
    }
    luma = y * a + (offset + color->brightness) * 256 + 128;
    channel[0] = luma + (int)color->b * v;
    channel[1] = luma - (int)color->c * v - (int)color->d * u;
    channel[2] = luma + (int)color->e * u;
    for (unsigned i = 0; i < G_N_ELEMENTS(channel); i++) {
        uint32_t value = CLAMP(channel[i] >> 8, 0, 255);

        result |= ((value << 24) >> color->pad[i]) & color->mask[i];
    }
    return result;
}

static bool pp_layout(const uint32_t *reg, IpkPpLayout *src,
                      IpkPpLayout *dst, bool pipeline)
{
    static const IpkYuvFormat packed[] = {
        IPK_YUYV, IPK_YVYU, IPK_UYVY, IPK_VYUY,
    };
    uint32_t control = reg[PP_CONTROL], ext = reg[PP_DISPLAY];
    uint32_t size = reg[PP_INPUT_SIZE], order = reg[PP_DEVICE_CONFIG];
    unsigned hscale = extract32(reg[PP_SCALE], 25, 2);
    unsigned vscale = extract32(reg[PP_SCALE], 23, 2);
    unsigned out_format = extract32(control, 26, 3);
    unsigned in_format = extract32(control, 29, 3);
    unsigned rotation = extract32(reg[PP_CROP_X_ROTATION], 18, 3);
    bool quarter_turn = rotation == PP_ROTATE_RIGHT || rotation == PP_ROTATE_LEFT;
    unsigned view_width, view_height;

    if (in_format == PP_INPUT_EXTENSION) {
        in_format += extract32(reg[PP_EXT_FORMAT], 29, 3);
    }
    switch (in_format) {
    case PP_INPUT_YUYV:
        src->format = packed[extract32(reg[PP_ORDER], 30, 2)];
        break;
    case PP_INPUT_NV12:
        src->format = IPK_NV12;
        break;
    case PP_INPUT_YUV420P:
        src->format = IPK_YUV420P;
        break;
    case PP_INPUT_YUV400:
        src->format = IPK_YUV400;
        break;
    case PP_INPUT_NV16:
        src->format = IPK_NV16;
        break;
    case PP_INPUT_YUV440SP:
        src->format = IPK_YUV440SP;
        break;
    case PP_INPUT_NV24:
        src->format = IPK_NV24;
        break;
    case PP_INPUT_YUV411SP:
        src->format = IPK_YUV411SP;
        break;
    default:
        return false;
    }
    if ((out_format != PP_OUTPUT_YUYV && out_format != PP_OUTPUT_NV12 &&
         out_format != PP_OUTPUT_RGB) ||
        (order & PP_OUT_NATIVE_ORDER) != PP_OUT_NATIVE_ORDER ||
        (!pipeline && (order & PP_IN_NATIVE_ORDER) != PP_IN_NATIVE_ORDER) ||
        (control & (BIT(3) | BIT(2))) ||
        rotation > PP_ROTATE_180 ||
        (reg[PP_DEINTERLACE] & BIT(31)) || (reg[PP_RANGE] & (BIT(31) | BIT(30))) ||
        extract32(reg[PP_SCALE], 27, 4) || (reg[PP_CROSS] & MAKE_64BIT_MASK(26, 4)) ||
        ((reg[PP_ORIGINAL_WIDTH] | reg[PP_MASK2]) & BIT(22)) ||
        (out_format == PP_OUTPUT_RGB && extract32(reg[PP_DITHER], 26, 6))) {
        return false;
    }

    src->x = (extract32(reg[PP_CROP_X_ROTATION], 21, 9) |
              extract32(ext, 20, 3) << 9) * 16;
    src->y = (extract32(size, 24, 8) | extract32(ext, 23, 3) << 8) * 16;
    src->width = (extract32(size, 0, 9) | extract32(ext, 26, 3) << 9) * 16;
    src->height = (extract32(size, 9, 8) | extract32(ext, 29, 3) << 8) * 16;
    src->stride = extract32(reg[PP_ORIGINAL_WIDTH], 23, 9) * 16;
    if (!src->stride) {
        src->stride = src->x + src->width;
    }

    if (src->width < 16 || src->height < 16 ||
        src->x + src->width > src->stride || src->stride > MAX_WIDTH ||
        src->y + src->height > MAX_HEIGHT) {
        return false;
    }
    src->width -= control & BIT(1) ? 8 : 0;
    src->height -= control & BIT(0) ? 8 : 0;
    dst->width = extract32(control, 4, 11);
    dst->height = extract32(control, 15, 11);
    dst->stride = extract32(ext, 0, 12);
    if (!dst->stride) {
        dst->stride = dst->width;
    }
    view_width = quarter_turn ? src->height : src->width;
    view_height = quarter_turn ? src->width : src->height;
    return dst->width && !(dst->width & 1) && dst->width <= MAX_WIDTH &&
           dst->height && dst->height <= MAX_HEIGHT &&
           (out_format != PP_OUTPUT_NV12 || !(dst->height & 1)) &&
           dst->stride >= dst->width && !(dst->stride & 1) &&
           hscale < 3 && vscale < 3 &&
           (hscale || dst->width <= view_width) &&
           (vscale || dst->height <= view_height);
}

static bool pp_map_destination(uint32_t addr, unsigned stride,
                               unsigned row_bytes, unsigned height)
{
    IpkRam output;

    if (!ipk_ram_map(&output, addr, (height - 1) * stride + row_bytes, true)) {
        return false;
    }
    ipk_ram_unmap(&output);
    return true;
}

static bool pp_write_plane(uint32_t addr, const uint8_t *data,
                           unsigned stride, unsigned row_bytes, unsigned height)
{
    bool contiguous = stride == row_bytes;
    unsigned writes = contiguous ? 1 : height;
    unsigned length = row_bytes * (contiguous ? height : 1);

    for (unsigned y = 0; y < writes; y++) {
        if (dma_memory_write(&address_space_memory,
                             addr + (hwaddr)y * stride,
                             data + y * row_bytes, length,
                             MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return false;
        }
    }
    return true;
}

static int pp_scale_step(unsigned mode, unsigned inverse,
                         unsigned active, unsigned output)
{
    if (!mode) {
        return PP_SCALE_ONE;
    }
    if (mode == 1 && inverse) {
        return inverse;
    }
    return active * PP_SCALE_ONE / output;
}

static IpkYuv pp_sample(const IpkYuvFrame *src, int fx, int fy,
                        const IpkPpLayout *crop, unsigned right, unsigned bottom)
{
    unsigned x = MAX(fx, (int)(crop->x * PP_SCALE_ONE));
    unsigned y = MAX(fy, (int)(crop->y * PP_SCALE_ONE));
    unsigned shift = PP_SCALE_FRACTION - IPK_SCALE_SHIFT;

    return ipk_yuv_filter(src, x >> shift, y >> shift, right, bottom);
}

static bool pp_render(const uint32_t *reg, const IpkYuvFrame *decoded)
{
    IpkPpLayout src = { 0 }, dst = { 0 };
    IpkYuvFrame mapped = { 0 };
    IpkPpColor color;
    g_autofree uint8_t *pixels = NULL, *chroma = NULL;
    unsigned right, bottom, row_bytes, stride, pixel_size;
    unsigned out_format = extract32(reg[PP_CONTROL], 26, 3);
    bool rgb = out_format == PP_OUTPUT_RGB;
    bool nv12 = out_format == PP_OUTPUT_NV12;
    unsigned rotation = extract32(reg[PP_CROP_X_ROTATION], 18, 3);
    bool transpose = rotation == PP_ROTATE_RIGHT || rotation == PP_ROTATE_LEFT;
    bool reverse_x = rotation == PP_ROTATE_LEFT || rotation == PP_FLIP_HORIZONTAL ||
        rotation == PP_ROTATE_180;
    bool reverse_y = rotation == PP_ROTATE_RIGHT || rotation == PP_FLIP_VERTICAL ||
        rotation == PP_ROTATE_180;
    unsigned y_first = extract32(reg[PP_ORDER], 29, 1);
    unsigned u_first = (y_first ^ 1) + 2 * extract32(reg[PP_ORDER], 28, 1);
    int dx, dy, hx, hy, vx, vy, fx0, fy0;
    const IpkYuvFrame *input = decoded;

    if (!pp_layout(reg, &src, &dst, decoded != NULL)) {
        return false;
    }
    right = src.x + src.width - 1;
    bottom = src.y + src.height - 1;
    pixel_size = nv12 ? 1 : rgb && !(reg[PP_RANGE] & BIT(28)) ? 4 : 2;
    row_bytes = pixel_size * dst.width;
    stride = pixel_size * dst.stride;
    if (!pp_map_destination(reg[PP_OUTPUT], stride, row_bytes, dst.height) ||
        (nv12 && !pp_map_destination(reg[PP_OUTPUT_UV], stride, row_bytes,
                                     dst.height / 2))) {
        return false;
    }

    if (decoded) {
        if (src.format != decoded->format ||
            right >= decoded->width || bottom >= decoded->height) {
            return false;
        }
    } else {
        uint32_t address[3] = { reg[PP_INPUT_Y], reg[PP_INPUT_CB], reg[PP_INPUT_CR] };

        if (!ipk_yuv_map(&mapped, src.format, src.stride,
                         QEMU_ALIGN_UP(bottom + 1, 2), address, false)) {
            return false;
        }
        input = &mapped;
    }

    /* The PP rotates the crop before applying its horizontal and vertical ratios. */
    dx = pp_scale_step(extract32(reg[PP_SCALE], 25, 2),
                       extract32(reg[PP_INVERSE_SCALE], 16, 16),
                       transpose ? src.height : src.width, dst.width);
    dy = pp_scale_step(extract32(reg[PP_SCALE], 23, 2),
                       extract32(reg[PP_INVERSE_SCALE], 0, 16),
                       transpose ? src.width : src.height, dst.height);
    fx0 = (reverse_x ? right : src.x) * PP_SCALE_ONE;
    fy0 = (reverse_y ? bottom : src.y) * PP_SCALE_ONE;
    hx = transpose ? 0 : reverse_x ? -dx : dx;
    hy = transpose ? (reverse_y ? -dx : dx) : 0;
    vx = transpose ? (reverse_x ? -dy : dy) : 0;
    vy = transpose ? 0 : reverse_y ? -dy : dy;
    if (rgb) {
        pp_rgb_setup(&color, reg);
    }

    /* Stage the result so overlapping input and output remain well defined. */
    pixels = g_malloc(row_bytes * dst.height);
    if (nv12) {
        chroma = g_malloc(row_bytes * dst.height / 2);
    }
    for (unsigned y = 0; y < dst.height; y++) {
        int fx = fx0 + (int)y * vx;
        int fy = fy0 + (int)y * vy;
        uint8_t *row = pixels + y * row_bytes;

        for (unsigned x = 0; x < dst.width; x += 2) {
            IpkYuv a = pp_sample(input, fx, fy, &src, right, bottom);
            IpkYuv b = pp_sample(input, fx + hx, fy + hy, &src, right, bottom);

            if (rgb) {
                uint32_t first = pp_rgb_pixel(&color, a);
                uint32_t second = pp_rgb_pixel(&color, b);

                if (pixel_size == 4) {
                    stl_le_p(row + x * 4, first);
                    stl_le_p(row + (x + 1) * 4, second);
                } else {
                    stw_le_p(row + x * 2, first >> 16);
                    stw_le_p(row + (x + 1) * 2, second >> 16);
                }
            } else if (nv12) {
                row[x] = a.y;
                row[x + 1] = b.y;
                if (!(y & 1)) {
                    IpkYuv c = pp_sample(input, fx + vx, fy + vy, &src, right, bottom);
                    IpkYuv d = pp_sample(input, fx + vx + hx, fy + vy + hy,
                                         &src, right, bottom);
                    uint8_t *uv = chroma + y / 2 * row_bytes + x;

                    uv[0] = (a.u + b.u + c.u + d.u + 2) / 4;
                    uv[1] = (a.v + b.v + c.v + d.v + 2) / 4;
                }
            } else {
                uint8_t *pair = row + 2 * x;

                pair[y_first] = a.y;
                pair[y_first + 2] = b.y;
                pair[u_first] = (a.u + b.u + 1) / 2;
                pair[u_first ^ 2] = (a.v + b.v + 1) / 2;
            }
            fx += 2 * hx;
            fy += 2 * hy;
        }
    }
    ipk_yuv_unmap(&mapped);

    return pp_write_plane(reg[PP_OUTPUT], pixels, stride, row_bytes, dst.height) &&
        (!nv12 || pp_write_plane(reg[PP_OUTPUT_UV], chroma, stride, row_bytes,
                                dst.height / 2));
}

#ifdef __APPLE__
static void jpeg_segment(GByteArray *image, uint8_t marker,
                         const uint8_t *data, unsigned bytes)
{
    unsigned length = bytes + 2;
    uint8_t header[] = { 0xff, marker, length >> 8, length & 0xff };

    g_byte_array_append(image, header, sizeof(header));
    g_byte_array_append(image, data, bytes);
}

static unsigned jpeg_huffman_counts(const uint32_t *reg, unsigned table,
                                    unsigned offset, uint8_t *counts)
{
    static const struct {
        uint8_t reg, width, shift;
    } fields[4][16] = {
        {
            { 16, 2, 0 }, { 16, 3, 3 }, { 16, 4, 7 }, { 16, 5, 11 },
            { 16, 6, 16 }, { 16, 7, 24 }, { 17, 8, 0 }, { 17, 8, 8 },
            { 17, 8, 16 }, { 17, 8, 24 }, { 18, 8, 0 }, { 18, 8, 8 },
            { 18, 8, 16 }, { 18, 8, 24 }, { 19, 8, 0 }, { 19, 8, 8 },
        }, {
            { 19, 2, 16 }, { 19, 3, 19 }, { 19, 4, 23 }, { 19, 5, 27 },
            { 20, 6, 0 }, { 20, 7, 8 }, { 20, 8, 16 }, { 20, 8, 24 },
            { 21, 8, 0 }, { 21, 8, 8 }, { 21, 8, 16 }, { 21, 8, 24 },
            { 22, 8, 0 }, { 22, 8, 8 }, { 22, 8, 16 }, { 22, 8, 24 },
        }, {
            { 23, 2, 0 }, { 23, 3, 4 }, { 23, 4, 8 }, { 23, 4, 12 },
            { 23, 4, 16 }, { 23, 4, 20 }, { 23, 4, 24 }, { 23, 4, 28 },
            { 24, 4, 0 }, { 24, 4, 4 }, { 24, 4, 8 }, { 24, 4, 12 },
            { 24, 4, 16 }, { 24, 4, 20 }, { 24, 4, 24 }, { 24, 4, 28 },
        }, {
            { 25, 2, 0 }, { 25, 3, 4 }, { 25, 4, 8 }, { 25, 4, 12 },
            { 25, 4, 16 }, { 25, 4, 20 }, { 25, 4, 24 }, { 25, 4, 28 },
            { 26, 4, 0 }, { 26, 4, 4 }, { 26, 4, 8 }, { 26, 4, 12 },
            { 26, 4, 16 }, { 26, 4, 20 }, { 26, 4, 24 }, { 26, 4, 28 },
        },
    };
    unsigned codes = 0;

    for (unsigned i = 0; i < 16; i++) {
        counts[i] = extract32(reg[fields[table][i].reg + offset],
                              fields[table][i].shift, fields[table][i].width);
        codes += counts[i];
    }
    return codes;
}

static bool jpeg_huffman(GByteArray *image, const uint32_t *reg,
                          const uint8_t *table, bool grayscale)
{
    enum { AC_SYMBOLS = 162, DC_SYMBOLS = 12 };
    static const unsigned capacities[] = {
        AC_SYMBOLS, AC_SYMBOLS, DC_SYMBOLS, DC_SYMBOLS,
    };
    static const uint8_t selectors[] = { 0x10, 0x11, 0, 1 };

    /* A table unused by Cb and Cr may contain zero codes. */
    unsigned needed = BIT(0) | BIT(2);
    unsigned offset = 0;

    if (!grayscale) {
        needed |= BIT(extract32(reg[JPEG_CONTROL], 4, 1)) |
            BIT(extract32(reg[JPEG_CONTROL], 5, 1)) |
            BIT(2 + extract32(reg[JPEG_CONTROL], 2, 1)) |
            BIT(2 + extract32(reg[JPEG_CONTROL], 3, 1));
    }
    for (unsigned i = 0; i < G_N_ELEMENTS(selectors); i++) {
        uint8_t dht[17 + AC_SYMBOLS] = { selectors[i] };
        unsigned codes = jpeg_huffman_counts(reg, i, 0, dht + 1);
        if (needed & BIT(i)) {
            if (!codes || codes > capacities[i]) {
                return false;
            }
            memcpy(dht + 17, table + offset, codes);
            jpeg_segment(image, 0xc4, dht, 17 + codes);
        }
        offset += capacities[i];
    }
    return true;
}

static const uint8_t jpeg_sampling[] = {
    [JPEG_400] = 0x11,
    [JPEG_420] = 0x22,
    [JPEG_422] = 0x21,
    [JPEG_444] = 0x11,
    [JPEG_440] = 0x12,
    [JPEG_411] = 0x41,
};

static bool jpeg_header(GByteArray *image, const uint32_t *reg,
                         unsigned width, unsigned height, unsigned mode)
{
    enum { QUANT_SIZE = 64, MAX_QUANT = 3, HUFFMAN_SIZE = 2 * 162 + 2 * 12 };
    unsigned q_count = extract32(reg[JPEG_CONTROL], 11, 2);
    unsigned table_size = q_count * QUANT_SIZE + HUFFMAN_SIZE;
    bool grayscale = mode == JPEG_400;
    uint8_t tables[MAX_QUANT * QUANT_SIZE + HUFFMAN_SIZE];
    IpkRam memory = { 0 };
    uint8_t sof[] = {
        8, height >> 8, height & 0xff, width >> 8, width & 0xff,
        grayscale ? 1 : 3,
        1, jpeg_sampling[mode], 0,
        2, 0x11, q_count > 1 ? 1 : 0,
        3, 0x11, q_count ? q_count - 1 : 0,
    };
    uint8_t sos[] = {
        3, 1, 0,
        2, (extract32(reg[JPEG_CONTROL], 2, 1) << 4) |
            extract32(reg[JPEG_CONTROL], 4, 1),
        3, (extract32(reg[JPEG_CONTROL], 3, 1) << 4) |
            extract32(reg[JPEG_CONTROL], 5, 1),
        0, 63, 0,
    };
    static const uint8_t grayscale_sos[] = { 1, 1, 0, 0, 63, 0 };

    if (!q_count || !ipk_ram_map(&memory, reg[JPEG_TABLES], table_size, false)) {
        return false;
    }
    /* The ARM DWL packs table bytes high first into little-endian words. */
    for (unsigned i = 0; i < table_size; i++) {
        tables[i] = memory.data[i ^ 3];
    }
    ipk_ram_unmap(&memory);
    g_byte_array_append(image, (const uint8_t *)"\xff\xd8", 2);
    for (unsigned i = 0; i < q_count; i++) {
        uint8_t dqt[1 + QUANT_SIZE] = { i };

        for (unsigned j = 0; j < QUANT_SIZE; j++) {
            uint8_t coefficient = tables[i * QUANT_SIZE + ipk_jpeg_zigzag[j]];

            if (!coefficient) {
                return false;
            }
            dqt[1 + j] = coefficient;
        }
        jpeg_segment(image, 0xdb, dqt, sizeof(dqt));
    }
    jpeg_segment(image, 0xc0, sof, grayscale ? 9 : sizeof(sof));
    if (!jpeg_huffman(image, reg, tables + q_count * QUANT_SIZE, grayscale)) {
        return false;
    }
    if (reg[JPEG_CONTROL] & BIT(25)) {
        uint8_t dri[] = { (reg[JPEG_RESTART] >> 8) & 0xff, reg[JPEG_RESTART] & 0xff };

        jpeg_segment(image, 0xdd, dri, sizeof(dri));
    }
    if (grayscale) {
        jpeg_segment(image, 0xda, grayscale_sos, sizeof(grayscale_sos));
    } else {
        jpeg_segment(image, 0xda, sos, sizeof(sos));
    }
    return true;
}

static unsigned jpeg_width(const uint32_t *reg)
{
    return (extract32(reg[DEC_SIZE], 23, 9) |
            extract32(reg[DEC_SIZE], 3, 3) << 9) * 16;
}

static unsigned jpeg_height(const uint32_t *reg)
{
    return (extract32(reg[DEC_SIZE], 11, 8) |
            extract32(reg[DEC_SIZE], 0, 3) << 8) * 16;
}

static size_t jpeg_scan_end(const GByteArray *input)
{
    for (size_t pos = 0; pos + 1 < input->len; pos++) {
        unsigned marker = input->data[pos + 1];

        if (input->data[pos] == 0xff && marker && marker != 0xff &&
            (marker < 0xd0 || marker > 0xd7)) {
            while (pos && input->data[pos - 1] == 0xff) {
                pos--;
            }
            return pos;
        }
    }
    return input->len;
}

static uint32_t jpeg_progressive_scan(const uint32_t *reg, const uint8_t *data,
                                      size_t length, size_t *consumed)
{
    uint32_t control = reg[JPEG_FORMAT_EXT];
    unsigned mode = extract32(reg[JPEG_CONTROL], 8, 3);
    unsigned width = jpeg_width(reg), height = jpeg_height(reg);
    bool planar = !(reg[DEC_CONTROL] & DEC_OUTPUT_DISABLE);
    IpkJpegScan scan = {
        .components = planar ? 1 : 3,
        .first = extract32(control, 8, 8),
        .last = extract32(control, 0, 8),
        .high = extract32(control, 20, 4),
        .low = extract32(control, 16, 4),
        .restart = reg[JPEG_CONTROL] & BIT(25) ? reg[JPEG_RESTART] & 0xffff : 0,
    };
    uint8_t tables[576];
    IpkRam ram;
    size_t coefficient_size[3];
    g_autofree uint8_t *coefficients = NULL;
    g_autofree uint8_t *pixels = NULL;
    unsigned columns, rows;

    if (!width || !height || width > MAX_WIDTH || height > MAX_HEIGHT ||
        mode >= G_N_ELEMENTS(jpeg_sampling) || !jpeg_sampling[mode] ||
        (planar ? mode != JPEG_400 : mode == JPEG_400) ||
        (reg[JPEG_SLICE] & 0xff)) {
        return DEC_STREAM_ERROR;
    }
    if (planar) {
        unsigned coded_width = width - ((reg[JPEG_CONTROL] & JPEG_FILL_RIGHT) ? 8 : 0);
        unsigned coded_height = height - ((control & JPEG_FILL_DOWN) ? 8 : 0);

        width -= (control & JPEG_WIDTH_DIV8) ? 8 : 0;
        height -= (control & JPEG_HEIGHT_DIV8) ? 8 : 0;
        scan.columns = coded_width / 8;
        scan.rows = coded_height / 8;
        if (!ipk_ram_map(&ram, reg[OUTPUT_Y], width * height, true)) {
            return DEC_BUS_ERROR;
        }
        ipk_ram_unmap(&ram);
        pixels = g_malloc(width * height);
    }

    if (!ipk_ram_map(&ram, reg[JPEG_TABLES], sizeof(tables), false)) {
        return DEC_BUS_ERROR;
    }
    for (unsigned i = 0; i < sizeof(tables); i++) {
        tables[i] = ram.data[i ^ 3];
    }
    ipk_ram_unmap(&ram);

    unsigned mcu_h = jpeg_sampling[mode] >> 4;
    unsigned mcu_v = jpeg_sampling[mode] & 15;
    columns = width / (8 * mcu_h);
    rows = height / (8 * mcu_v);
    if (!planar) {
        scan.columns = columns;
        scan.rows = rows;
    }
    size_t blocks = columns * rows * (mcu_h * mcu_v + scan.components - 1);
    size_t coefficient_offset = 0;
    coefficients = g_malloc(blocks * IPK_JPEG_COEFFICIENT_BYTES);

    for (unsigned i = 0; i < scan.components; i++) {
        IpkJpegScanComponent *comp = &scan.component[i];
        unsigned capacity = scan.first ? 162 : 12;
        /* The SDK addresses these tables in 32-bit words. Single-component
         * jobs omit the first 32 words used by the other two quant tables. */
        unsigned table = (scan.first ? 48 : 129 + 3 * i) - (planar ? 32 : 0);
        unsigned codes = jpeg_huffman_counts(reg, scan.first ? 0 : 2,
                                             scan.first ? 0 : 2 * i, comp->huffman);

        if (codes > capacity) {
            return DEC_STREAM_ERROR;
        }
        memcpy(comp->huffman + 16, tables + table * 4, codes);
        comp->quant = tables + 64 * i;
        comp->horizontal = i ? 1 : mcu_h;
        comp->vertical = i ? 1 : mcu_v;
        comp->block_stride = columns * comp->horizontal;
        comp->block_rows = rows * comp->vertical;
        size_t bytes = comp->block_stride * comp->block_rows * IPK_JPEG_COEFFICIENT_BYTES;
        if (!ipk_ram_map(&ram, reg[JPEG_COEFFICIENTS + i], bytes, true)) {
            return DEC_BUS_ERROR;
        }
        coefficient_size[i] = bytes;
        comp->coefficients = coefficients + coefficient_offset;
        memcpy(comp->coefficients, ram.data, bytes);
        coefficient_offset += bytes;
        comp->pixels = pixels;
        ipk_ram_unmap(&ram);
    }
    if (!ipk_jpeg_decode_scan(&scan, data, length, consumed)) {
        return DEC_STREAM_ERROR;
    }
    for (unsigned i = 0; i < scan.components; i++) {
        if (dma_memory_write(&address_space_memory, reg[JPEG_COEFFICIENTS + i],
                             scan.component[i].coefficients, coefficient_size[i],
                             MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return DEC_BUS_ERROR;
        }
    }
    if (pixels && dma_memory_write(&address_space_memory, reg[OUTPUT_Y], pixels,
                                   width * height, MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
        return DEC_BUS_ERROR;
    }
    return DEC_READY;
}

static uint32_t vdec_jpeg_progressive(IpkVdec *s)
{
    const uint32_t *reg = s->latched;
    unsigned start = extract32(reg[JPEG_CONTROL], 26, 6);
    unsigned length = extract32(reg[STREAM_LENGTH], 0, 24);
    unsigned offset = start / 8;
    g_autoptr(GByteArray) input = g_steal_pointer(&s->jpeg_input);
    IpkRam source;
    size_t end, consumed, prefix = input ? input->len : 0;

    if ((start & 7) || offset >= length || length - offset > MAX_JPEG_BYTES - prefix) {
        return DEC_STREAM_ERROR;
    }
    if (!ipk_ram_map(&source, reg[STREAM], length, false)) {
        return DEC_BUS_ERROR;
    }
    if (!input) {
        input = g_byte_array_new();
    }
    g_byte_array_append(input, source.data + offset, length - offset);
    ipk_ram_unmap(&source);
    end = jpeg_scan_end(input);
    if (end == input->len && !(reg[JPEG_CONTROL] & JPEG_STREAM_ALL)) {
        s->jpeg_input = g_steal_pointer(&input);
        s->reg[STREAM] = reg[STREAM] + length;
        return DEC_BUFFER_EMPTY;
    }
    uint32_t result = jpeg_progressive_scan(reg, input->data, end, &consumed);
    if (result == DEC_READY) {
        s->reg[STREAM] = reg[STREAM] + offset + MAX(consumed, prefix) - prefix;
    }
    return result;
}

static uint32_t vdec_jpeg(IpkVdec *s, bool pipeline, bool *pp_ready)
{
    static const IpkYuvFormat formats[] = {
        [JPEG_400] = IPK_YUV400,
        [JPEG_420] = IPK_NV12,
        [JPEG_422] = IPK_NV16,
        [JPEG_444] = IPK_NV24,
        [JPEG_440] = IPK_YUV440SP,
        [JPEG_411] = IPK_YUV411SP,
    };
    const uint32_t *reg = s->latched;
    unsigned start = extract32(reg[JPEG_CONTROL], 26, 6);
    unsigned length = extract32(reg[STREAM_LENGTH], 0, 24);
    unsigned width = jpeg_width(reg), height = jpeg_height(reg);
    unsigned mode = extract32(reg[JPEG_CONTROL], 8, 3);
    bool grayscale = mode == JPEG_400;
    bool sampling_422 = mode == JPEG_422;
    bool extended = mode >= JPEG_444;
    bool output_disabled = reg[DEC_CONTROL] & DEC_OUTPUT_DISABLE;
    unsigned coded_width = width, coded_height = height;
    uint32_t address[3] = { reg[OUTPUT_Y], reg[OUTPUT_UV] };
    IpkRam stream = { 0 };
    IpkYuvFrame destination = { 0 };
    IpkYuvFrame decoded;
    g_autoptr(GByteArray) image = g_steal_pointer(&s->jpeg_input);
    g_autofree uint8_t *pixels = NULL;
    bool resumed = image != NULL;
    bool last_buffer = reg[JPEG_CONTROL] & JPEG_STREAM_ALL;
    unsigned consumed = 0;
    MemTxResult ret;

    if ((output_disabled && !pipeline) ||
        extract32(reg[JPEG_SLICE], 0, 8) || (start & 7) || start / 8 >= length ||
        (!grayscale && (mode < JPEG_420 || mode >= G_N_ELEMENTS(formats))) ||
        !width || !height || width > MAX_WIDTH || height > MAX_HEIGHT) {
        return DEC_STREAM_ERROR;
    }
    if ((grayscale || mode == JPEG_444 || mode == JPEG_440) &&
        (reg[JPEG_CONTROL] & JPEG_FILL_RIGHT)) {
        coded_width -= 8;
    }
    if ((grayscale || sampling_422 || mode == JPEG_444 || mode == JPEG_411) &&
        (reg[JPEG_FORMAT_EXT] & JPEG_FILL_DOWN)) {
        coded_height -= 8;
    }
    if (!resumed) {
        image = g_byte_array_new();
        if (!jpeg_header(image, reg, coded_width, coded_height, mode)) {
            return DEC_STREAM_ERROR;
        }
    }
    if (!ipk_ram_map(&stream, reg[STREAM], length, false)) {
        return DEC_BUS_ERROR;
    }
    unsigned offset = start / 8;
    if (resumed && image->data[image->len - 1] == 0xff &&
        stream.data[offset] == 0xd9) {
        consumed = offset + 1;
    } else {
        for (unsigned i = offset; i + 1 < length; i++) {
            if (stream.data[i] == 0xff && stream.data[i + 1] == 0xd9) {
                consumed = i + 2;
                break;
            }
        }
    }
    bool complete = consumed != 0;
    if (!complete) {
        consumed = length;
    }
    if ((!complete && last_buffer) ||
        consumed - offset > MAX_JPEG_BYTES - image->len) {
        ipk_ram_unmap(&stream);
        return DEC_STREAM_ERROR;
    }
    g_byte_array_append(image, stream.data + offset, consumed - offset);
    ipk_ram_unmap(&stream);
    if (!complete) {
        s->jpeg_input = g_steal_pointer(&image);
        s->reg[STREAM] = reg[STREAM] + consumed;
        return DEC_BUFFER_EMPTY;
    }
    size_t y_size = width * height;
    IpkYuvFormat format = formats[mode];
    ipk_yuv_init(&decoded, format, width, height);
    size_t uv_size = ipk_yuv_chroma_size(&decoded);

    if (!output_disabled) {
        if (!ipk_yuv_map(&destination, format, width, height, address, true)) {
            return DEC_BUS_ERROR;
        }
        ipk_yuv_unmap(&destination);
    }
    pixels = g_malloc(y_size + (grayscale ? y_size / 2 : uv_size));
    if (extended) {
        if (!ipk_jpeg_decode(image->data, image->len, width, height,
                             decoded.chroma_x_shift, decoded.chroma_y_shift, pixels)) {
            return DEC_STREAM_ERROR;
        }
    } else if (!ipk_vt_jpeg_decode(&s->jpeg, image->data, image->len, coded_width, height,
                                   coded_height, sampling_422, pixels)) {
        return DEC_STREAM_ERROR;
    } else if (coded_width != width) {
        /* Expand the luma rows in place, starting at the last row. */
        for (unsigned y = height; y-- > 0;) {
            uint8_t *row = pixels + y * width;

            memmove(row, pixels + y * coded_width, coded_width);
            memset(row + coded_width, row[coded_width - 1], width - coded_width);
        }
    }
    if (!output_disabled) {
        ret = dma_memory_write(&address_space_memory, address[0], pixels, y_size,
                               MEMTXATTRS_UNSPECIFIED);
        if (ret == MEMTX_OK && !grayscale) {
            ret = dma_memory_write(&address_space_memory, address[1],
                                   pixels + y_size, uv_size,
                                   MEMTXATTRS_UNSPECIFIED);
        }
        if (ret != MEMTX_OK) {
            return DEC_BUS_ERROR;
        }
    }
    if (pipeline) {
        decoded.plane[0].data = pixels;
        decoded.plane[1].data = pixels + y_size;
        *pp_ready = pp_render(s->pp_latched, &decoded);
    }
    s->reg[STREAM] = reg[STREAM] + consumed;
    return DEC_READY;
}

static uint32_t vdec_h264(IpkVdec *s, bool pipeline, bool *pp_ready)
{
    const uint32_t *reg = s->latched;
    unsigned length = extract32(reg[STREAM_LENGTH], 0, 24);
    unsigned width = extract32(reg[DEC_SIZE], 23, 9) * 16;
    unsigned height = extract32(reg[DEC_SIZE], 11, 8) * 16;
    unsigned luma_bytes = width * height;
    unsigned bytes = luma_bytes + luma_bytes / 2;
    bool output_disabled = reg[DEC_CONTROL] & DEC_OUTPUT_DISABLE;
    bool scaling = reg[JPEG_CONTROL] & H264_SCALING_MATRIX;
    uint8_t matrices[IPK_H264_MATRIX_BYTES];
    IpkH264Picture picture;
    IpkRam ram;
    g_autoptr(GByteArray) sample = g_byte_array_new();
    g_autofree uint8_t *pixels = NULL;

    if (!width || !height || width > MAX_WIDTH || height > MAX_HEIGHT ||
        !length || (output_disabled && !pipeline) ||
        (reg[DEC_CONFIG] & (H264_NATIVE_OUTPUT | H264_TILED_OUTPUT)) !=
            H264_NATIVE_OUTPUT ||
        (reg[STREAM_LENGTH] & H264_SEPARATE_CHROMA)) {
        return DEC_STREAM_ERROR;
    }
    if (scaling) {
        if (!ipk_ram_map(&ram, (hwaddr)reg[H264_AUX_BASE] + IPK_H264_MATRIX_OFFSET,
                         sizeof(matrices), false)) {
            return DEC_BUS_ERROR;
        }
        for (unsigned i = 0; i < sizeof(matrices); i++) {
            matrices[i] = ram.data[i ^ 3];
        }
        ipk_ram_unmap(&ram);
    }
    if (!ipk_ram_map(&ram, reg[STREAM], length, false)) {
        return DEC_BUS_ERROR;
    }
    bool valid = ipk_h264_picture(reg, ram.data, length, width, height,
                                   scaling ? matrices : NULL, sample, &picture);
    ipk_ram_unmap(&ram);
    if (!valid) {
        return DEC_STREAM_ERROR;
    }
    if (!output_disabled) {
        if (!ipk_ram_map(&ram, reg[OUTPUT_Y], bytes, true)) {
            return DEC_BUS_ERROR;
        }
        ipk_ram_unmap(&ram);
    }
    if (s->h264_context != reg[H264_AUX_BASE]) {
        g_clear_pointer(&s->h264, ipk_vt_decoder_destroy);
        s->h264_context = reg[H264_AUX_BASE];
    }
    s->reg[STREAM] = reg[STREAM] + picture.consumed;
    pixels = g_malloc(bytes);
    if (!ipk_vt_h264_decode(&s->h264, sample, &picture, width, height, pixels)) {
        g_clear_pointer(&s->h264, ipk_vt_decoder_destroy);
        return DEC_STREAM_ERROR;
    }
    if (!output_disabled &&
        dma_memory_write(&address_space_memory, reg[OUTPUT_Y], pixels, bytes,
                          MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
        return DEC_BUS_ERROR;
    }
    if (pipeline) {
        IpkYuvFrame decoded;
        ipk_yuv_init(&decoded, IPK_NV12, width, height);
        decoded.plane[0].data = pixels;
        decoded.plane[1].data = pixels + luma_bytes;
        *pp_ready = pp_render(s->pp_latched, &decoded);
    }
    return DEC_READY;
}
#endif

static void vdec_update_irq(IpkVdec *s)
{
    uint32_t mask = IRQ_PENDING | IRQ_DISABLE;

    qemu_set_irq(s->irq, (s->reg[DEC_INTERRUPT] & mask) == IRQ_PENDING ||
                 (s->reg[PP_INTERRUPT] & mask) == IRQ_PENDING);
}

static void vdec_finish_pp(IpkVdec *s, bool ready)
{
    s->reg[PP_INTERRUPT] = (s->reg[PP_INTERRUPT] & (IRQ_DISABLE | PP_PIPELINE)) |
        IRQ_PENDING | (ready ? DEC_READY : DEC_BUS_ERROR);
}

static void vdec_pp_job(void *opaque)
{
    IpkVdec *s = opaque;

    vdec_finish_pp(s, pp_render(s->pp_latched, NULL));
    vdec_update_irq(s);
}

static void vdec_job(void *opaque)
{
    IpkVdec *s = opaque;
    uint32_t result = DEC_STREAM_ERROR;
    bool pipeline = s->latched[PP_INTERRUPT] & s->reg[PP_INTERRUPT] & PP_PIPELINE;
    bool pp_ready = false;

#ifdef __APPLE__
    switch (extract32(s->latched[DEC_CONTROL], 28, 4)) {
    case JPEG:
        if (s->latched[DEC_CONTROL] & JPEG_PROGRESSIVE) {
            result = vdec_jpeg_progressive(s);
        } else {
            result = vdec_jpeg(s, pipeline, &pp_ready);
        }
        break;
    case H264:
        result = vdec_h264(s, pipeline, &pp_ready);
        break;
    }
#endif
    if (result == DEC_BUFFER_EMPTY) {
        result |= DEC_ENABLE;
    } else if (pipeline) {
        vdec_finish_pp(s, pp_ready);
    }
    s->reg[DEC_INTERRUPT] = (s->reg[DEC_INTERRUPT] & IRQ_DISABLE) |
        IRQ_PENDING | result;
    vdec_update_irq(s);
}

static uint64_t vdec_read(void *opaque, hwaddr offset, unsigned size)
{
    IpkVdec *s = opaque;
    unsigned word = offset / 4;

    switch (word) {
    case ID:
        return ASIC_ID;
    case SYNTH_CONFIG:
#ifdef __APPLE__
        return BIT(28) | (3u << 24) | JPEG_PROGRESSIVE_CAP | MAX_WIDTH;
#else
        return 0;
#endif
    case SYNTH_CONFIG_2:
#ifdef __APPLE__
        return JPEG_EXTENSIONS;
#else
        return 0;
#endif
    case FUSE_CONFIG:
#ifdef __APPLE__
        return BIT(31) | BIT(27) | JPEG_PROGRESSIVE_FUSE | BIT(15);
#else
        return 0;
#endif
    case PP_SYNTH_CONFIG:
        return PP_SCALE_CAPABILITY | BIT(16) | MAX_WIDTH;
    case PP_FUSE:
        return BIT(31) | BIT(15);
    default:
        return word < REG_COUNT ? s->reg[word] : 0;
    }
}

static void vdec_write(void *opaque, hwaddr offset, uint64_t value,
                       unsigned size)
{
    IpkVdec *s = opaque;
    unsigned word = offset / 4;

    if (word == ID || word == SYNTH_CONFIG || word == SYNTH_CONFIG_2 || word == FUSE_CONFIG ||
        word >= PP_FUSE) {
        return;
    }
    if (word == DEC_INTERRUPT) {
        if ((value & DEC_ABORT) || !(value & DEC_ENABLE)) {
            qemu_bh_cancel(s->job);
            g_clear_pointer(&s->jpeg_input, g_byte_array_unref);
            value &= ~(DEC_ABORT | DEC_ENABLE);
        } else if (!(s->reg[word] & DEC_ENABLE)) {
            memcpy(s->latched, s->reg, sizeof(s->latched));
            if (s->reg[PP_INTERRUPT] & PP_PIPELINE) {
                memcpy(s->pp_latched, s->reg + PP_INTERRUPT, sizeof(s->pp_latched));
            }
            qemu_bh_schedule(s->job);
        } else if (s->jpeg_input && (s->reg[word] & DEC_BUFFER_EMPTY) &&
                   !(value & DEC_BUFFER_EMPTY)) {
            uint32_t input = JPEG_STREAM_START | JPEG_STREAM_ALL;

            /* Buffer reload clears DEC_BUFFER_EMPTY while leaving DEC_ENABLE set. */
            s->latched[JPEG_CONTROL] = (s->latched[JPEG_CONTROL] & ~input) |
                (s->reg[JPEG_CONTROL] & input);
            s->latched[STREAM_LENGTH] = s->reg[STREAM_LENGTH];
            s->latched[STREAM] = s->reg[STREAM];
            qemu_bh_schedule(s->job);
        }
    } else if (word == PP_INTERRUPT) {
        if (!(value & PP_ENABLE) || (value & PP_PIPELINE)) {
            qemu_bh_cancel(s->pp_job);
        } else if (!(s->reg[word] & PP_ENABLE)) {
            memcpy(s->pp_latched, s->reg + PP_INTERRUPT, sizeof(s->pp_latched));
            qemu_bh_schedule(s->pp_job);
        }
    }
    s->reg[word] = value;
    vdec_update_irq(s);
}

static const MemoryRegionOps vdec_ops = {
    .read = vdec_read,
    .write = vdec_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void vdec_reset(DeviceState *dev)
{
    IpkVdec *s = IPK_VDEC(dev);

    qemu_bh_cancel(s->job);
    qemu_bh_cancel(s->pp_job);
    g_clear_pointer(&s->jpeg_input, g_byte_array_unref);
    memset(s->reg, 0, sizeof(s->reg));
#ifdef __APPLE__
    g_clear_pointer(&s->jpeg, ipk_vt_decoder_destroy);
    g_clear_pointer(&s->h264, ipk_vt_decoder_destroy);
    s->h264_context = 0;
#endif
    vdec_update_irq(s);
}

static void vdec_init(Object *obj)
{
    IpkVdec *s = IPK_VDEC(obj);

    s->job = qemu_bh_new(vdec_job, s);
    s->pp_job = qemu_bh_new(vdec_pp_job, s);
    memory_region_init_io(&s->io, obj, &vdec_ops, s, TYPE_IPK_VDEC, MMIO_SIZE);
    sysbus_init_mmio(SYS_BUS_DEVICE(obj), &s->io);
    sysbus_init_irq(SYS_BUS_DEVICE(obj), &s->irq);
}

static void vdec_finalize(Object *obj)
{
    IpkVdec *s = IPK_VDEC(obj);

    qemu_bh_delete(s->job);
    qemu_bh_delete(s->pp_job);
    g_clear_pointer(&s->jpeg_input, g_byte_array_unref);
#ifdef __APPLE__
    g_clear_pointer(&s->jpeg, ipk_vt_decoder_destroy);
    g_clear_pointer(&s->h264, ipk_vt_decoder_destroy);
#endif
}

static void vdec_class_init(ObjectClass *klass, void *data)
{
    device_class_set_legacy_reset(DEVICE_CLASS(klass), vdec_reset);
}

static const TypeInfo vdec_type = {
    .name = TYPE_IPK_VDEC,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkVdec),
    .instance_init = vdec_init,
    .instance_finalize = vdec_finalize,
    .class_init = vdec_class_init,
};

static void vdec_register(void)
{
    type_register_static(&vdec_type);
}

type_init(vdec_register)
