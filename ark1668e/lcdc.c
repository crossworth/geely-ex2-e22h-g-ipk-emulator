/*
 * ARK1668E LCD controller and framebuffer scanout.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include <math.h>
#include <sys/mman.h>
#include "hw/clock.h"
#include "hw/irq.h"
#include "hw/qdev-clock.h"
#include "hw/qdev-properties.h"
#include "hw/sysbus.h"
#include "qapi/error.h"
#include "qemu/atomic.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/module.h"
#include "qemu/timer.h"
#include "ui/console.h"
#include "ui/surface.h"
#include "ipk-yuv.h"

#define TYPE_IPK_LCDC "ipk-lcdc"
OBJECT_DECLARE_SIMPLE_TYPE(IpkLcdc, IPK_LCDC)

enum {
    ENABLE = 0x000,
    CONTROL = 0x004,
    TIMING0 = 0x008,
    TIMING1 = 0x00c,
    TIMING2 = 0x010,
    BACK_COLOR = 0x01c,
    BLEND0 = 0x020,
    BLEND1 = 0x024,
    VIDEO1 = 0x100,
    VIDEO2 = 0x180,
    VIDEO_CTL = 0x04,
    VIDEO_ALPHA = 0x08,
    VIDEO_SOURCE = 0x0c,
    VIDEO_POSITION = 0x1c,
    VIDEO_ADDRESS = 0x20,
    VIDEO1_WINDOW_SIZE = 0x10,
    VIDEO1_SIZE = 0x14,
    VIDEO1_WINDOW_POINT = 0x18,
    VIDEO2_WINDOW_POINT = 0x10,
    VIDEO2_WINDOW_SIZE = 0x14,
    VIDEO2_SIZE = 0x18,
    VIDEO_CUT_HORIZONTAL = 0x38,
    VIDEO_CUT_VERTICAL = 0x3c,
    VIDEO1_HSCALE = 0x154,
    VIDEO1_VSCALE = 0x158,
    VIDEO_SCALE_BYPASS = 1 << 9,
    VIDEO_Y_UV = 1 << 21,
    VIDEO1_ENABLE = 5,
    VIDEO_LAYERS = 2,
    VIDEO1_MATRIX = 0x61c,
    OSD1 = 0x1e0,
    OSD_STRIDE = 0x50,
    OSD_CTL = 0x04,
    OSD_SOURCE = 0x0c,
    OSD_SIZE = 0x10,
    OSD_WINDOW = 0x14,
    OSD_POSITION = 0x18,
    OSD_ADDRESS = 0x1c,
    OSD_CUT_HORIZONTAL = 0x24,
    OSD_CUT_VERTICAL = 0x28,
    OSD1_MATRIX = 0x64c,
    MATRIX_STRIDE = 0x18,
    MATRIX_ENABLE = 1 << 24,
    INTERRUPT_CTL = 0x2d0,
    INTERRUPT_STATUS = 0x2d4,
    FRAME_INTERRUPT = 1,
    OSD_LAYERS = 3,
    PIXEL_RGB565 = 5,
    PIXEL_ARGB8888 = 6,
    PIXEL_RGB888 = 7,
    MMIO_SIZE = 0x1000,
    POSITION_BITS = 12,
    RGBA_BYTES = 4,
};

enum {
    MATRIX_COMPONENT_BITS = 12,
    MATRIX_FRACTION_BITS = 8,
    MATRIX_SCALE = 1 << MATRIX_FRACTION_BITS,
};

enum { PANEL_PINS = 2 };

typedef struct IpkColorMatrix {
    int coefficient[3][3];
    int bias[3];
} IpkColorMatrix;

struct IpkLcdc {
    SysBusDevice parent_obj;
    MemoryRegion io;
    QemuConsole *console;
    QEMUTimer *vblank;
    Clock *pixel_clock;
    qemu_irq irq;
    uint32_t regs[MMIO_SIZE / 4];
    uint32_t scanout[MMIO_SIZE / 4];
    int64_t phase_ns;
    uint64_t pixel_rate;
    uint64_t frame_remaining;
    bool scanout_dirty;
    bool force_scanout;
    char *backlight_file;
    const uint8_t *backlight;
    uint8_t last_backlight;
    unsigned panel_pins;
    char *panel_ready_file;
    uint8_t *panel_ready;
};

static void lcdc_update_display(void *opaque);

static bool lcdc_panel_ready(IpkLcdc *s)
{
    return s->panel_pins == MAKE_64BIT_MASK(0, PANEL_PINS);
}

static void lcdc_panel_pin(void *opaque, int pin, int level)
{
    IpkLcdc *s = opaque;
    bool was_ready = lcdc_panel_ready(s);

    s->panel_pins = deposit32(s->panel_pins, pin, 1, level != 0);
    if (s->panel_ready && was_ready != lcdc_panel_ready(s)) {
        qatomic_set(s->panel_ready, lcdc_panel_ready(s));
    }
}

static unsigned lcdc_width(const uint32_t *regs)
{
    return extract32(regs[TIMING1 / 4], 0, 13) + 1;
}

static unsigned lcdc_height(const uint32_t *regs)
{
    return extract32(regs[TIMING2 / 4], 10, 11) + 1;
}

static bool lcdc_enabled(IpkLcdc *s)
{
    return (s->regs[ENABLE / 4] & 1) && lcdc_width(s->regs) > 1 &&
           lcdc_height(s->regs) > 1;
}

static void lcdc_update_irq(IpkLcdc *s)
{
    qemu_set_irq(s->irq, !!(s->regs[INTERRUPT_STATUS / 4] &
                           s->regs[INTERRUPT_CTL / 4]));
}

static uint64_t lcdc_frame_units(IpkLcdc *s)
{
    uint32_t htiming = s->regs[TIMING0 / 4];
    uint32_t vtiming = s->regs[TIMING1 / 4];
    unsigned htotal = lcdc_width(s->regs) + extract32(htiming, 0, 10) +
        extract32(htiming, 10, 10) + extract32(htiming, 20, 10) + 3;
    unsigned vtotal = lcdc_height(s->regs) + extract32(vtiming, 19, 10) +
        extract32(vtiming, 13, 6) + extract32(s->regs[TIMING2 / 4], 0, 10) + 1;

    /* Count in billionths of a pixel to retain phase when the source changes. */
    return (uint64_t)htotal * vtotal * NANOSECONDS_PER_SECOND;
}

