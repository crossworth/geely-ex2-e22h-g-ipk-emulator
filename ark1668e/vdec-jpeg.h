/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_VDEC_JPEG_H
#define HW_ARM_IPK_VDEC_JPEG_H

extern const uint8_t ipk_jpeg_zigzag[64];

enum { IPK_JPEG_COEFFICIENT_BYTES = 96, IPK_JPEG_HUFFMAN_SYMBOLS = 162 };

typedef struct IpkJpegScanComponent {
    uint8_t huffman[16 + IPK_JPEG_HUFFMAN_SYMBOLS];
    const uint8_t *quant;
    uint8_t *coefficients;
    uint8_t *pixels;
    unsigned block_stride, block_rows;
    unsigned horizontal, vertical;
} IpkJpegScanComponent;

typedef struct IpkJpegScan {
    IpkJpegScanComponent component[3];
    unsigned components, columns, rows;
    unsigned first, last, high, low, restart;
} IpkJpegScan;

bool ipk_jpeg_decode(const uint8_t *image, size_t length, unsigned width,
                     unsigned height, unsigned chroma_x_shift,
                     unsigned chroma_y_shift, uint8_t *output);
bool ipk_jpeg_decode_scan(const IpkJpegScan *scan, const uint8_t *data,
                          size_t length, size_t *consumed);

#endif
