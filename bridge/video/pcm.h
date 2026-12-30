#ifndef IPK_NATIVE_PCM_H
#define IPK_NATIVE_PCM_H

#include <stdatomic.h>
#include <stdint.h>

enum { PCM_RATE = 44100, PCM_RING_BYTES = 1 << 17 };

struct pcm_ring {
    _Atomic uint32_t written;
    _Atomic uint32_t played;
    unsigned char data[PCM_RING_BYTES];
};

int start_pcm_output(struct pcm_ring *ring);

#endif
