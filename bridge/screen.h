#ifndef IPK_SCREEN_H
#define IPK_SCREEN_H

#include <stdint.h>

enum {
    IPK_WIDTH = 1920,
    IPK_HEIGHT = 480,
    IPK_RAM_MIB = 1024,
    IPK_SCREEN_MIB = 8,
    IPK_MIB = 1024 * 1024,
    IPK_VIRT_RAM_BASE = 0x40000000,
    IPK_SCREEN_OFFSET = (IPK_RAM_MIB - IPK_SCREEN_MIB) * IPK_MIB,
    IPK_PIXEL_OFFSET = 4096,
    IPK_FRAME_BYTES = IPK_WIDTH * IPK_HEIGHT * sizeof(uint32_t),
};

void open_live_screen(int shared);
void present_live_frame(void);

#endif
