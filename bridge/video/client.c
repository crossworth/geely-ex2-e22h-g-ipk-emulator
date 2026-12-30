#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

#include "wire.h"

#ifdef IPK_NATIVE_LCDC
#include <linux/fb.h>
#include <sys/ioctl.h>

static int lcd_fd = -1;
static struct fb_var_screeninfo lcd_mode;
static unsigned lcd_waits = 1;
static unsigned lcd_pending;

static int open_lcd(void)
{
    if (lcd_fd >= 0) {
        return 1;
    }
    int fd = open("/dev/fb0", O_RDWR | O_CLOEXEC);
    struct fb_fix_screeninfo fix;

    if (fd < 0) {
        perror("IPK LCD open");
        return 0;
    }
    if (ioctl(fd, FBIOGET_FSCREENINFO, &fix) != 0 ||
        ioctl(fd, FBIOGET_VSCREENINFO, &lcd_mode) != 0 ||
        fix.smem_start != IPK_LCD_VRAM_ADDR || fix.smem_len != IPK_LCD_VRAM_SIZE ||
        fix.line_length != IPK_WIDTH * sizeof(uint32_t) ||
        lcd_mode.xres != IPK_WIDTH || lcd_mode.yres != IPK_HEIGHT ||
        lcd_mode.bits_per_pixel != 32 || lcd_mode.yres_virtual < IPK_LCD_PAGES * IPK_HEIGHT) {
        fputs("IPK LCD framebuffer does not match the panel configuration\n", stderr);
        close(fd);
        return 0;
    }
    lcd_fd = fd;
    return 1;
}

static int lcd_wait_for_vsync(void)
{
    uint32_t crtc = 0;
    int result;

    do {
        result = ioctl(lcd_fd, FBIO_WAITFORVSYNC, &crtc);
    } while (result < 0 && errno == EINTR);
    if (result < 0) {
        perror("IPK LCD wait for vsync");
        return 0;
    }
    lcd_pending = 0;
    return 1;
}
#endif

static struct channel *bridge;
static unsigned used;
static unsigned unpack_alignment = 4;

static _Noreturn void fatal(const char *operation)
{
    fprintf(stderr, "IPK video: %s\n", operation);
    _exit(1);
}

static void connect_bridge(void)
{
    if (bridge)
        return;
    int fd = open("/dev/mem", O_RDWR | O_SYNC | O_CLOEXEC);
    if (fd < 0)
        fatal("open /dev/mem");
    void *mapping = mmap(NULL, IPC_SIZE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, IPK_IPC_ADDR);
    close(fd);
    if (mapping == MAP_FAILED)
        fatal("map renderer channel");
    bridge = mapping;
}

static uint32_t flush(void)
{
    const struct timespec wait = { .tv_nsec = 100000 };
    if (!used)
        return 0;
    bridge->length = used;
    atomic_store_explicit(&bridge->state, PENDING, memory_order_release);
    for (unsigned tries = 0; tries < 50000; tries++) {
        if (atomic_load_explicit(&bridge->state, memory_order_acquire) == DONE) {
            used = 0;
            return bridge->result;
        }
        nanosleep(&wait, NULL);
    }
    fatal("host renderer did not reply");
}

static void *packet(enum command op, const uint32_t args[10], unsigned length)
{
    connect_bridge();
    if (length > IPC_SIZE - sizeof(*bridge) - sizeof(struct packet) - 3)
        fatal("renderer command too large");
    unsigned total = sizeof(struct packet) + align_packet(length);
    if (used + total > IPC_SIZE - sizeof(*bridge))
        flush();
    struct packet header = { .op = op, .size = length };
    memcpy(header.a, args, sizeof(header.a));
    char *buffer = (char *)bridge->data + used;
    memcpy(buffer, &header, sizeof(header));
    used += total;
    return buffer + sizeof(header);
}

#define call(op, count, ...) packet(op, (uint32_t[10]){__VA_ARGS__}, count)

static void copy_text(char *target, GLsizei capacity, GLsizei *length)
{
    unsigned bytes = bridge->reply_size;
    if (capacity <= 0 || !target)
        bytes = 0;
    else {
        if (bytes >= (unsigned)capacity)
            bytes = capacity - 1;
        memcpy(target, bridge->reply, bytes);
        target[bytes] = '\0';
    }
    if (length)
        *length = bytes;
}

static const char *read_string(enum command cmd, uint32_t name)
{
    static struct {
        enum command cmd;
        uint32_t name;
        char text[REPLY_SIZE];
    } entries[12];
    static unsigned cached;
    for (unsigned i = 0; i < cached; i++)
        if (entries[i].cmd == cmd && entries[i].name == name)
            return entries[i].text;
    if (cached == sizeof(entries) / sizeof(entries[0]))
        return NULL;
    call(cmd, 0, name);
    if (!flush())
        return NULL;
    entries[cached].cmd = cmd;
    entries[cached].name = name;
    copy_text(entries[cached].text, REPLY_SIZE, NULL);
    return entries[cached++].text;
}