static void lcdc_schedule(IpkLcdc *s, int64_t now)
{
    s->phase_ns = now;
    if (s->pixel_rate && s->frame_remaining) {
        timer_mod_ns(s->vblank, now + DIV_ROUND_UP(s->frame_remaining,
                                                   s->pixel_rate));
    } else {
        timer_del(s->vblank);
    }
}

static void lcdc_advance(IpkLcdc *s, int64_t now)
{
    uint64_t elapsed, next;

    if (!s->pixel_rate || !s->frame_remaining) {
        return;
    }
    elapsed = now - s->phase_ns;
    if (elapsed < DIV_ROUND_UP(s->frame_remaining, s->pixel_rate)) {
        s->frame_remaining -= elapsed * s->pixel_rate;
        return;
    }
    next = lcdc_frame_units(s);
    if (elapsed <= (s->frame_remaining + next - 1) / s->pixel_rate) {
        /* Carry nanosecond rounding and any delay shorter than a frame. */
        next -= elapsed * s->pixel_rate - s->frame_remaining;
    }
    s->frame_remaining = next;

    memcpy(s->scanout, s->regs, sizeof(s->scanout));
    s->scanout_dirty = true;
    s->regs[INTERRUPT_STATUS / 4] |= FRAME_INTERRUPT;
    lcdc_update_irq(s);
    if (s->force_scanout || qemu_console_is_visible(s->console)) {
        lcdc_update_display(s);
    }
}

