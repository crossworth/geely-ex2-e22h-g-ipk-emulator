/* SPDX-License-Identifier: GPL-2.0-or-later */
#include "qemu/osdep.h"
#include <CoreMedia/CoreMedia.h>
#include <VideoToolbox/VideoToolbox.h>
#include "ipk-vdec-vt.h"
#include "ipk-vdec-h264.h"

struct IpkVtDecoder {
    CMVideoFormatDescriptionRef format;
    VTDecompressionSessionRef session;
    unsigned width, height;
    OSType pixel_format;
};

typedef struct IpkVtFrame {
    CVPixelBufferRef image;
} IpkVtFrame;

static void vt_frame_output(void *opaque, void *frame, OSStatus status,
                             VTDecodeInfoFlags flags, CVImageBufferRef image,
                             CMTime pts, CMTime duration)
{
    IpkVtFrame *result = frame;

    if (status == noErr && image) {
        result->image = CVPixelBufferRetain(image);
    }
}

void ipk_vt_decoder_destroy(IpkVtDecoder *s)
{
    if (s->session) {
        VTDecompressionSessionInvalidate(s->session);
        CFRelease(s->session);
    }
    if (s->format) {
        CFRelease(s->format);
    }
    g_free(s);
}

static IpkVtDecoder *vt_decoder_open(CMVideoFormatDescriptionRef format,
                                    OSType pixel_format)
{
    IpkVtDecoder *s = g_new0(IpkVtDecoder, 1);
    CMVideoDimensions size = CMVideoFormatDescriptionGetDimensions(format);
    int32_t requested = pixel_format;
    CFNumberRef value = CFNumberCreate(NULL, kCFNumberSInt32Type, &requested);
    const void *key = kCVPixelBufferPixelFormatTypeKey;
    const void *format_value = value;
    CFDictionaryRef attributes;
    VTDecompressionOutputCallbackRecord cb = { vt_frame_output, NULL };
    OSStatus status;

    if (!value) {
        ipk_vt_decoder_destroy(s);
        return NULL;
    }
    attributes = CFDictionaryCreate(NULL, &key, &format_value, 1,
                                    &kCFTypeDictionaryKeyCallBacks,
                                    &kCFTypeDictionaryValueCallBacks);
    CFRelease(value);
    if (!attributes) {
        ipk_vt_decoder_destroy(s);
        return NULL;
    }
    status = VTDecompressionSessionCreate(NULL, format, NULL,
                                           attributes, &cb, &s->session);
    CFRelease(attributes);
    if (status != noErr) {
        ipk_vt_decoder_destroy(s);
        return NULL;
    }
    s->format = (CMVideoFormatDescriptionRef)CFRetain(format);
    s->width = size.width;
    s->height = size.height;
    s->pixel_format = pixel_format;
    return s;
}

static bool vt_copy_planes(CVPixelBufferRef image, OSType format, unsigned width,
                           unsigned height, unsigned coded_height, uint8_t *out)
{
    unsigned chroma_shift = format != kCVPixelFormatType_422YpCbCr8BiPlanarFullRange;
    bool ok = false;

    if (!image || CVPixelBufferGetPixelFormatType(image) != format ||
        CVPixelBufferGetWidth(image) != width ||
        CVPixelBufferGetHeight(image) != coded_height ||
        CVPixelBufferGetPlaneCount(image) != 2 ||
        CVPixelBufferLockBaseAddress(image, kCVPixelBufferLock_ReadOnly) != kCVReturnSuccess) {
        return false;
    }
    for (unsigned plane = 0; plane < 2; plane++) {
        unsigned shift = plane * chroma_shift;
        unsigned rows = height >> shift;
        unsigned valid = coded_height >> shift;
        const uint8_t *src = CVPixelBufferGetBaseAddressOfPlane(image, plane);
        size_t stride = CVPixelBufferGetBytesPerRowOfPlane(image, plane);

        if (!src || !valid || width > stride ||
            CVPixelBufferGetHeightOfPlane(image, plane) < valid) {
            goto finish;
        }
        for (unsigned y = 0; y < rows; y++) {
            memcpy(out, src + MIN(y, valid - 1) * stride, width);
            out += width;
        }
    }
    ok = true;
finish:
    CVPixelBufferUnlockBaseAddress(image, kCVPixelBufferLock_ReadOnly);
    return ok;
}

