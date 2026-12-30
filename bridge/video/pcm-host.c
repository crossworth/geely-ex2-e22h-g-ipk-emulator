#include <AudioToolbox/AudioQueue.h>
#include <stdio.h>
#include <string.h>

#include "pcm.h"

enum { BUFFER_BYTES = 1024, BUFFER_COUNT = 3 };

static void fill_buffer(void *opaque, AudioQueueRef queue, AudioQueueBufferRef buffer)
{
    struct pcm_ring *ring = opaque;
    uint32_t played = atomic_load_explicit(&ring->played, memory_order_relaxed);
    uint32_t written = atomic_load_explicit(&ring->written, memory_order_acquire);
    unsigned available = (written - played) & ~1u;
    unsigned bytes = available < BUFFER_BYTES ? available : BUFFER_BYTES;
    unsigned index = played % PCM_RING_BYTES;
    unsigned tail = PCM_RING_BYTES - index;
    unsigned first = bytes < tail ? bytes : tail;
    char *output = buffer->mAudioData;
    memcpy(output, ring->data + index, first);
    memcpy(output + first, ring->data, bytes - first);
    memset(output + bytes, 0, BUFFER_BYTES - bytes);
    atomic_store_explicit(&ring->played, played + bytes, memory_order_release);
    buffer->mAudioDataByteSize = BUFFER_BYTES;
    AudioQueueEnqueueBuffer(queue, buffer, 0, NULL);
}

int start_pcm_output(struct pcm_ring *ring)
{
    AudioStreamBasicDescription format = {
        .mSampleRate = PCM_RATE,
        .mFormatID = kAudioFormatLinearPCM,
        .mFormatFlags = kLinearPCMFormatFlagIsSignedInteger | kLinearPCMFormatFlagIsPacked,
        .mBytesPerPacket = 2,
        .mFramesPerPacket = 1,
        .mBytesPerFrame = 2,
        .mChannelsPerFrame = 1,
        .mBitsPerChannel = 16,
    };
    AudioQueueRef queue;
    OSStatus status = AudioQueueNewOutput(&format, fill_buffer, ring, NULL, NULL, 0, &queue);
    if (status) {
        fprintf(stderr, "IPK CoreAudio creation failed (%d)\n", (int)status);
        return 0;
    }
    for (unsigned i = 0; i < BUFFER_COUNT; ++i) {
        AudioQueueBufferRef buffer;
        status = AudioQueueAllocateBuffer(queue, BUFFER_BYTES, &buffer);
        if (status)
            break;
        fill_buffer(ring, queue, buffer);
    }
    if (!status)
        status = AudioQueueStart(queue, NULL);
    if (status) {
        fprintf(stderr, "IPK CoreAudio setup failed (%d)\n", (int)status);
        AudioQueueDispose(queue, true);
        return 0;
    }
    fprintf(stderr, "IPK CoreAudio output: %d Hz, signed 16-bit mono\n", PCM_RATE);
    return 1;
}