static void lcdc_vblank(void *opaque)
{
    IpkLcdc *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

    lcdc_advance(s, now);
    lcdc_schedule(s, now);
}

static void lcdc_clock_changed(void *opaque, ClockEvent event)
{
    IpkLcdc *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

    lcdc_advance(s, now);
    s->pixel_rate = clock_get_hz(s->pixel_clock);
    lcdc_schedule(s, now);
}

static uint32_t lcdc_pixel(const uint8_t *data, unsigned format)
{
    if (format == PIXEL_RGB565) {
        uint32_t packed = lduw_le_p(data);
        uint32_t r = (packed >> 11) * 255 / 31;
        uint32_t g = extract32(packed, 5, 6) * 255 / 63;
        uint32_t b = (packed & 31) * 255 / 31;

        return 0xff000000 | r << 16 | g << 8 | b;
    }
    if (format == PIXEL_RGB888) {
        return 0xff000000 | data[2] << 16 | data[1] << 8 | data[0];
    }
    return ldl_le_p(data);
}

static uint32_t lcdc_blend(uint32_t dst, uint32_t src, unsigned alpha)
{
    uint32_t pixel = 0;

    for (unsigned shift = 0; shift < 24; shift += 8) {
        unsigned color = extract32(src, shift, 8) * alpha +
            extract32(dst, shift, 8) * (255 - alpha);

        pixel |= ((color + 127) / 255) << shift;
    }
    return pixel;
}

static bool lcdc_opaque_row(const uint8_t *src, unsigned pixels)
{
    uint32_t bits = UINT32_MAX;

    for (unsigned x = 0; x < pixels; x++) {
        bits &= ldl_le_p(src + x * RGBA_BYTES);
    }
    return bits >> 24 == 255;
}

static int lcdc_position(uint32_t reg, unsigned shift)
{
    int magnitude = extract32(reg, shift, POSITION_BITS);

    return (reg & BIT(shift + POSITION_BITS)) ? -magnitude : magnitude;
}

static bool lcdc_color_matrix(IpkColorMatrix *matrix, const uint32_t *regs)
{
    if (!(regs[0] & MATRIX_ENABLE)) {
        return false;
    }
    /* Nine Q8 coefficients in row order, followed by three integer offsets. */
    for (unsigned row = 0; row < 3; row++) {
        for (unsigned col = 0; col < 3; col++) {
            unsigned field = row * 3 + col;

            matrix->coefficient[row][col] = sextract32(regs[field / 2],
                                                       field % 2 * MATRIX_COMPONENT_BITS,
                                                       MATRIX_COMPONENT_BITS);
        }
        unsigned field = 9 + row;

        matrix->bias[row] = sextract32(regs[field / 2],
                                      field % 2 * MATRIX_COMPONENT_BITS,
                                      MATRIX_COMPONENT_BITS) * MATRIX_SCALE;
    }
    return true;
}

static uint32_t lcdc_apply_matrix(const IpkColorMatrix *matrix, int c0,
                                  int c1, int c2)
{
    uint32_t rgb = 0;

    for (unsigned row = 0; row < 3; row++) {
        const int *coeff = matrix->coefficient[row];
        int value = coeff[0] * c0 + coeff[1] * c1 + coeff[2] * c2;

        value = (value + matrix->bias[row] + MATRIX_SCALE / 2) >> MATRIX_FRACTION_BITS;
        rgb = (rgb << 8) | CLAMP(value, 0, 255);
    }
    return rgb;
}

