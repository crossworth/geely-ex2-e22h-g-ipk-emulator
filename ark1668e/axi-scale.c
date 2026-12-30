/*
 * ARK1668E AXI scaler and YUV writeback.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "exec/address-spaces.h"
#include "hw/irq.h"
#include "hw/sysbus.h"
#include "qemu/bitops.h"
#include "qemu/main-loop.h"
#include "qemu/module.h"
#include "system/dma.h"
#include "ipk-yuv.h"

#define TYPE_IPK_AXI_SCALE "ipk-axi-scale"
OBJECT_DECLARE_SIMPLE_TYPE(IpkAxiScale, IPK_AXI_SCALE)

enum {
    ENABLE = 0x00,
    START = 0x04,
    CONTROL = 0x08,
    SOURCE_ADDR = 0x0c,
    SOURCE_SIZE = 0x18,
    WINDOW_POINT = 0x1c,
    WINDOW_SIZE = 0x20,
    OUTPUT_SIZE = 0x24,
    H_SCALE = 0x30,
    V_SCALE = 0x34,
    CUT_RIGHT_BOTTOM = 0x38,
    ROTATE_Y_WIDTH = 0x4c,
    ROTATE_C_WIDTH = 0x50,
    INT_ENABLE = 0x60,
    INT_STATUS = 0x64,
    INT_CLEAR = 0x68,
    WRITE_Y_ROWS = 0x6c,
    ROTATE_CONTROL = 0x78,
    ROTATE_IMAGE_SIZE = 0x7c,
    DEST_ADDR_Y = 0x80,
    DEST_ADDR_C = 0x84,
    ROTATE_GEOMETRY = 0x88,
    INT_FRAME = 1,
    INT_WRITE_ERROR = 1 << 2,
    SOURCE_Y_UV = 1 << 2,
    SCALE_BYPASS = 1 << 5,
    DEST_420 = 1 << 15,
    DEST_PACKED = 1 << 28,
    DRIVER_VERTICAL_MARGIN = 100,
    MMIO_SIZE = 0x1000,
};

enum {
    TRANSPOSE = 1,
    REVERSE_X = 2,
    REVERSE_Y = 4,
};

typedef struct ScalePlane {
    hwaddr address;
    unsigned stride;
    unsigned row_bytes;
    unsigned rows;
} ScalePlane;

struct IpkAxiScale {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq;
    QEMUBH *job;
    bool busy;
    uint32_t regs[MMIO_SIZE / 4];
    uint32_t latched[(ROTATE_GEOMETRY + 4) / 4];
};

static bool scale_input_format(uint32_t ctl, IpkYuvFormat *format)
{
    static const IpkYuvFormat packed[] = {
        IPK_YUYV, IPK_YVYU, IPK_UYVY, IPK_VYUY,
    };

    switch (ctl & 3) {
    case 0:
        *format = ctl & SOURCE_Y_UV ? IPK_NV16 : IPK_YUV422P;
        return true;
    case 1:
        *format = ctl & SOURCE_Y_UV ? IPK_NV12 : IPK_YUV420P;
        return true;
    case 2:
        *format = packed[extract32(ctl, 6, 2)];
        return true;
    default:
        return false;
    }
}

static void scale_update_irq(IpkAxiScale *s)
{
    qemu_set_irq(s->irq, (s->regs[INT_ENABLE / 4] & INT_FRAME) &&
                 (s->regs[INT_STATUS / 4] & (INT_FRAME | INT_WRITE_ERROR)));
}

static bool scale_output_layout(const uint32_t *reg, unsigned width,
                                unsigned height, bool packed,
                                unsigned chroma_shift, unsigned *orientation,
                                ScalePlane plane[2])
{
    uint32_t geometry = reg[ROTATE_GEOMETRY / 4];
    unsigned direction = extract32(geometry, 24, 5);
    unsigned rotation = extract32(reg[ROTATE_CONTROL / 4], 12, 3);
    unsigned plane_count = packed ? 1 : 2;

    /* Decode the register combinations programmed by the ARK1668E BSP. */
    switch (rotation << 5 | direction) {
    case (0 << 5) | 0x00: /* 0 */
        *orientation = 0;
        break;
    case (4 << 5) | 0x15: /* 90 */
        *orientation = TRANSPOSE | REVERSE_Y;
        break;
    case (3 << 5) | 0x08: /* 180 */
        *orientation = REVERSE_X | REVERSE_Y;
        break;
    case (7 << 5) | 0x00: /* 270 */
        *orientation = TRANSPOSE | REVERSE_X;
        break;
    case (0 << 5) | 0x08: /* 0 with mirror */
        *orientation = REVERSE_Y;
        break;
    case (4 << 5) | 0x17: /* 90 with mirror */
        *orientation = TRANSPOSE | REVERSE_X | REVERSE_Y;
        break;
    case (3 << 5) | 0x00: /* 180 with mirror */
        *orientation = REVERSE_X;
        break;
    case (4 << 5) | 0x00: /* 270 with mirror */
        *orientation = TRANSPOSE;
        break;
    default:
        return false;
    }

    if (*orientation & TRANSPOSE) {
        unsigned swap = width;

        width = height;
        height = swap;
    }
    if ((width & 1) || (chroma_shift && (height & 1))) {
        return false;
    }

    for (unsigned i = 0; i < plane_count; i++) {
        unsigned bytes_per_pixel = packed ? 2 : 1;
        unsigned stride = width;
        unsigned rows = height >> (i ? chroma_shift : 0);
        int64_t offset = 0;
        int64_t base;
        IpkRam ram;

        /*
         * FADR points to the first destination burst, which can be at the
         * right edge or in the last row when writing in reverse order.
         */
        if (*orientation & TRANSPOSE) {
            uint32_t size = reg[(i ? ROTATE_C_WIDTH : ROTATE_Y_WIDTH) / 4];
            unsigned storage_rows = extract32(size, 12, 12);

            stride = extract32(size, 0, 12);
            /* The BSP can undersize the mirrored 270-degree NV12 layout. */
            if (storage_rows < rows) {
                return false;
            }
            if (direction == 0x15) {
                offset = (int64_t)stride - 16;
            } else if (direction == 0x17) {
                offset = (int64_t)stride * storage_rows - 16;
            }
        } else if (*orientation) {
            stride = extract32(geometry, 0, 12);
            if (direction == 0x08) {
                uint32_t image = reg[ROTATE_IMAGE_SIZE / 4];
                unsigned storage_rows = extract32(image, 12, 12)
                    >> (i ? chroma_shift : 0);

                if (storage_rows < rows) {
                    return false;
                }
                offset = (int64_t)(storage_rows - 1) * extract32(image, 0, 12);
            }
        }
        base = (int64_t)reg[(i ? DEST_ADDR_C : DEST_ADDR_Y) / 4] - offset;
        plane[i] = (ScalePlane) {
            .address = base,
            .stride = stride * bytes_per_pixel,
            .row_bytes = width * bytes_per_pixel,
            .rows = rows,
        };
        if (base <= 0 || base > UINT32_MAX || stride < width ||
            !ipk_ram_map(&ram, base, (rows - 1) * plane[i].stride +
                         plane[i].row_bytes, true)) {
            return false;
        }
        ipk_ram_unmap(&ram);
    }
    return true;
}