EGLDisplay eglGetDisplay(EGLNativeDisplayType native)
{
    (void)native;
    return (EGLDisplay)1;
}

EGLBoolean eglInitialize(EGLDisplay display, EGLint *major, EGLint *minor)
{
    (void)display;
    call(egl_init, 0, 0);
    if (!flush())
        return EGL_FALSE;
    if (major) *major = 1;
    if (minor) *minor = 4;
    return EGL_TRUE;
}

EGLBoolean eglBindAPI(EGLenum value)
{
    call(egl_bind, 0, value);
    return flush();
}

static EGLBoolean choose_config(const EGLint *attributes, EGLConfig *configs,
                                 EGLint capacity, EGLint *count)
{
    EGLint terms[65];
    unsigned length = 0;
    if (attributes) {
        while (length < 64 && attributes[length] != EGL_NONE) {
            terms[length] = attributes[length];
            terms[length + 1] = attributes[length + 1];
            if (terms[length] == EGL_SURFACE_TYPE && terms[length + 1] != EGL_DONT_CARE)
                terms[length + 1] = (terms[length + 1] & ~EGL_WINDOW_BIT) | EGL_PBUFFER_BIT;
            length += 2;
        }
        if (length == 64)
            return EGL_FALSE;
    }
    terms[length++] = EGL_NONE;
    memcpy(call(egl_choose, length * sizeof(EGLint), 0), terms, length * sizeof(EGLint));
    unsigned result = flush();
    if (result == 2)
        return EGL_FALSE;
    *count = (EGLint)result;
    if (result && configs && capacity > 0)
        configs[0] = (EGLConfig)1;
    return EGL_TRUE;
}

EGLBoolean eglChooseConfig(EGLDisplay display, const EGLint *attributes,
                           EGLConfig *configs, EGLint capacity, EGLint *count)
{
    (void)display;
    return choose_config(attributes, configs, capacity, count);
}

EGLBoolean eglGetConfigs(EGLDisplay display, EGLConfig *configs, EGLint capacity, EGLint *count)
{
    (void)display;
    return choose_config(NULL, configs, capacity, count);
}

EGLBoolean eglGetConfigAttrib(EGLDisplay display, EGLConfig config, EGLint attr, EGLint *value)
{
    (void)display;
    (void)config;
    call(egl_attribute, 0, attr);
    unsigned success = flush();
    if (success)
        memcpy(value, bridge->reply, sizeof(*value));
    if (attr == EGL_SURFACE_TYPE && success)
        *value |= EGL_WINDOW_BIT;
    return success;
}

EGLSurface eglCreateWindowSurface(EGLDisplay display, EGLConfig config,
                                  EGLNativeWindowType native, const EGLint *attrs)
{
    (void)display;
    (void)config;
    (void)attrs;
#ifdef IPK_NATIVE_LCDC
    if (!open_lcd()) {
        return EGL_NO_SURFACE;
    }
#endif
    call(egl_surface, 0, native->width, native->height);
    return flush() ? (EGLSurface)1 : EGL_NO_SURFACE;
}

EGLContext eglCreateContext(EGLDisplay display, EGLConfig config, EGLContext shared, const EGLint *attrs)
{
    (void)display;
    (void)config;
    (void)shared;
    unsigned version = 1;
    if (attrs)
        for (unsigned i = 0; i < 32 && attrs[i] != EGL_NONE; i += 2)
            if (attrs[i] == EGL_CONTEXT_CLIENT_VERSION)
                version = attrs[i + 1];
    call(egl_context, 0, version);
    return flush() ? (EGLContext)1 : EGL_NO_CONTEXT;
}

EGLBoolean eglMakeCurrent(EGLDisplay display, EGLSurface draw, EGLSurface read, EGLContext context)
{
    (void)display;
    (void)draw;
    (void)read;
    call(egl_current, 0, context != EGL_NO_CONTEXT);
    return flush();
}

EGLint eglGetError(void)
{
    call(egl_error, 0, 0);
    return flush();
}

const char *eglQueryString(EGLDisplay display, EGLint name)
{
    (void)display;
    return read_string(egl_string, name);
}

EGLBoolean eglSwapInterval(EGLDisplay display, EGLint interval)
{
    (void)display;
    call(egl_interval, 0, interval);
#ifdef IPK_NATIVE_LCDC
    if (!flush()) {
        return EGL_FALSE;
    }
    memcpy(&lcd_waits, bridge->reply, sizeof(lcd_waits));
    return EGL_TRUE;
#else
    return flush();
#endif
}