static void lcdc_draw_osd(const uint32_t *regs, unsigned layer,
                          DisplaySurface *surface)
{
    const uint32_t *osd = regs + (OSD1 + layer * OSD_STRIDE) / 4;
    int pos_x = lcdc_position(osd[OSD_POSITION / 4], 0);
    int pos_y = lcdc_position(osd[OSD_POSITION / 4], 13);
    unsigned src_x = extract32(osd[OSD_WINDOW / 4], 0, POSITION_BITS);
    unsigned src_y = extract32(osd[OSD_WINDOW / 4], POSITION_BITS, POSITION_BITS);
    unsigned src_w = extract32(osd[OSD_SOURCE / 4], 0, POSITION_BITS);
    unsigned src_h = extract32(osd[OSD_SOURCE / 4], POSITION_BITS, POSITION_BITS);
    uint32_t ctl = osd[OSD_CTL / 4];
    unsigned format = extract32(ctl, 12, 4);
    unsigned pixels = extract32(osd[OSD_SIZE / 4], 0, POSITION_BITS);
    unsigned lines = extract32(osd[OSD_SIZE / 4], POSITION_BITS, POSITION_BITS);
    uint32_t hcut = osd[OSD_CUT_HORIZONTAL / 4];
    uint32_t vcut = osd[OSD_CUT_VERTICAL / 4];
    unsigned left = extract32(hcut, 0, POSITION_BITS);
    unsigned right = extract32(hcut, POSITION_BITS, POSITION_BITS);
    unsigned top = extract32(vcut, 0, POSITION_BITS);
    unsigned bottom = extract32(vcut, POSITION_BITS, POSITION_BITS);
    unsigned global_alpha = extract32(ctl, 0, 8);
    bool pixel_alpha = format == PIXEL_ARGB8888 && (regs[BLEND1 / 4] & BIT(12 + layer * 2));
    unsigned bpp, stride;
    hwaddr addr, length;
    IpkRam memory = { 0 };
    const uint8_t *source;
    uint8_t *target;
    IpkColorMatrix matrix;
    bool matrix_enabled;

    if (left + right >= pixels || top + bottom >= lines || !osd[OSD_ADDRESS / 4]) {
        return;
    }
    /* The cut removes pixels from blending at their original coordinates. */
    pos_x += (int)left;
    pos_y += (int)top;
    src_x += left;
    src_y += top;
    pixels -= left + right;
    lines -= top + bottom;
    if (pos_x >= surface_width(surface) || pos_y >= surface_height(surface)) {
        return;
    }
    if (pos_x < 0) {
        unsigned cut = MIN(pixels, -pos_x);

        src_x += cut;
        pixels -= cut;
        pos_x = 0;
    }
    if (pos_y < 0) {
        unsigned cut = MIN(lines, -pos_y);

        src_y += cut;
        lines -= cut;
        pos_y = 0;
    }
    if (src_x >= src_w || src_y >= src_h) {
        return;
    }
    switch (format) {
    case PIXEL_RGB565:
        bpp = 2;
        break;
    case PIXEL_ARGB8888:
        bpp = 4;
        break;
    case PIXEL_RGB888:
        bpp = 3;
        break;
    default:
        return;
    }
    pixels = MIN(pixels, MIN(src_w - src_x, surface_width(surface) - pos_x));
    lines = MIN(lines, MIN(src_h - src_y, surface_height(surface) - pos_y));
    if (!pixels || !lines) {
        return;
    }

    stride = src_w * bpp;
    addr = (hwaddr)osd[OSD_ADDRESS / 4] + src_y * stride + src_x * bpp;
    length = (lines - 1) * stride + pixels * bpp;
    if (!ipk_ram_map(&memory, addr, length, false)) {
        return;
    }
    source = memory.data;
    target = surface_data(surface);
    target += pos_y * surface_stride(surface) + pos_x * RGBA_BYTES;
    matrix_enabled = lcdc_color_matrix(&matrix,
                                     regs + (OSD1_MATRIX + layer * MATRIX_STRIDE) / 4);
    for (unsigned y = 0; y < lines; y++) {
        uint32_t *row = (uint32_t *)(target + y * surface_stride(surface));
        const uint8_t *src = source + y * stride;

        if (!matrix_enabled && !HOST_BIG_ENDIAN && format == PIXEL_ARGB8888 &&
            global_alpha == 255 && (!pixel_alpha || lcdc_opaque_row(src, pixels))) {
            /* The display surface is xRGB and ignores the top byte. */
            memcpy(row, src, pixels * RGBA_BYTES);
            continue;
        }
        for (unsigned x = 0; x < pixels; x++) {
            uint32_t color = lcdc_pixel(src + x * bpp, format);
            unsigned alpha = pixel_alpha ? (color >> 24) * global_alpha / 255 : global_alpha;

            if (matrix_enabled) {
                color = lcdc_apply_matrix(&matrix, extract32(color, 16, 8),
                                           extract32(color, 8, 8), extract32(color, 0, 8));
            }
            if (alpha == 255) {
                row[x] = color & 0xffffff;
            } else if (alpha) {
                row[x] = lcdc_blend(row[x], color, alpha);
            }
        }
    }
    ipk_ram_unmap(&memory);
}