static bool scale_write_plane(const ScalePlane *plane, const uint8_t *data)
{
    bool contiguous = plane->stride == plane->row_bytes;
    unsigned writes = contiguous ? 1 : plane->rows;
    unsigned length = plane->row_bytes * (contiguous ? plane->rows : 1);

    for (unsigned row = 0; row < writes; row++) {
        if (dma_memory_write(&address_space_memory,
                             plane->address + row * plane->stride,
                             data + row * plane->row_bytes, length,
                             MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return false;
        }
    }
    return true;
}

static bool scale_frame(IpkAxiScale *s)
{
    const uint32_t *reg = s->latched;
    unsigned src_w = extract32(reg[SOURCE_SIZE / 4], 0, 12);
    unsigned src_h = extract32(reg[SOURCE_SIZE / 4], 12, 12);
    unsigned win_w = extract32(reg[WINDOW_SIZE / 4], 0, 12);
    unsigned win_h = extract32(reg[WINDOW_SIZE / 4], 12, 12);
    unsigned src_x = extract32(reg[WINDOW_POINT / 4], 0, 12);
    unsigned src_y = extract32(reg[WINDOW_POINT / 4], 12, 12);
    unsigned dst_w = extract32(reg[OUTPUT_SIZE / 4], 0, 12);
    unsigned dst_h = extract32(reg[OUTPUT_SIZE / 4], 12, 12);
    unsigned left_cut = reg[H_SCALE / 4] >> 18;
    unsigned top_cut = reg[V_SCALE / 4] >> 18;
    unsigned bottom_cut = extract32(reg[CUT_RIGHT_BOTTOM / 4], 0, 8);
    unsigned padding = DRIVER_VERTICAL_MARGIN + top_cut + bottom_cut;
    uint32_t rotate = reg[ROTATE_CONTROL / 4];
    bool packed = rotate & DEST_PACKED;
    unsigned chroma_shift = !packed && (rotate & DEST_420);
    ScalePlane output[2];
    unsigned orientation, out_w, out_h;
    int dx_x, dx_y, dy_x, dy_y;
    IpkYuvFormat in_format;
    IpkYuvFrame input = { 0 };
    g_autofree uint8_t *y_data = NULL;
    g_autofree uint8_t *uv_data = NULL;
    unsigned x_step, y_step, x_start, y_start, right, bottom;

    if (!(reg[ENABLE / 4] & 2) || src_h <= padding || win_h <= padding ||
        !dst_w || !dst_h || !win_w || src_x >= src_w ||
        !scale_input_format(reg[CONTROL / 4], &in_format) ||
        !scale_output_layout(reg, dst_w, dst_h, packed, chroma_shift,
                             &orientation, output)) {
        return false;
    }
    src_h -= padding;
    win_h -= padding;
    if (src_y >= src_h || !ipk_yuv_map(&input, in_format, src_w, src_h,
                                      reg + SOURCE_ADDR / 4, false)) {
        return false;
    }
    if (reg[CONTROL / 4] & SCALE_BYPASS) {
        x_step = y_step = IPK_SCALE_UNIT;
        left_cut = top_cut = 0;
    } else {
        x_step = extract32(reg[H_SCALE / 4], 0, 18);
        /* The BSP adds four lines to its programmed vertical filter ratio. */
        y_step = win_h * IPK_SCALE_UNIT / (dst_h + top_cut + bottom_cut);
    }
    right = src_x + MIN(win_w, src_w - src_x) - 1;
    bottom = src_y + MIN(win_h, src_h - src_y) - 1;
    x_start = src_x * IPK_SCALE_UNIT + left_cut * x_step;
    y_start = src_y * IPK_SCALE_UNIT + top_cut * y_step;

    /* Source origin and signed steps for a walk in destination raster order. */
    if (orientation & REVERSE_X) {
        x_start += (dst_w - 1) * x_step;
    }
    if (orientation & REVERSE_Y) {
        y_start += (dst_h - 1) * y_step;
    }
    dx_x = orientation & REVERSE_X ? -(int)x_step : (int)x_step;
    dy_y = orientation & REVERSE_Y ? -(int)y_step : (int)y_step;
    dx_y = dy_x = 0;
    out_w = dst_w;
    out_h = dst_h;
    if (orientation & TRANSPOSE) {
        dx_y = dy_y;
        dy_x = dx_x;
        dx_x = dy_y = 0;
        out_w = dst_h;
        out_h = dst_w;
    }

    /* Finish all source reads before writeback, including overlapping buffers. */
    y_data = g_malloc(output[0].row_bytes * output[0].rows);
    if (!packed) {
        uv_data = g_malloc(output[1].row_bytes * output[1].rows);
    }
    for (unsigned y = 0; y < out_h; y++) {
        unsigned fx = x_start + y * dy_x;
        unsigned fy = y_start + y * dy_y;
        for (unsigned x = 0; x < out_w; x += 2) {
            unsigned i = y * out_w + x;
            IpkYuv a = ipk_yuv_filter(&input, fx, fy, right, bottom);
            IpkYuv b = ipk_yuv_filter(&input, fx + dx_x, fy + dx_y,
                                      right, bottom);
            unsigned u = a.u + b.u;
            unsigned v = a.v + b.v;

            if (packed) {
                y_data[i * 2] = a.y;
                y_data[i * 2 + 1] = (u + 1) / 2;
                y_data[i * 2 + 2] = b.y;
                y_data[i * 2 + 3] = (v + 1) / 2;
            } else {
                y_data[i] = a.y;
                y_data[i + 1] = b.y;
                if (chroma_shift && !(y & 1)) {
                    IpkYuv c = ipk_yuv_filter(&input, fx + dy_x, fy + dy_y,
                                              right, bottom);
                    IpkYuv d = ipk_yuv_filter(&input, fx + dy_x + dx_x,
                                              fy + dy_y + dx_y, right, bottom);
                    unsigned chroma = (y / 2) * out_w + x;

                    uv_data[chroma] = (u + c.u + d.u + 2) / 4;
                    uv_data[chroma + 1] = (v + c.v + d.v + 2) / 4;
                } else if (!chroma_shift) {
                    uv_data[i] = (u + 1) / 2;
                    uv_data[i + 1] = (v + 1) / 2;
                }
            }
            fx += 2 * dx_x;
            fy += 2 * dx_y;
        }
    }
    ipk_yuv_unmap(&input);
    if (!scale_write_plane(&output[0], y_data) ||
        (!packed && !scale_write_plane(&output[1], uv_data))) {
        return false;
    }
    s->regs[WRITE_Y_ROWS / 4] = out_h;
    return true;
}

static void scale_job(void *opaque)
{
    IpkAxiScale *s = opaque;

    s->regs[INT_STATUS / 4] |= scale_frame(s) ? INT_FRAME : INT_WRITE_ERROR;
    s->busy = false;
    scale_update_irq(s);
}

static uint64_t scale_read(void *opaque, hwaddr offset, unsigned size)
{
    IpkAxiScale *s = opaque;

    return s->regs[offset / 4];
}

static void scale_write(void *opaque, hwaddr offset, uint64_t value,
                        unsigned size)
{
    IpkAxiScale *s = opaque;
    uint32_t old = s->regs[offset / 4];

    if (offset == INT_STATUS || offset == WRITE_Y_ROWS) {
        return;
    }
    s->regs[offset / 4] = value;
    switch (offset) {
    case ENABLE:
        if (!value && s->busy) {
            qemu_bh_cancel(s->job);
            s->busy = false;
        }
        break;
    case START:
        if ((value & 1) && !(old & 1) && !s->busy) {
            memcpy(s->latched, s->regs, sizeof(s->latched));
            s->busy = true;
            s->regs[WRITE_Y_ROWS / 4] = 0;
            qemu_bh_schedule(s->job);
        }
        break;
    case INT_CLEAR:
        s->regs[INT_STATUS / 4] &= ~value;
        scale_update_irq(s);
        break;
    case INT_ENABLE:
        scale_update_irq(s);
        break;
    }
}

static const MemoryRegionOps scale_ops = {
    .read = scale_read,
    .write = scale_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void scale_reset(DeviceState *dev)
{
    IpkAxiScale *s = IPK_AXI_SCALE(dev);

    qemu_bh_cancel(s->job);
    memset(s->regs, 0, sizeof(s->regs));
    s->busy = false;
    scale_update_irq(s);
}

static void scale_init(Object *obj)
{
    IpkAxiScale *s = IPK_AXI_SCALE(obj);

    s->job = qemu_bh_new(scale_job, s);
    memory_region_init_io(&s->io, obj, &scale_ops, s, TYPE_IPK_AXI_SCALE,
                          MMIO_SIZE);
    sysbus_init_mmio(SYS_BUS_DEVICE(obj), &s->io);
    sysbus_init_irq(SYS_BUS_DEVICE(obj), &s->irq);
}

static void scale_finalize(Object *obj)
{
    qemu_bh_delete(IPK_AXI_SCALE(obj)->job);
}

static void scale_class_init(ObjectClass *klass, void *data)
{
    device_class_set_legacy_reset(DEVICE_CLASS(klass), scale_reset);
}

static const TypeInfo scale_type = {
    .name = TYPE_IPK_AXI_SCALE,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkAxiScale),
    .instance_init = scale_init,
    .instance_finalize = scale_finalize,
    .class_init = scale_class_init,
};

static void scale_register(void)
{
    type_register_static(&scale_type);
}

type_init(scale_register)
