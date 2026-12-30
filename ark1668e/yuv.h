/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_YUV_H
#define HW_ARM_IPK_YUV_H

#include "exec/memory.h"

typedef struct IpkRam {
    MemoryRegion *region;
    hwaddr length;
    uint8_t *data;
} IpkRam;

typedef enum IpkYuvFormat {
    IPK_YUV422P,
    IPK_YUV420P,
    IPK_YUV400,
    IPK_NV16,
    IPK_NV12,
    IPK_YUV411SP,
    IPK_YUV440SP,
    IPK_NV24,
    IPK_YUYV,
    IPK_YVYU,
    IPK_UYVY,
    IPK_VYUY,
} IpkYuvFormat;

typedef struct IpkYuvFrame {
    IpkRam plane[3];
    IpkYuvFormat format;
    unsigned width, height;
    unsigned y_offset, u_offset, v_offset;
    unsigned chroma_x_shift, chroma_y_shift;
    bool packed, semiplanar, luma_only;
} IpkYuvFrame;

typedef struct IpkYuv {
    uint8_t y, u, v;
} IpkYuv;

enum {
    IPK_SCALE_SHIFT = 10,
    IPK_SCALE_UNIT = 1 << IPK_SCALE_SHIFT,
};

bool ipk_ram_map(IpkRam *map, hwaddr address, hwaddr length, bool write);
void ipk_ram_unmap(IpkRam *map);

void ipk_yuv_init(IpkYuvFrame *frame, IpkYuvFormat format,
                  unsigned width, unsigned height);
uint64_t ipk_yuv_chroma_size(const IpkYuvFrame *frame);
bool ipk_yuv_map(IpkYuvFrame *frame, IpkYuvFormat format,
                 unsigned width, unsigned height, const uint32_t address[3],
                 bool write);
void ipk_yuv_unmap(IpkYuvFrame *frame);
IpkYuv ipk_yuv_read(const IpkYuvFrame *frame, unsigned x, unsigned y);
IpkYuv ipk_yuv_filter(const IpkYuvFrame *frame, unsigned x, unsigned y,
                      unsigned right, unsigned bottom);

#endif