static uint32_t lcdc_yuv_pixel(IpkYuv color)
{
    int u = color.u - 128, v = color.v - 128;
    int r = color.y + ((359 * v + 128) >> 8);
    int g = color.y + ((-88 * u - 183 * v + 128) >> 8);
    int b = color.y + ((454 * u + 128) >> 8);

    return (uint32_t)CLAMP(r, 0, 255) << 16 |
           (uint32_t)CLAMP(g, 0, 255) << 8 | CLAMP(b, 0, 255);
}

static void lcdc_draw_video(const uint32_t *regs, unsigned layer,
                            DisplaySurface *surface)
{
    static const IpkYuvFormat packed_order[] = {
        IPK_VYUY, IPK_UYVY, IPK_YVYU, IPK_YUYV,
    };
    const uint32_t *video = regs + (layer ? VIDEO2 : VIDEO1) / 4;
    uint32_t ctl = video[VIDEO_CTL / 4];
    uint32_t win = video[(layer ? VIDEO2_WINDOW_POINT : VIDEO1_WINDOW_POINT) / 4];
    uint32_t win_size = video[(layer ? VIDEO2_WINDOW_SIZE : VIDEO1_WINDOW_SIZE) / 4];
    uint32_t output = video[(layer ? VIDEO2_SIZE : VIDEO1_SIZE) / 4];
    uint32_t source = video[VIDEO_SOURCE / 4];
    int pos_x = lcdc_position(video[VIDEO_POSITION / 4], 0);
    int pos_y = lcdc_position(video[VIDEO_POSITION / 4], 13);
    unsigned src_x = extract32(win, 0, POSITION_BITS);
    unsigned src_y = extract32(win, POSITION_BITS, POSITION_BITS);
    unsigned src_w = extract32(source, 0, POSITION_BITS);
    unsigned src_h = extract32(source, POSITION_BITS, POSITION_BITS);
    unsigned win_w = extract32(win_size, 0, POSITION_BITS);
    unsigned win_h = extract32(win_size, POSITION_BITS, POSITION_BITS);
    unsigned pixels = extract32(output, 0, POSITION_BITS);
    unsigned lines = extract32(output, POSITION_BITS, POSITION_BITS);
    uint32_t hcut = video[VIDEO_CUT_HORIZONTAL / 4];
    uint32_t vcut = video[VIDEO_CUT_VERTICAL / 4];
    unsigned left = MAX((unsigned)MAX(0, -pos_x), extract32(hcut, 0, POSITION_BITS));
    unsigned top = MAX((unsigned)MAX(0, -pos_y), extract32(vcut, 0, POSITION_BITS));
    unsigned right = extract32(hcut, POSITION_BITS, POSITION_BITS);
    unsigned bottom = extract32(vcut, POSITION_BITS, POSITION_BITS);
    unsigned x_step = IPK_SCALE_UNIT, y_step = IPK_SCALE_UNIT;
    unsigned alpha = (regs[BLEND1 / 4] & BIT(layer ? 9 : 11)) ?
        extract32(video[VIDEO_ALPHA / 4], 0, 8) : 255;
    unsigned x_cut = 0, y_cut = 0;
    IpkYuvFrame frame = { 0 };
    IpkYuvFormat format;
    IpkColorMatrix matrix;
    bool matrix_enabled;

    if (!alpha || pos_x >= surface_width(surface) || pos_y >= surface_height(surface) ||
        left + right >= pixels || top + bottom >= lines || src_x >= src_w || src_y >= src_h ||
        !win_w || !win_h) {
        return;
    }
    switch (ctl & 0xf) {
    case 0:
        format = (ctl & VIDEO_Y_UV) ? IPK_NV16 : IPK_YUV422P;
        break;
    case 1:
        format = (ctl & VIDEO_Y_UV) ? IPK_NV12 : IPK_YUV420P;
        break;
    case 2:
        format = packed_order[extract32(ctl, 17, 2)];
        break;
    default:
        return;
    }
    if (!layer && !(ctl & VIDEO_SCALE_BYPASS)) {
        uint32_t hscale = regs[VIDEO1_HSCALE / 4], vscale = regs[VIDEO1_VSCALE / 4];

        x_step = MAX(1, extract32(hscale, 0, 18));
        y_step = MAX(1, extract32(vscale, 0, 18));
        x_cut = hscale >> 18;
        y_cut = vscale >> 18;
    }
    win_w = MIN(win_w, src_w - src_x);
    win_h = MIN(win_h, src_h - src_y);
    pixels = MIN(pixels - right, surface_width(surface) - pos_x);
    lines = MIN(lines - bottom, surface_height(surface) - pos_y);
    if (left >= pixels || top >= lines) {
        return;
    }
    if (!ipk_yuv_map(&frame, format, src_w, src_h, video + VIDEO_ADDRESS / 4, false)) {
        return;
    }
    matrix_enabled = lcdc_color_matrix(&matrix,
                                     regs + (VIDEO1_MATRIX + layer * MATRIX_STRIDE) / 4);
    for (unsigned y = top; y < lines; y++) {
        uint32_t *dest = surface_data(surface) + (pos_y + (int)y) * surface_stride(surface);
        unsigned fy = src_y * IPK_SCALE_UNIT + (y + y_cut) * y_step;

        for (unsigned x = left; x < pixels; x++) {
            unsigned fx = src_x * IPK_SCALE_UNIT + (x + x_cut) * x_step;
            IpkYuv sample = ipk_yuv_filter(&frame, fx, fy,
                                            src_x + win_w - 1, src_y + win_h - 1);
            unsigned column = pos_x + (int)x;
            uint32_t pixel = matrix_enabled ?
                lcdc_apply_matrix(&matrix, sample.y, sample.u, sample.v) : lcdc_yuv_pixel(sample);

            dest[column] = alpha == 255 ? pixel : lcdc_blend(dest[column], pixel, alpha);
        }
    }
    ipk_yuv_unmap(&frame);
}

