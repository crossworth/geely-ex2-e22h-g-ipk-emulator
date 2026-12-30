/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_VDEC_H264_H
#define HW_ARM_IPK_VDEC_H264_H

enum {
    /* The scaling lists follow CABAC initialization and picture-order counts. */
    IPK_H264_MATRIX_OFFSET = 3680 + 34 * 4,
    IPK_H264_MATRIX_BYTES = 6 * 16 + 2 * 64,
};

typedef struct IpkH264Picture {
    uint8_t sps[64], pps[800];
    unsigned sps_length, pps_length, consumed;
    bool idr;
} IpkH264Picture;

bool ipk_h264_picture(const uint32_t *reg, const uint8_t *stream,
                      unsigned length, unsigned width, unsigned height,
                      const uint8_t *matrices, GByteArray *sample,
                      IpkH264Picture *picture);

#endif