static bool vt_decode(IpkVtDecoder *s, const uint8_t *data, size_t length,
                      unsigned height, uint8_t *output)
{
    IpkVtFrame frame = { 0 };
    CMBlockBufferRef block = NULL;
    CMSampleBufferRef sample = NULL;
    OSStatus status;
    bool copied = false;

    status = CMBlockBufferCreateWithMemoryBlock(NULL, (void *)data, length,
                                                kCFAllocatorNull, NULL, 0,
                                                length, 0, &block);
    if (status == noErr) {
        status = CMSampleBufferCreateReady(NULL, block, s->format, 1, 0,
                                           NULL, 1, &length, &sample);
    }
    if (status == noErr) {
        status = VTDecompressionSessionDecodeFrame(s->session, sample,
                                                   0, &frame, NULL);
        if (VTDecompressionSessionWaitForAsynchronousFrames(s->session) == noErr &&
            status == noErr) {
            copied = vt_copy_planes(frame.image, s->pixel_format, s->width,
                                     height, s->height, output);
        }
    }
    if (frame.image) {
        CVPixelBufferRelease(frame.image);
    }
    if (sample) {
        CFRelease(sample);
    }
    if (block) {
        CFRelease(block);
    }
    return copied;
}

bool ipk_vt_jpeg_decode(IpkVtDecoder **decoder, const uint8_t *data, size_t length,
                        unsigned width, unsigned height, unsigned coded_height,
                        bool sampling_422, uint8_t *output)
{
    OSType format = sampling_422 ? kCVPixelFormatType_422YpCbCr8BiPlanarFullRange :
                                  kCVPixelFormatType_420YpCbCr8BiPlanarFullRange;
    IpkVtDecoder *s = *decoder;

    if (s && (s->width != width || s->height != coded_height ||
              s->pixel_format != format)) {
        g_clear_pointer(decoder, ipk_vt_decoder_destroy);
        s = NULL;
    }
    if (!s) {
        CMVideoFormatDescriptionRef description;

        if (CMVideoFormatDescriptionCreate(NULL, kCMVideoCodecType_JPEG,
                                           width, coded_height, NULL,
                                           &description) != noErr) {
            return false;
        }
        s = *decoder = vt_decoder_open(description, format);
        CFRelease(description);
    }
    return s && vt_decode(s, data, length, height, output);
}

bool ipk_vt_h264_decode(IpkVtDecoder **decoder, const GByteArray *sample,
                        const IpkH264Picture *picture, unsigned width,
                        unsigned height, uint8_t *output)
{
    const uint8_t *sets[] = { picture->sps, picture->pps };
    size_t sizes[] = { picture->sps_length, picture->pps_length };
    CMVideoFormatDescriptionRef description;
    IpkVtDecoder *s = *decoder;

    if (s && s->width == width && s->height == height) {
        unsigned i;

        for (i = 0; i < G_N_ELEMENTS(sets); i++) {
            const uint8_t *cached;
            size_t size;

            if (CMVideoFormatDescriptionGetH264ParameterSetAtIndex(
                    s->format, i, &cached, &size, NULL, NULL) != noErr ||
                size != sizes[i] || memcmp(cached, sets[i], size)) {
                break;
            }
        }
        if (i == G_N_ELEMENTS(sets)) {
            return vt_decode(s, sample->data, sample->len, height, output);
        }
    }
    if ((!s && !picture->idr) ||
        CMVideoFormatDescriptionCreateFromH264ParameterSets(
            NULL, G_N_ELEMENTS(sets), sets, sizes, 4, &description) != noErr) {
        return false;
    }
    if (s && !CMFormatDescriptionEqual(s->format, description)) {
        if (picture->idr) {
            g_clear_pointer(decoder, ipk_vt_decoder_destroy);
            s = NULL;
        } else if (VTDecompressionSessionCanAcceptFormatDescription(s->session,
                                                                      description)) {
            CFRelease(s->format);
            s->format = (CMVideoFormatDescriptionRef)CFRetain(description);
        } else {
            CFRelease(description);
            return false;
        }
    }
    if (!s) {
        s = *decoder = vt_decoder_open(description,
                                       kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange);
    }
    CFRelease(description);
    return s && s->width == width && s->height == height &&
        vt_decode(s, sample->data, sample->len, height, output);
}
