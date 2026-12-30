#include <dlfcn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

#include <EGL/egl.h>
#include <GLES2/gl2.h>

#include "gbm.h"
#include "screen.h"

static int draw_enabled = 1;
static int live;
static int virgl;

static void register_llvm_symbols(void)
{
    void *llvm = dlopen("libLLVM-19.so", RTLD_NOW | RTLD_LOCAL);
    void *math = dlopen("libm.so.6", RTLD_NOW | RTLD_LOCAL);
    void *runtime = dlopen("libgcc_s.so.1", RTLD_NOW | RTLD_LOCAL);
    void (*add_symbol)(const char *, void *) = llvm ? dlsym(llvm, "LLVMAddSymbol") : NULL;
    void *rounding = math ? dlsym(math, "nearbyintf") : NULL;
    void *unwind = runtime ? dlsym(runtime, "__aeabi_unwind_cpp_pr1") : NULL;

    if (!add_symbol || !rounding || !unwind) {
        fputs("Could not register ARMv7 runtime symbols for Mesa LLVMpipe\n", stderr);
        _exit(EXIT_FAILURE);
    }
    // Mesa's JIT resolver misses these symbols in this loader environment.
    add_symbol("nearbyintf", rounding);
    add_symbol("__aeabi_unwind_cpp_pr1", unwind);
}

__attribute__((constructor)) static void configure_capture(void)
{
    draw_enabled = getenv("IPK_SKIP_STARTUP_DRAW") == NULL;
    live = getenv("IPK_LIVE") != NULL;
    virgl = getenv("IPK_VIRGL") != NULL;
    const char *renderer = getenv("GALLIUM_DRIVER");
    if (renderer && strcmp(renderer, "llvmpipe") == 0)
        register_llvm_symbols();
    if (live)
        open_live_screen(virgl);
}

void glDrawArrays(GLenum mode, GLint first, GLsizei count)
{
    static void (*draw)(GLenum, GLint, GLsizei);
    if (!draw_enabled)
        return;
    if (!draw)
        draw = dlsym(RTLD_NEXT, "glDrawArrays");
    draw(mode, first, count);
}

EGLBoolean eglChooseConfig(EGLDisplay display, const EGLint *attributes,
                           EGLConfig *configs, EGLint capacity, EGLint *count)
{
    EGLBoolean (*choose)(EGLDisplay, const EGLint *, EGLConfig *, EGLint, EGLint *) =
        dlsym(RTLD_NEXT, "eglChooseConfig");
    if (virgl || !attributes)
        return choose(display, attributes, configs, capacity, count);

    EGLint attributes_copy[65];
    int i = 0;
    for (; i < 64 && attributes[i] != EGL_NONE; i += 2) {
        attributes_copy[i] = attributes[i];
        attributes_copy[i + 1] = attributes[i + 1];
        if (attributes[i] == EGL_SURFACE_TYPE && (attributes[i + 1] & EGL_WINDOW_BIT))
            attributes_copy[i + 1] = (attributes[i + 1] & ~EGL_WINDOW_BIT) | EGL_PBUFFER_BIT;
    }
    if (i == 64)
        return EGL_FALSE;
    attributes_copy[i] = EGL_NONE;
    return choose(display, attributes_copy, configs, capacity, count);
}

EGLDisplay eglGetDisplay(EGLNativeDisplayType native)
{
    if (virgl)
        return get_virgl_display();
    EGLDisplay (*get_display)(EGLNativeDisplayType) = dlsym(RTLD_NEXT, "eglGetDisplay");
    return get_display(native);
}

EGLSurface eglCreateWindowSurface(EGLDisplay display, EGLConfig config,
                                  EGLNativeWindowType window, const EGLint *attributes)
{
    if (virgl)
        return create_virgl_surface(display, config, window, attributes);
    (void)attributes;
    const EGLint pbuffer[] = {EGL_WIDTH, window->width, EGL_HEIGHT, window->height, EGL_NONE};
    EGLSurface (*create)(EGLDisplay, EGLConfig, const EGLint *) =
        dlsym(RTLD_NEXT, "eglCreatePbufferSurface");
    EGLSurface surface = create(display, config, pbuffer);
    fprintf(stderr, "IPK EGL pbuffer %u x %u => %p\n", window->width, window->height, surface);
    return surface;
}

static int capture(EGLDisplay display, EGLSurface surface)
{
    EGLBoolean (*query)(EGLDisplay, EGLSurface, EGLint, EGLint *) =
        dlsym(RTLD_NEXT, "eglQuerySurface");
    void (*read_pixels)(GLint, GLint, GLsizei, GLsizei, GLenum, GLenum, void *) =
        dlsym(RTLD_NEXT, "glReadPixels");
    EGLint width, height;
    if (!query(display, surface, EGL_WIDTH, &width) ||
        !query(display, surface, EGL_HEIGHT, &height) || width <= 0 || height <= 0)
        return 0;
    size_t count = (size_t)width * height;
    uint8_t *pixels = calloc(count, 4);
    if (!pixels)
        return 0;
    read_pixels(0, 0, width, height, GL_RGBA, GL_UNSIGNED_BYTE, pixels);

    size_t different = 0;
    for (size_t i = 1; i < count; i++) {
        if (memcmp(pixels, pixels + i * 4, 3) != 0)
            different++;
    }
    if (!different) {
        free(pixels);
        return 0;
    }
    const char *temporary = "/run/frame.ppm.tmp";
    FILE *output = fopen(temporary, "wb");
    if (!output) {
        free(pixels);
        return 0;
    }
    fprintf(output, "P6\n%d %d\n255\n", width, height);
    for (int y = height - 1; y >= 0; y--) {
        uint8_t *row = pixels + (size_t)y * width * 4;
        for (int x = 0; x < width; x++)
            memmove(row + x * 3, row + x * 4, 3);
        fwrite(row, 3, width, output);
    }
    int failed = ferror(output);
    failed |= fclose(output) != 0;
    free(pixels);
    if (failed || rename(temporary, "/run/frame.ppm") != 0)
        return 0;
    fprintf(stderr, "IPK captured a %d x %d frame\n", width, height);
    return 1;
}

EGLBoolean eglSwapBuffers(EGLDisplay display, EGLSurface surface)
{
    static unsigned swaps;
    static int captured;
    static EGLBoolean (*swap)(EGLDisplay, EGLSurface);
    if (!swap)
        swap = dlsym(RTLD_NEXT, "eglSwapBuffers");
    if (live) {
        static int identified;
        if (!identified) {
            const GLubyte *(*get_string)(GLenum) = dlsym(RTLD_NEXT, "glGetString");
            const GLubyte *renderer = get_string(GL_RENDERER);
            fprintf(stderr, "IPK GL_RENDERER: %s\n", renderer ? (const char *)renderer : "unknown");
            identified = 1;
        }
        present_live_frame();
    } else if (!captured && swaps++ % 5 == 0 && access("/run/capture", F_OK) == 0) {
        if (draw_enabled)
            captured = capture(display, surface);
        // Start at a swap boundary so capture sees a complete frame.
        draw_enabled = 1;
    }
    EGLBoolean result = swap(display, surface);
    if (virgl && result)
        recycle_virgl_buffer();
    return result;
}
