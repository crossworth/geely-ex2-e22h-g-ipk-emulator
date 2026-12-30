#include <EGL/egl.h>
#include <GLES2/gl2.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>
#include "pcm.h"
#include "wire.h"

static struct channel *ipc;
static uint32_t *lcd_vram;
static unsigned char *frame;
static EGLDisplay display;
static EGLConfig config;
static EGLContext context;
static EGLSurface surface;
static uint32_t pixels[IPK_WIDTH * IPK_HEIGHT];
static unsigned width, height;

/* Both original DTBs use 1998 × 499 pixel clocks at 60 MHz. */
#define PANEL_PERIOD_NS UINT64_C(16616700)
static uint64_t swap_period = PANEL_PERIOD_NS;
static uint64_t next_present;

static void *load_symbol(void *handle, const char *name)
{
    void *function = dlsym(handle, name);
    if (!function) {
        fprintf(stderr, "Missing function %s: %s\n", name, dlerror());
        exit(1);
    }
    return function;
}

#define EGL_API(X) \
    X(eglGetProcAddress) \
    X(eglInitialize) \
    X(eglGetError) \
    X(eglQueryString) \
    X(eglChooseConfig) \
    X(eglGetConfigAttrib) \
    X(eglCreatePbufferSurface) \
    X(eglCreateContext) \
    X(eglMakeCurrent) \
    X(eglBindAPI) \
    X(eglSwapInterval) \
    X(eglSwapBuffers)

#define GLES_API(X) \
    X(glGetString) \
    X(glReadPixels) \
    X(glCreateShader) \
    X(glShaderSource) \
    X(glGetShaderInfoLog) \
    X(glCreateProgram) \
    X(glBindAttribLocation) \
    X(glGetProgramInfoLog) \
    X(glGetUniformLocation) \
    X(glGetAttribLocation) \
    X(glGenTextures) \
    X(glPixelStorei) \
    X(glTexImage2D) \
    X(glTexSubImage2D) \
    X(glUniform4fv) \
    X(glUniformMatrix4fv) \
    X(glVertexAttribPointer) \
    X(glEnableVertexAttribArray) \
    X(glDrawArrays)

static struct {
#define ENTRY(name) __typeof__(name) *name;
    EGL_API(ENTRY)
    GLES_API(ENTRY)
#define GL_COMMAND(operation, name, signature, guest, host) ENTRY(name)
#include "commands.inc"
#undef GL_COMMAND
#undef ENTRY
} api;

static void load_api(void *egl, void *gles)
{
#define LOAD_EGL(name) api.name = load_symbol(egl, #name);
#define LOAD_GLES(name) api.name = load_symbol(gles, #name);
    EGL_API(LOAD_EGL)
    GLES_API(LOAD_GLES)
#define GL_COMMAND(operation, name, signature, guest, host) LOAD_GLES(name)
#include "commands.inc"
#undef GL_COMMAND
#undef LOAD_GLES
#undef LOAD_EGL
}

static void report_egl(const char *action)
{
    fprintf(stderr, "IPK video host %s: EGL error 0x%x\n", action, api.eglGetError());
}

static void pace_swap(void)
{
    if (!swap_period)
        return;
    uint64_t now = clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW);
    if (now < next_present) {
        uint64_t delay = next_present - now;
        struct timespec wait = { .tv_sec = delay / 1000000000, .tv_nsec = delay % 1000000000 };
        while (nanosleep(&wait, &wait) < 0 && errno == EINTR) {}
    } else {
        next_present = now;
    }
    /* A late offscreen frame is deliverable immediately. */
    next_present += swap_period;
}

static void present(unsigned page)
{
    static uint32_t sequence;
    static double started;
    if (width != IPK_WIDTH || height != IPK_HEIGHT)
        return;
    if (!sequence)
        fprintf(stderr, "IPK native renderer: %s\n", api.glGetString(GL_RENDERER));
    api.glReadPixels(0, 0, IPK_WIDTH, IPK_HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    if (!lcd_vram) {
        pace_swap();
        atomic_store_explicit((_Atomic uint32_t *)frame, sequence + 1, memory_order_seq_cst);
    }
    uint32_t *target = lcd_vram ? lcd_vram + page * IPK_HEIGHT * IPK_WIDTH :
        (uint32_t *)(frame + IPK_PIXEL_OFFSET);
    uint32_t alpha = lcd_vram ? 0xff000000 : 0;
    for (unsigned y = 0; y < IPK_HEIGHT; y++) {
        const uint32_t *source = pixels + (IPK_HEIGHT - y - 1) * IPK_WIDTH;
        uint32_t *destination = target + y * IPK_WIDTH;
        for (unsigned x = 0; x < IPK_WIDTH; x++) {
            uint32_t rgba = source[x];
            destination[x] = alpha | ((rgba & 0xff) << 16) |
                (rgba & 0xff00) | ((rgba & 0xff0000) >> 16);
        }
    }
    sequence += 2;
    if (!lcd_vram) {
        atomic_store_explicit((_Atomic uint32_t *)frame, sequence, memory_order_release);
    }
    if (sequence % 120 == 2) {
        double now = (double)clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW) / 1e9;
        if (sequence > 2)
            fprintf(stderr, "IPK native renderer %.1f FPS\n", 60 / (now - started));
        started = now;
    }
}

