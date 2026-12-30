#include <dlfcn.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <unistd.h>

#include "gbm.h"

enum { GBM_BO_USE_SCANOUT = 1 << 0, GBM_BO_USE_RENDERING = 1 << 2 };

static void *library;
static struct gbm_device *device;
static struct gbm_surface *window;
static struct gbm_bo *(*lock_front_buffer)(struct gbm_surface *);
static void (*release_buffer)(struct gbm_surface *, struct gbm_bo *);

EGLDisplay get_virgl_display(void)
{
    EGLDisplay (*get_display)(EGLNativeDisplayType) = dlsym(RTLD_NEXT, "eglGetDisplay");
    if (device)
        return get_display(device);
    library = dlopen("libgbm.so.1", RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "Load GBM: %s\n", dlerror());
        return EGL_NO_DISPLAY;
    }
    int fd = open("/dev/dri/card0", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("Open VirtIO DRM");
        return EGL_NO_DISPLAY;
    }
    struct gbm_device *(*create_device)(int) = dlsym(library, "gbm_create_device");
    device = create_device(fd);
    if (!device) {
        fputs("Could not create the VirtIO GBM device\n", stderr);
        close(fd);
        return EGL_NO_DISPLAY;
    }
    lock_front_buffer = dlsym(library, "gbm_surface_lock_front_buffer");
    release_buffer = dlsym(library, "gbm_surface_release_buffer");
    return get_display(device);
}

EGLSurface create_virgl_surface(EGLDisplay display, EGLConfig config,
                                EGLNativeWindowType native, const EGLint *attributes)
{
    struct gbm_surface *(*create)(struct gbm_device *, uint32_t, uint32_t, uint32_t, uint32_t) =
        dlsym(library, "gbm_surface_create");
    EGLBoolean (*get_config)(EGLDisplay, EGLConfig, EGLint, EGLint *) =
        dlsym(RTLD_NEXT, "eglGetConfigAttrib");
    EGLSurface (*create_surface)(EGLDisplay, EGLConfig, EGLNativeWindowType, const EGLint *) =
        dlsym(RTLD_NEXT, "eglCreateWindowSurface");
    EGLint format;
    if (!get_config(display, config, EGL_NATIVE_VISUAL_ID, &format))
        return EGL_NO_SURFACE;
    window = create(device, native->width, native->height, format,
                    GBM_BO_USE_SCANOUT | GBM_BO_USE_RENDERING);
    if (!window) {
        fputs("Could not create the VirtIO GBM surface\n", stderr);
        return EGL_NO_SURFACE;
    }
    return create_surface(display, config, (EGLNativeWindowType)window, attributes);
}

void recycle_virgl_buffer(void)
{
    struct gbm_bo *buffer = lock_front_buffer(window);
    if (buffer)
        release_buffer(window, buffer);
}