static void lcdc_update_display(void *opaque)
{
    IpkLcdc *s = opaque;
    DisplaySurface *surface = qemu_console_surface(s->console);
    unsigned width = surface_width(surface), height = surface_height(surface);
    bool enabled = lcdc_enabled(s) && (s->scanout[ENABLE / 4] & 1);
    uint32_t background = enabled ? s->scanout[BACK_COLOR / 4] & 0xffffff : 0;
    uint8_t light = s->backlight ? qatomic_read(s->backlight) : UINT8_MAX;

    if (!lcdc_panel_ready(s)) {
        light = 0;
    }
    if (!s->scanout_dirty && light == s->last_backlight) {
        return;
    }
    s->scanout_dirty = false;
    s->last_backlight = light;
    if (enabled) {
        width = lcdc_width(s->scanout);
        height = lcdc_height(s->scanout);
        qemu_console_resize(s->console, width, height);
        surface = qemu_console_surface(s->console);
    }
    if (!background || !light) {
        memset(surface_data(surface), 0, height * surface_stride(surface));
    } else {
        for (unsigned y = 0; y < height; y++) {
            uint32_t *row = surface_data(surface) + y * surface_stride(surface);

            for (unsigned x = 0; x < width; x++) {
                row[x] = background;
            }
        }
    }
    if (enabled && light) {
        for (unsigned priority = 0; priority < 8; priority++) {
            for (unsigned layer = 0; layer < VIDEO_LAYERS; layer++) {
                unsigned blend = layer ? BLEND1 : BLEND0;

                if ((s->scanout[CONTROL / 4] & BIT(VIDEO1_ENABLE + layer)) &&
                    extract32(s->scanout[blend / 4], 0, 3) == priority) {
                    lcdc_draw_video(s->scanout, layer, surface);
                }
            }
            for (unsigned layer = 0; layer < OSD_LAYERS; layer++) {
                if ((s->scanout[CONTROL / 4] & BIT(VIDEO1_ENABLE + VIDEO_LAYERS + layer)) &&
                    extract32(s->scanout[BLEND0 / 4], 8 + layer * 8, 3) == priority) {
                    lcdc_draw_osd(s->scanout, layer, surface);
                }
            }
        }
    }
    if (light && light != UINT8_MAX) {
        /* PWM controls linear light. Approximate the display transfer curve in RGB. */
        unsigned gain = lround(256 * pow(light / (double)UINT8_MAX, 1.0 / 2.2));
        uint32_t rb = 0x00ff00ff, g = 0x0000ff00;

        for (unsigned y = 0; y < height; y++) {
            uint32_t *row = surface_data(surface) + y * surface_stride(surface);

            for (unsigned x = 0; x < width; x++) {
                uint32_t pixel = row[x];

                row[x] = (((pixel & rb) * gain >> 8) & rb) |
                         (((pixel & g) * gain >> 8) & g);
            }
        }
    }
    dpy_gfx_update(s->console, 0, 0, width, height);
}

