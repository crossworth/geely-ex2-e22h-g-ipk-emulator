#ifndef IPK_GBM_H
#define IPK_GBM_H

#include <EGL/egl.h>

EGLDisplay get_virgl_display(void);
EGLSurface create_virgl_surface(EGLDisplay display, EGLConfig config,
                                EGLNativeWindowType native, const EGLint *attributes);
void recycle_virgl_buffer(void);

#endif