EGLBoolean eglSwapBuffers(EGLDisplay display, EGLSurface surface)
{
    (void)display;
    (void)surface;
#ifdef IPK_NATIVE_LCDC
    if (lcd_fd < 0 || (lcd_pending == IPK_LCD_PAGES - 1 && !lcd_wait_for_vsync())) {
        return EGL_FALSE;
    }
    unsigned page = (lcd_mode.yoffset / IPK_HEIGHT + 1) % IPK_LCD_PAGES;
    struct fb_var_screeninfo next = lcd_mode;

    call(swap, 0, page);
    if (!flush()) {
        return EGL_FALSE;
    }
    next.yoffset = page * IPK_HEIGHT;
    next.activate = FB_ACTIVATE_NOW;
    if (ioctl(lcd_fd, FBIOPAN_DISPLAY, &next) != 0) {
        perror("IPK LCD page flip");
        return EGL_FALSE;
    }
    lcd_mode = next;
    lcd_pending++;
    for (unsigned i = 0; i < lcd_waits; i++) {
        if (!lcd_wait_for_vsync()) {
            return EGL_FALSE;
        }
    }
    return EGL_TRUE;
#else
    call(swap, 0, 0);
    return flush();
#endif
}

GLuint glCreateShader(GLenum type)
{
    call(create_shader, 0, type);
    return flush();
}

void glShaderSource(GLuint shader, GLsizei count, const GLchar *const *strings, const GLint *lengths)
{
    size_t size = 0;
    for (GLsizei i = 0; i < count; i++)
        size += (!lengths || lengths[i] < 0) ? strlen(strings[i]) : (size_t)lengths[i];
    if (size >= IPC_SIZE)
        fatal("shader source too large");
    char *out = call(shader_source, size, shader);
    for (GLsizei i = 0; i < count; i++) {
        size_t bytes = (!lengths || lengths[i] < 0) ? strlen(strings[i]) : (size_t)lengths[i];
        memcpy(out, strings[i], bytes);
        out += bytes;
    }
}

GLuint glCreateProgram(void)
{
    call(create_program, 0, 0);
    return flush();
}

void glBindAttribLocation(GLuint program, GLuint index, const GLchar *name)
{
    unsigned bytes = strlen(name) + 1;
    memcpy(call(bind_attrib, bytes, program, index), name, bytes);
}

static GLint location(enum command op, GLuint program, const GLchar *name)
{
    unsigned bytes = strlen(name) + 1;
    memcpy(call(op, bytes, program), name, bytes);
    return (GLint)flush();
}

GLint glGetUniformLocation(GLuint program, const GLchar *name)
{
    return location(uniform_location, program, name);
}

GLint glGetAttribLocation(GLuint program, const GLchar *name)
{
    return location(attrib_location, program, name);
}

const GLubyte *glGetString(GLenum name)
{
    return (const GLubyte *)read_string(get_string, name);
}

static void get_log(enum command cmd, GLuint id, GLsizei capacity, GLsizei *length, GLchar *text)
{
    call(cmd, 0, id);
    flush();
    copy_text(text, capacity, length);
}

void glGetShaderInfoLog(GLuint shader, GLsizei capacity, GLsizei *length, GLchar *text)
{
    get_log(shader_log, shader, capacity, length, text);
}

void glGetProgramInfoLog(GLuint program, GLsizei capacity, GLsizei *length, GLchar *text)
{
    get_log(program_log, program, capacity, length, text);
}

void glGenTextures(GLsizei count, GLuint *texture)
{
    if (count < 0)
        return;
    while (count > 0) {
        const GLsizei capacity = REPLY_SIZE / sizeof(GLuint);
        GLsizei batch = count < capacity ? count : capacity;
        call(gen_textures, 0, batch);
        if (!flush())
            fatal("could not allocate guest textures");
        memcpy(texture, bridge->reply, batch * sizeof(GLuint));
        texture += batch;
        count -= batch;
    }
}

void glPixelStorei(GLenum name, GLint value)
{
    if (name == GL_UNPACK_ALIGNMENT && (value == 1 || value == 2 || value == 4 || value == 8))
        unpack_alignment = value;
    call(pixel_store, 0, name, value);
}