static unsigned store_string(const char *text)
{
    if (!text)
        return 0;
    ipc->reply_size = strnlen(text, REPLY_SIZE - 1);
    memcpy(ipc->reply, text, ipc->reply_size);
    return 1;
}

static unsigned dispatch(const struct packet *header, const unsigned char *data)
{
    const uint32_t *a = header->a;
    switch ((enum command)header->op) {
        case egl_init: {
            const EGLint platform[] = {0x3203, 0x3489, EGL_NONE};
            EGLDisplay (*get_platform)(EGLenum, void *, const EGLint *) =
                (void *)api.eglGetProcAddress("eglGetPlatformDisplayEXT");
            if (!get_platform) {
                fputs("IPK video host could not load the ANGLE EGL platform extension\n", stderr);
                return EGL_FALSE;
            }
            display = get_platform(0x3202, EGL_DEFAULT_DISPLAY, platform);
            unsigned ok = api.eglInitialize(display, NULL, NULL);
            if (!ok) report_egl("initialization");
            return ok;
        }
        case egl_bind: return api.eglBindAPI(a[0]);
        case egl_choose: {
            EGLint got = 0;
            if (!api.eglChooseConfig(display, (const EGLint *)data, &config, 1, &got)) {
                report_egl("choose config");
                return 2;
            }
            if (!got) {
                fprintf(stderr, "No Pbuffer configuration for:");
                for (unsigned i = 0; i + 1 < header->size / 4; i += 2) {
                    const EGLint *terms = (const EGLint *)data;
                    fprintf(stderr, " 0x%x=%d", terms[i], terms[i + 1]);
                }
                fputc('\n', stderr);
            }
            return got;
        }
        case egl_attribute: {
            EGLint value;
            if (!api.eglGetConfigAttrib(display, config, a[0], &value))
                return 0;
            memcpy(ipc->reply, &value, sizeof(value));
            ipc->reply_size = sizeof(value);
            return 1;
        }
        case egl_surface: {
            width = a[0];
            height = a[1];
            const EGLint attributes[] = {EGL_WIDTH, width, EGL_HEIGHT, height, EGL_NONE};
            surface = api.eglCreatePbufferSurface(display, config, attributes);
            if (!surface) report_egl("surface creation");
            else fprintf(stderr, "IPK native EGL surface %u x %u\n", width, height);
            return surface != EGL_NO_SURFACE;
        }
        case egl_context: {
            const EGLint attributes[] = {EGL_CONTEXT_CLIENT_VERSION, a[0], EGL_NONE};
            context = api.eglCreateContext(display, config, EGL_NO_CONTEXT, attributes);
            if (!context) report_egl("context creation");
            return context != EGL_NO_CONTEXT;
        }
        case egl_current:
            return a[0] ? api.eglMakeCurrent(display, surface, surface, context) :
                api.eglMakeCurrent(display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
        case egl_string: return store_string(api.eglQueryString(display, a[0]));
        case egl_error: return api.eglGetError();
        case egl_interval: {
            EGLint interval = a[0];
            EGLBoolean result = api.eglSwapInterval(display, interval);
            if (result && lcd_vram) {
                EGLint min = 0, max = 1;
                api.eglGetConfigAttrib(display, config, EGL_MIN_SWAP_INTERVAL, &min);
                api.eglGetConfigAttrib(display, config, EGL_MAX_SWAP_INTERVAL, &max);
                uint32_t actual = interval < min ? min : interval > max ? max : interval;

                memcpy(ipc->reply, &actual, sizeof(actual));
                ipc->reply_size = sizeof(actual);
            } else if (result) {
                swap_period = interval > 0 ? (uint64_t)interval * PANEL_PERIOD_NS : 0;
                next_present = 0;
            }
            return result;
        }
        case swap:
            if (lcd_vram && a[0] >= IPK_LCD_PAGES) {
                return EGL_FALSE;
            }
            present(a[0]);
            return api.eglSwapBuffers(display, surface);
        case create_shader: return api.glCreateShader(a[0]);
        case shader_source: {
            const GLchar *text = (const GLchar *)data;
            GLint length = header->size;
            api.glShaderSource(a[0], 1, &text, &length);
            break;
        }
        case shader_log:
        case program_log: {
            GLsizei size = 0;
            if (header->op == shader_log)
                api.glGetShaderInfoLog(a[0], REPLY_SIZE, &size, (GLchar *)ipc->reply);
            else
                api.glGetProgramInfoLog(a[0], REPLY_SIZE, &size, (GLchar *)ipc->reply);
            ipc->reply_size = size;
            if (size) fprintf(stderr, "IPK shader/program: %s\n", ipc->reply);
            return 1;
        }
        case create_program: return api.glCreateProgram();
        case bind_attrib: api.glBindAttribLocation(a[0], a[1], (const GLchar *)data); break;
        case uniform_location: return api.glGetUniformLocation(a[0], (const GLchar *)data);
        case attrib_location: return api.glGetAttribLocation(a[0], (const GLchar *)data);
        case get_string: return store_string((const char *)api.glGetString(a[0]));
        case gen_textures:
            api.glGenTextures(a[0], (void *)ipc->reply);
            ipc->reply_size = a[0] * sizeof(GLuint);
            return 1;
        case pixel_store: api.glPixelStorei(a[0], a[1]); break;
        case tex_image:
            api.glTexImage2D(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], header->size ? data : NULL);
            break;
        case tex_sub_image:
            api.glTexSubImage2D(a[0], a[1], a[2], a[3], a[4], a[5], a[6], a[7], header->size ? data : NULL);
            break;
        case uniform_vec4: api.glUniform4fv(a[0], a[1], (const GLfloat *)data); break;
        case uniform_matrix: api.glUniformMatrix4fv(a[0], a[1], a[2], (const GLfloat *)data); break;
        case draw_arrays:
            for (unsigned i = 0; i < a[2]; ++i) {
                const struct vertex_array *info = (const struct vertex_array *)data;
                data += sizeof(*info);
                api.glEnableVertexAttribArray(info->index);
                api.glVertexAttribPointer(info->index, info->components, info->type, info->normalized, info->stride, data);
                data += align_packet(info->bytes);
            }
            api.glDrawArrays(a[0], 0, a[1]);
            break;
#define GL_COMMAND(operation, name, signature, guest, host) case operation: api.name host; break;
#include "commands.inc"
#undef GL_COMMAND
    }
    return 0;
}