static uint64_t lcdc_read(void *opaque, hwaddr offset, unsigned size)
{
    IpkLcdc *s = opaque;

    return s->regs[offset / 4];
}

static void lcdc_write(void *opaque, hwaddr offset, uint64_t value,
                       unsigned size)
{
    IpkLcdc *s = opaque;

    s->regs[offset / 4] = value;
    switch (offset) {
    case ENABLE:
    case TIMING0:
    case TIMING1:
    case TIMING2:
        if (!lcdc_enabled(s)) {
            timer_del(s->vblank);
            s->frame_remaining = 0;
            s->scanout[ENABLE / 4] = 0;
            s->scanout_dirty = true;
        } else if (!s->frame_remaining) {
            s->frame_remaining = lcdc_frame_units(s);
            lcdc_schedule(s, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL));
        }
        break;
    case INTERRUPT_STATUS:
    case INTERRUPT_CTL:
        lcdc_update_irq(s);
        break;
    }
}

static const MemoryRegionOps lcdc_ops = {
    .read = lcdc_read,
    .write = lcdc_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static const GraphicHwOps lcdc_graphics = {
    .gfx_update = lcdc_update_display,
};

static void lcdc_reset(DeviceState *dev)
{
    IpkLcdc *s = IPK_LCDC(dev);

    timer_del(s->vblank);
    s->frame_remaining = 0;
    memset(s->regs, 0, sizeof(s->regs));
    memset(s->scanout, 0, sizeof(s->scanout));
    s->scanout_dirty = true;
    lcdc_update_irq(s);
}

static void *lcdc_map_state(const char *path, int protection, Error **errp)
{
    struct stat info;
    void *mapping;
    int fd = qemu_open_old(path, protection & PROT_WRITE ? O_RDWR : O_RDONLY);
    int saved_errno;

    if (fd < 0) {
        error_setg_errno(errp, errno, "Could not open display state file '%s'", path);
        return NULL;
    }
    if (fstat(fd, &info) < 0 || info.st_size != 1) {
        error_setg(errp, "Display state file '%s' must contain one byte", path);
        close(fd);
        return NULL;
    }
    mapping = mmap(NULL, 1, protection, MAP_SHARED, fd, 0);
    saved_errno = errno;
    close(fd);
    if (mapping == MAP_FAILED) {
        error_setg_errno(errp, saved_errno, "Could not map display state file '%s'", path);
        return NULL;
    }
    return mapping;
}

static void lcdc_realize(DeviceState *dev, Error **errp)
{
    IpkLcdc *s = IPK_LCDC(dev);
    SysBusDevice *bus = SYS_BUS_DEVICE(dev);

    if (s->backlight_file) {
        s->backlight = lcdc_map_state(s->backlight_file, PROT_READ, errp);
        if (!s->backlight) {
            return;
        }
    }
    if (s->panel_ready_file) {
        s->panel_ready = lcdc_map_state(s->panel_ready_file, PROT_READ | PROT_WRITE, errp);
        if (!s->panel_ready) {
            if (s->backlight) {
                munmap((void *)s->backlight, 1);
                s->backlight = NULL;
            }
            return;
        }
        qatomic_set(s->panel_ready, lcdc_panel_ready(s));
    }
    memory_region_init_io(&s->io, OBJECT(s), &lcdc_ops, s, TYPE_IPK_LCDC, MMIO_SIZE);
    sysbus_init_mmio(bus, &s->io);
    sysbus_init_irq(bus, &s->irq);
    qdev_init_gpio_in_named(dev, lcdc_panel_pin, "panel", PANEL_PINS);
    s->console = graphic_console_init(dev, 0, &lcdc_graphics, s);
}

static void lcdc_unrealize(DeviceState *dev)
{
    IpkLcdc *s = IPK_LCDC(dev);

    timer_del(s->vblank);
    graphic_console_close(s->console);
    if (s->backlight) {
        munmap((void *)s->backlight, 1);
    }
    if (s->panel_ready) {
        munmap(s->panel_ready, 1);
    }
}

static void lcdc_init(Object *obj)
{
    IpkLcdc *s = IPK_LCDC(obj);

    s->vblank = timer_new_ns(QEMU_CLOCK_VIRTUAL, lcdc_vblank, s);
    s->pixel_clock = qdev_init_clock_in(DEVICE(obj), "pixel", lcdc_clock_changed,
                                       s, ClockUpdate);
}

static void lcdc_finalize(Object *obj)
{
    timer_free(IPK_LCDC(obj)->vblank);
}

static const Property lcdc_properties[] = {
    DEFINE_PROP_BOOL("force-scanout", IpkLcdc, force_scanout, false),
    DEFINE_PROP_STRING("backlight-file", IpkLcdc, backlight_file),
    DEFINE_PROP_STRING("panel-ready-file", IpkLcdc, panel_ready_file),
};

static void lcdc_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = lcdc_realize;
    dc->unrealize = lcdc_unrealize;
    device_class_set_legacy_reset(dc, lcdc_reset);
    device_class_set_props(dc, lcdc_properties);
}

static const TypeInfo lcdc_info = {
    .name = TYPE_IPK_LCDC,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkLcdc),
    .instance_init = lcdc_init,
    .instance_finalize = lcdc_finalize,
    .class_init = lcdc_class_init,
};

static void lcdc_register(void)
{
    type_register_static(&lcdc_info);
}

type_init(lcdc_register)
