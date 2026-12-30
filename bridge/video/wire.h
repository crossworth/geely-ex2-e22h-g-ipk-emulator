#ifndef IPK_VIDEO_WIRE_H
#define IPK_VIDEO_WIRE_H
#include <stdint.h>
#include <stdatomic.h>

#include "screen.h"

enum {
    RAM_SIZE = IPK_NATIVE_RAM_MIB * IPK_MIB,
    RAM_VISIBLE = IPK_NATIVE_VISIBLE_MIB * IPK_MIB,
    IPK_IPC_ADDR = IPK_VIRT_RAM_BASE + RAM_VISIBLE,
    IPK_LCD_VRAM_OFFSET = 496 * IPK_MIB,
    IPK_LCD_VRAM_SIZE = 16 * IPK_MIB,
    IPK_LCD_VRAM_ADDR = IPK_VIRT_RAM_BASE + IPK_LCD_VRAM_OFFSET,
    IPK_LCD_PAGES = 3,
    IPK_PCM_OFFSET = RAM_SIZE - (IPK_SCREEN_MIB + 1) * IPK_MIB,
    IPC_SIZE = IPK_PCM_OFFSET - RAM_VISIBLE,
    REPLY_SIZE = 4096,
    PENDING = 1,
    DONE = 2,
};

struct channel {
    _Atomic uint32_t state;
    uint32_t length;
    uint32_t result;
    uint32_t reply_size;
    unsigned char reply[REPLY_SIZE];
    unsigned char data[];
};

struct packet {
    uint32_t op;
    uint32_t size;
    uint32_t a[10];
};

enum command {
    egl_init, egl_bind, egl_choose, egl_attribute, egl_surface, egl_context, egl_current,
    egl_string, egl_error, egl_interval, swap,
    create_shader, shader_source, compile_shader, shader_log,
    create_program, attach_shader, bind_attrib, link_program, program_log, use_program,
    uniform_location, attrib_location, get_string,
    active_texture, bind_texture, gen_textures, tex_parameter, pixel_store,
    tex_image, tex_sub_image, uniform_int, uniform_vec4, uniform_matrix,
    blend, separate_blend, clear, clear_color, disable, enable, line_width, scissor,
    viewport, draw_arrays,
};

struct vertex_array {
    uint32_t index, components, type, normalized, stride, bytes;
};

static inline unsigned align_packet(unsigned value)
{
    return (value + 3u) & ~3u;
}

static inline uint32_t float_arg(float value)
{
    union { float f; uint32_t u; } bits = { .f = value };
    return bits.u;
}

static inline float arg_float(uint32_t value)
{
    union { float f; uint32_t u; } bits = { .u = value };
    return bits.f;
}
#endif
