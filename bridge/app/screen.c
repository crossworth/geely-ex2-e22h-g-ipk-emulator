#include <dlfcn.h>
#include <fcntl.h>
#include <linux/fb.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <unistd.h>

#include <GLES2/gl2.h>

#include "screen.h"

static unsigned char *screen;
static size_t stride;
static _Atomic uint32_t *sequence;
static uint32_t pixels[IPK_WIDTH * IPK_HEIGHT];

static void open_shared_screen(void)
{
    int fd = open("/dev/mem", O_RDWR | O_CLOEXEC);
    if (fd < 0) {
        perror("Open shared display memory");
        _exit(EXIT_FAILURE);
    }
    // The kernel command line reserves this range at the end of QEMU's RAM.
    void *region = mmap(NULL, IPK_SCREEN_MIB * IPK_MIB, PROT_READ | PROT_WRITE,
                        MAP_SHARED, fd, IPK_VIRT_RAM_BASE + IPK_SCREEN_OFFSET);
    close(fd);
    if (region == MAP_FAILED) {
        perror("Map shared display memory");
        _exit(EXIT_FAILURE);
    }
    sequence = region;
    screen = (unsigned char *)region + IPK_PIXEL_OFFSET;
    stride = IPK_WIDTH * sizeof(uint32_t);
    fprintf(stderr, "IPK shared framebuffer %dx%d\n", IPK_WIDTH, IPK_HEIGHT);
}

void open_live_screen(int shared)
{
    if (shared) {
        open_shared_screen();
        return;
    }
    struct fb_fix_screeninfo fixed;
    struct fb_var_screeninfo mode;
    int fd = open("/dev/fb0", O_RDWR | O_CLOEXEC);
    if (fd < 0 || ioctl(fd, FBIOGET_FSCREENINFO, &fixed) < 0 ||
        ioctl(fd, FBIOGET_VSCREENINFO, &mode) < 0) {
        perror("Open VirtIO framebuffer");
        _exit(EXIT_FAILURE);
    }
    if (mode.xres != IPK_WIDTH || mode.yres != IPK_HEIGHT || mode.bits_per_pixel != 32 ||
        mode.red.offset != 16 || mode.green.offset != 8 || mode.blue.offset != 0 ||
        mode.xoffset || mode.yoffset || fixed.line_length < IPK_WIDTH * 4 ||
        fixed.smem_len < (size_t)fixed.line_length * IPK_HEIGHT) {
        fprintf(stderr, "Unexpected VirtIO framebuffer mode: %ux%u, %u bpp\n",
                mode.xres, mode.yres, mode.bits_per_pixel);
        _exit(EXIT_FAILURE);
    }
    stride = fixed.line_length;
    screen = mmap(NULL, stride * IPK_HEIGHT, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    if (screen == MAP_FAILED) {
        perror("Map VirtIO framebuffer");
        _exit(EXIT_FAILURE);
    }
    close(fd);
    fprintf(stderr, "IPK live framebuffer %ux%u\n", mode.xres, mode.yres);
}

void present_live_frame(void)
{
    static uint32_t frame_number;
    static void (*read_pixels)(GLint, GLint, GLsizei, GLsizei, GLenum, GLenum, void *);
    if (!read_pixels)
        read_pixels = dlsym(RTLD_NEXT, "glReadPixels");
    read_pixels(0, 0, IPK_WIDTH, IPK_HEIGHT, GL_RGBA, GL_UNSIGNED_BYTE, pixels);
    if (sequence)
        atomic_store_explicit(sequence, ++frame_number, memory_order_seq_cst);
    for (size_t y = 0; y < IPK_HEIGHT; y++) {
        const uint32_t *source = pixels + (IPK_HEIGHT - y - 1) * IPK_WIDTH;
        uint32_t *destination = (uint32_t *)(screen + y * stride);
        for (size_t x = 0; x < IPK_WIDTH; x++) {
            uint32_t rgba = source[x];
            destination[x] = ((rgba & 0x000000ff) << 16) | (rgba & 0x0000ff00) |
                             ((rgba & 0x00ff0000) >> 16);
        }
    }
    if (sequence)
        atomic_store_explicit(sequence, ++frame_number, memory_order_release);
}
