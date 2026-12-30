/* SPDX-License-Identifier: GPL-2.0-or-later */
#ifndef HW_ARM_IPK_VDEC_VT_H
#define HW_ARM_IPK_VDEC_VT_H

typedef struct IpkVtDecoder IpkVtDecoder;
typedef struct IpkH264Picture IpkH264Picture;

bool ipk_vt_jpeg_decode(IpkVtDecoder **decoder, const uint8_t *data, size_t length,
                        unsigned width, unsigned height, unsigned coded_height,
                        bool sampling_422, uint8_t *output);
bool ipk_vt_h264_decode(IpkVtDecoder **decoder, const GByteArray *sample,
                        const IpkH264Picture *picture, unsigned width,
                        unsigned height, uint8_t *output);
void ipk_vt_decoder_destroy(IpkVtDecoder *decoder);

#endif