int main(int argc, char **argv)
{
    bool native_lcd = argc == 4 && strcmp(argv[3], "--native-lcd") == 0;
    bool native_audio = native_lcd || (argc == 4 && strcmp(argv[3], "--native-audio") == 0);
    if (argc != 3 && !native_audio) {
        fputs("Usage: host QEMU-RAM UTM-Frameworks [--native-audio|--native-lcd]\n", stderr);
        return 2;
    }
    int fd = open(argv[1], O_RDWR | O_CLOEXEC);
    if (fd < 0) { perror("open QEMU RAM"); return 1; }
    unsigned char *memory = mmap(NULL, RAM_SIZE - RAM_VISIBLE, PROT_READ | PROT_WRITE, MAP_SHARED, fd, RAM_VISIBLE);
    if (native_lcd) {
        lcd_vram = mmap(NULL, IPK_LCD_VRAM_SIZE, PROT_READ | PROT_WRITE, MAP_SHARED, fd,
                       IPK_LCD_VRAM_OFFSET);
        if (lcd_vram == MAP_FAILED) { perror("map LCD framebuffer"); return 1; }
    }
    close(fd);
    if (memory == MAP_FAILED) { perror("mmap QEMU RAM"); return 1; }
    ipc = (struct channel *)memory;
    frame = memory + IPC_SIZE + IPK_MIB;
    if (!native_audio && !start_pcm_output((struct pcm_ring *)(memory + IPC_SIZE)))
        return 1;

    if (chdir(argv[2]) != 0) { perror("open UTM frameworks"); return 1; }
    void *g = dlopen("./GLESv2.framework/GLESv2", RTLD_NOW | RTLD_GLOBAL);
    void *e = dlopen("./EGL.framework/EGL", RTLD_NOW | RTLD_GLOBAL);
    if (!e || !g) { fprintf(stderr, "%s\n", dlerror()); return 1; }
    load_api(e, g);
    const struct timespec wait = { .tv_nsec = 100000 };
    for (;;) {
        if (atomic_load_explicit(&ipc->state, memory_order_acquire) != PENDING) {
            nanosleep(&wait, NULL);
            continue;
        }
        if (ipc->length > IPC_SIZE - sizeof(*ipc)) {
            fputs("IPK host invalid batch length\n", stderr);
            return 1;
        }
        for (unsigned offset = 0; offset < ipc->length;) {
            struct packet header;
            if (ipc->length - offset < sizeof(header)) {
                fputs("IPK host incomplete rendering command\n", stderr);
                return 1;
            }
            memcpy(&header, ipc->data + offset, sizeof(header));
            offset += sizeof(header);
            if (header.size > ipc->length - offset || align_packet(header.size) > ipc->length - offset) {
                fputs("IPK host incomplete rendering payload\n", stderr);
                return 1;
            }
            ipc->reply_size = 0;
            ipc->result = dispatch(&header, ipc->data + offset);
            offset += align_packet(header.size);
        }
        atomic_store_explicit(&ipc->state, DONE, memory_order_release);
    }
}
