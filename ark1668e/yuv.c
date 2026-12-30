/* SPDX-License-Identifier: GPL-2.0-or-later */
#include "qemu/osdep.h"
#include "exec/address-spaces.h"
#include "ipk-yuv.h"

bool ipk_ram_map(IpkRam *map, hwaddr address, hwaddr length, bool write)
{
    MemoryRegionSection section;

    if (!address || !length) {
        return false;
    }
    section = memory_region_find(get_system_memory(), address, length);
    if (!section.mr) {
        return false;
    }
    if (!memory_region_is_ram(section.mr) || int128_get64(section.size) != length ||
        (write && section.readonly)) {
        memory_region_unref(section.mr);
        return false;
    }
    *map = (IpkRam) {
        .region = section.mr,
        .length = length,
        .data = memory_region_get_ram_ptr(section.mr) + section.offset_within_region,
    };
    return true;
}

void ipk_ram_unmap(IpkRam *map)
{
    if (map->region) {
        memory_region_unref(map->region);
        *map = (IpkRam) { 0 };
    }
}

void ipk_yuv_init(IpkYuvFrame *frame, IpkYuvFormat format,
                  unsigned width, unsigned height)
{
    static const uint8_t packed_offsets[][3] = {
        [IPK_YUYV - IPK_YUYV] = { 0, 1, 3 },
        [IPK_YVYU - IPK_YUYV] = { 0, 3, 1 },
        [IPK_UYVY - IPK_YUYV] = { 1, 0, 2 },
        [IPK_VYUY - IPK_YUYV] = { 1, 2, 0 },
    };
    *frame = (IpkYuvFrame) {
        .format = format,
        .width = width,
        .height = height,
        .luma_only = format == IPK_YUV400,
        .packed = format >= IPK_YUYV,
        .semiplanar = format >= IPK_NV16 && format <= IPK_NV24,
        .chroma_x_shift = format == IPK_YUV411SP ? 2 :
            format != IPK_YUV440SP && format != IPK_NV24,
        .chroma_y_shift = format == IPK_NV12 || format == IPK_YUV420P ||
            format == IPK_YUV440SP,
    };
    if (frame->packed) {
        const uint8_t *offset = packed_offsets[format - IPK_YUYV];
        frame->y_offset = offset[0];
        frame->u_offset = offset[1];
        frame->v_offset = offset[2];
    }
}

uint64_t ipk_yuv_chroma_size(const IpkYuvFrame *frame)
{
    return frame->luma_only ? 0 : (uint64_t)(frame->width >> frame->chroma_x_shift) *
           (frame->height >> frame->chroma_y_shift) * (frame->semiplanar ? 2 : 1);
}

bool ipk_yuv_map(IpkYuvFrame *frame, IpkYuvFormat format,
                 unsigned width, unsigned height, const uint32_t address[3],
                 bool write)
{
    uint64_t plane_size = (uint64_t)width * height;
    uint64_t chroma_size;

    ipk_yuv_init(frame, format, width, height);
    if (frame->luma_only) {
        return ipk_ram_map(&frame->plane[0], address[0], plane_size, write);
    }
    if (!width || !height || (width & ((1u << frame->chroma_x_shift) - 1)) ||
        (height & ((1u << frame->chroma_y_shift) - 1))) {
        return false;
    }
    if (frame->packed) {
        return ipk_ram_map(&frame->plane[0], address[0], 2 * plane_size, write);
    }
    chroma_size = ipk_yuv_chroma_size(frame);
    if (!ipk_ram_map(&frame->plane[0], address[0], plane_size, write) ||
        !ipk_ram_map(&frame->plane[1], address[1], chroma_size, write) ||
        (!frame->semiplanar &&
         !ipk_ram_map(&frame->plane[2], address[2], chroma_size, write))) {
        ipk_yuv_unmap(frame);
        return false;
    }
    return true;
}

void ipk_yuv_unmap(IpkYuvFrame *frame)
{
    for (unsigned i = 0; i < G_N_ELEMENTS(frame->plane); i++) {
        ipk_ram_unmap(&frame->plane[i]);
    }
}

IpkYuv ipk_yuv_read(const IpkYuvFrame *frame, unsigned x, unsigned y)
{
    unsigned offset = y * frame->width + x;
    const uint8_t *p0 = frame->plane[0].data;

    if (frame->luma_only) {
        return (IpkYuv) { p0[offset], 128, 128 };
    }
    if (frame->packed) {
        const uint8_t *pair = p0 + (offset & ~1u) * 2;

        return (IpkYuv) {
            pair[frame->y_offset + (offset & 1) * 2],
            pair[frame->u_offset],
            pair[frame->v_offset],
        };
    }
    unsigned chroma = (y >> frame->chroma_y_shift) *
                      (frame->width >> frame->chroma_x_shift) +
                      (x >> frame->chroma_x_shift);
    if (frame->semiplanar) {
        const uint8_t *uv = frame->plane[1].data + 2 * chroma;

        return (IpkYuv) { p0[offset], uv[0], uv[1] };
    }
    return (IpkYuv) {
        p0[offset],
        frame->plane[1].data[chroma],
        frame->plane[2].data[chroma],
    };
}

static unsigned ipk_lerp(unsigned a, unsigned b, unsigned frac)
{
    return (a * (IPK_SCALE_UNIT - frac) + b * frac + IPK_SCALE_UNIT / 2) >>
        IPK_SCALE_SHIFT;
}

static IpkYuv ipk_yuv_lerp(IpkYuv a, IpkYuv b, unsigned frac)
{
    return (IpkYuv) {
        ipk_lerp(a.y, b.y, frac),
        ipk_lerp(a.u, b.u, frac),
        ipk_lerp(a.v, b.v, frac),
    };
}

IpkYuv ipk_yuv_filter(const IpkYuvFrame *frame, unsigned x, unsigned y,
                      unsigned right, unsigned bottom)
{
    unsigned x0 = MIN(x >> IPK_SCALE_SHIFT, right);
    unsigned y0 = MIN(y >> IPK_SCALE_SHIFT, bottom);
    unsigned fx = x & (IPK_SCALE_UNIT - 1);
    unsigned fy = y & (IPK_SCALE_UNIT - 1);
    IpkYuv a = ipk_yuv_read(frame, x0, y0);

    if (fx && x0 < right) {
        a = ipk_yuv_lerp(a, ipk_yuv_read(frame, x0 + 1, y0), fx);
    }
    if (fy && y0 < bottom) {
        IpkYuv b = ipk_yuv_read(frame, x0, y0 + 1);

        if (fx && x0 < right) {
            b = ipk_yuv_lerp(b, ipk_yuv_read(frame, x0 + 1, y0 + 1), fx);
        }
        a = ipk_yuv_lerp(a, b, fy);
    }
    return a;
}
