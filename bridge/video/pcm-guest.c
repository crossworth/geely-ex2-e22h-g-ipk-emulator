#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <sys/mman.h>
#include <time.h>
#include <unistd.h>

#include "pcm.h"
#include "wire.h"

int main(void)
{
    // Opening both ends keeps the FIFO alive when ALSA closes a chime stream.
    int input = open("/dev/ipk-pcm", O_RDWR | O_CLOEXEC);
    if (input < 0) {
        perror("IPK PCM open FIFO");
        return 1;
    }
    int fd = open("/dev/mem", O_RDWR | O_SYNC | O_CLOEXEC);
    if (fd < 0) {
        perror("IPK PCM open /dev/mem");
        return 1;
    }
    struct pcm_ring *ring = mmap(NULL, sizeof(*ring), PROT_READ | PROT_WRITE, MAP_SHARED,
                                 fd, IPK_VIRT_RAM_BASE + IPK_PCM_OFFSET);
    close(fd);
    if (ring == MAP_FAILED) {
        perror("IPK PCM shared memory");
        return 1;
    }
    fputs("IPK_DEVICES_READY\n", stderr);
    uint32_t written = atomic_load_explicit(&ring->written, memory_order_relaxed);
    for (;;) {
        uint32_t played = atomic_load_explicit(&ring->played, memory_order_acquire);
        unsigned space = PCM_RING_BYTES - (written - played);
        unsigned index = written % PCM_RING_BYTES;
        unsigned tail = PCM_RING_BYTES - index;
        if (space == 0) {
            const struct timespec wait = {.tv_nsec = 2000000};
            nanosleep(&wait, NULL);
            continue;
        }
        ssize_t bytes = read(input, ring->data + index, space < tail ? space : tail);
        if (bytes < 0) {
            if (errno == EINTR)
                continue;
            perror("IPK PCM read");
            return 1;
        }
        if (!bytes)
            return 0;
        written += (uint32_t)bytes;
        atomic_store_explicit(&ring->written, written, memory_order_release);
    }
}