static unsigned tex_bytes(GLsizei width, GLsizei height, GLenum format, GLenum type)
{
    unsigned pixel;
    if (type == GL_UNSIGNED_SHORT_5_6_5 || type == GL_UNSIGNED_SHORT_4_4_4_4 || type == GL_UNSIGNED_SHORT_5_5_5_1)
        pixel = 2;
    else if (type != GL_UNSIGNED_BYTE)
        fatal("unsupported guest texture component type");
    else if (format == GL_RGB)
        pixel = 3;
    else if (format == GL_RGBA || format == 0x80E1)
        pixel = 4;
    else if (format == GL_LUMINANCE_ALPHA)
        pixel = 2;
    else if (format == GL_ALPHA || format == GL_LUMINANCE)
        pixel = 1;
    else
        fatal("unsupported guest texture format");
    if (width <= 0 || height <= 0)
        return 0;
    size_t row = (size_t)width * pixel;
    size_t stride = (row + unpack_alignment - 1) & ~(unpack_alignment - 1);
    size_t bytes = stride * (height - 1) + row;
    if (bytes >= IPC_SIZE)
        fatal("texture exceeds renderer channel");
    return bytes;
}

void glTexImage2D(GLenum target, GLint level, GLint internal, GLsizei width, GLsizei height, GLint border,
                  GLenum format, GLenum type, const void *pixels)
{
    unsigned bytes = pixels ? tex_bytes(width, height, format, type) : 0;
    void *out = call(tex_image, bytes, target, level, internal, width, height, border, format, type);
    if (bytes)
        memcpy(out, pixels, bytes);
}

void glTexSubImage2D(GLenum target, GLint level, GLint x, GLint y, GLsizei width, GLsizei height,
                     GLenum format, GLenum type, const void *pixels)
{
    unsigned bytes = pixels ? tex_bytes(width, height, format, type) : 0;
    void *out = call(tex_sub_image, bytes, target, level, x, y, width, height, format, type);
    if (bytes)
        memcpy(out, pixels, bytes);
}

void glUniform4fv(GLint where, GLsizei count, const GLfloat *value)
{
    if (count <= 0)
        return;
    size_t bytes = (size_t)count * 4 * sizeof(GLfloat);
    if (bytes >= IPC_SIZE) fatal("uniform exceeds renderer channel");
    memcpy(call(uniform_vec4, bytes, where, count), value, bytes);
}

void glUniformMatrix4fv(GLint where, GLsizei count, GLboolean flip, const GLfloat *value)
{
    if (count <= 0)
        return;
    size_t bytes = (size_t)count * 16 * sizeof(GLfloat);
    if (bytes >= IPC_SIZE) fatal("matrix exceeds renderer channel");
    memcpy(call(uniform_matrix, bytes, where, count, flip), value, bytes);
}

struct attribute {
    struct vertex_array info;
    const unsigned char *pointer;
    unsigned enabled;
};

static struct attribute arrays[16];

void glEnableVertexAttribArray(GLuint index)
{
    if (index < 16)
        arrays[index].enabled = 1;
}

void glVertexAttribPointer(GLuint index, GLint size, GLenum type, GLboolean norm, GLsizei stride, const void *pointer)
{
    if (index >= 16 || size < 1 || size > 4 || stride < 0)
        return;
    unsigned unit;
    switch (type) {
        case GL_FLOAT:
        case GL_FIXED: unit = 4; break;
        case GL_SHORT:
        case GL_UNSIGNED_SHORT: unit = 2; break;
        case GL_BYTE:
        case GL_UNSIGNED_BYTE: unit = 1; break;
        default: fatal("unsupported vertex component type");
    }
    unsigned element = size * unit;
    arrays[index].info = (struct vertex_array){index, size, type, norm, stride ? (unsigned)stride : element, element};
    arrays[index].pointer = pointer;
}

void glDrawArrays(GLenum mode, GLint first, GLsizei count)
{
    if (count <= 0 || first < 0)
        return;
    size_t bytes = 0;
    unsigned entries = 0;
    for (unsigned i = 0; i < 16; i++)
        if (arrays[i].enabled && arrays[i].pointer) {
            const struct vertex_array *info = &arrays[i].info;
            bytes += sizeof(*info) + align_packet((count - 1) * info->stride + info->bytes);
            entries++;
        }
    if (bytes >= IPC_SIZE)
        fatal("vertex data exceeds renderer channel");
    unsigned char *out = call(draw_arrays, bytes, mode, count, entries);
    for (unsigned i = 0; i < 16; i++)
        if (arrays[i].enabled && arrays[i].pointer) {
            struct vertex_array descriptor = arrays[i].info;
            unsigned part = (count - 1) * descriptor.stride + descriptor.bytes;
            const void *vertices = arrays[i].pointer + first * descriptor.stride;
            descriptor.bytes = part;
            memcpy(out, &descriptor, sizeof(descriptor));
            out += sizeof(descriptor);
            memcpy(out, vertices, part);
            out += align_packet(part);
        }
}

#define UNPACK(...) __VA_ARGS__
#define GL_COMMAND(operation, name, signature, guest, host) \
    void name signature \
    { \
        call(operation, 0, UNPACK guest); \
    }
#include "commands.inc"
#undef GL_COMMAND
#undef UNPACK
