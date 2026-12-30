/*
 * Reconstruct the H.264 syntax consumed by a host decoder from Hantro G1
 * picture registers and the guest slice data.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "ipk-vdec-h264.h"

enum {
    PIC_CONTROL = 3,
    PIC_SIZE = 4,
    STREAM_CONTROL = 5,
    STREAM_INFO = 6,
    H264_MODE = 7,
    H264_FLAGS = 8,
    H264_REFS = 9,
    START_CODES = 1u << 31,
    NAL_SLICE = 1,
    NAL_IDR = 5,
};

typedef struct H264Bits {
    uint8_t rbsp[512];
    unsigned count;
} H264Bits;

static void h264_bits(H264Bits *bits, unsigned value, unsigned count)
{
    for (unsigned i = count; i > 0; i--) {
        unsigned bit = bits->count++;

        bits->rbsp[bit / 8] |= ((value >> (i - 1)) & 1) << (7 - bit % 8);
    }
}

static void h264_ue(H264Bits *bits, unsigned value)
{
    unsigned n = 32 - clz32(value + 1);

    h264_bits(bits, 0, n - 1);
    h264_bits(bits, value + 1, n);
}

static void h264_se(H264Bits *bits, int value)
{
    h264_ue(bits, value > 0 ? 2 * value - 1 : -2 * value);
}

static unsigned h264_nal(H264Bits *bits, uint8_t type, uint8_t *out)
{
    unsigned zeros = 0, bytes = 1;

    out[0] = type;
    h264_bits(bits, 1, 1);
    for (unsigned i = 0; i < DIV_ROUND_UP(bits->count, 8); i++) {
        uint8_t byte = bits->rbsp[i];

        if (zeros == 2 && byte <= 3) {
            out[bytes++] = 3;
            zeros = 0;
        }
        out[bytes++] = byte;
        zeros = byte == 0 ? zeros + 1 : 0;
    }
    return bytes;
}

static bool h264_matrices(H264Bits *pps, const uint8_t *matrices, bool transform8)
{
    unsigned count = transform8 ? 8 : 6;

    for (unsigned i = 0; i < count; i++) {
        unsigned dim = i < 6 ? 4 : 8;
        unsigned last = 8;

        h264_bits(pps, 1, 1);
        /* The auxiliary buffer stores raster order. H.264 uses zigzag order. */
        for (unsigned diagonal = 0; diagonal < 2 * dim - 1; diagonal++) {
            unsigned low = diagonal < dim ? 0 : diagonal - (dim - 1);
            unsigned high = MIN(diagonal, dim - 1);

            for (unsigned j = 0; j <= high - low; j++) {
                unsigned row = diagonal & 1 ? low + j : high - j;
                unsigned value = matrices[row * dim + diagonal - row];

                if (!value) {
                    return false;
                }
                h264_se(pps, (int)((value + 384 - last) & 255) - 128);
                last = value;
            }
        }
        matrices += dim * dim;
    }
    return true;
}

static bool h264_headers(const uint32_t *reg, unsigned width, unsigned height,
                         const uint8_t *matrices, IpkH264Picture *picture)
{
    H264Bits sps = { 0 }, pps = { 0 };
    uint32_t mode = reg[H264_MODE], flags = reg[H264_FLAGS];
    uint32_t refs = reg[H264_REFS], stream = reg[STREAM_CONTROL];
    unsigned poc_bits = extract32(refs, 0, 8);
    unsigned ref0 = extract32(refs, 14, 5);
    unsigned ref1 = extract32(refs, 19, 5);
    bool transform8 = flags & BIT(28);

    h264_bits(&sps, 100, 8); /* High profile covers both CAVLC and CABAC. */
    h264_bits(&sps, 0, 8);
    h264_bits(&sps, 51, 8); /* Level 5.1 allows the full G1 reference buffer. */
    h264_ue(&sps, 0); /* seq_parameter_set_id */
    h264_ue(&sps, 1); /* 4:2:0 */
    h264_ue(&sps, 0); /* bit_depth_luma_minus8 */
    h264_ue(&sps, 0); /* bit_depth_chroma_minus8 */
    h264_bits(&sps, 0, 2); /* transform bypass, scaling matrix */
    h264_ue(&sps, extract32(mode, 16, 5) - 4);
    h264_ue(&sps, poc_bits ? 0 : 2);
    if (poc_bits) {
        h264_ue(&sps, poc_bits - 4);
    }
    h264_ue(&sps, extract32(reg[PIC_SIZE], 0, 5));
    h264_bits(&sps, 1, 1); /* gaps_in_frame_num_value_allowed_flag */
    h264_ue(&sps, width / 16 - 1);
    h264_ue(&sps, height / 16 - 1);
    h264_bits(&sps, 1, 1); /* frame_mbs_only_flag */
    h264_bits(&sps, extract32(mode, 29, 1), 1);
    h264_bits(&sps, 0, 2); /* cropping and VUI are handled in the guest */
    picture->sps_length = h264_nal(&sps, 0x67, picture->sps);

    h264_ue(&pps, extract32(refs, 24, 8));
    h264_ue(&pps, 0); /* seq_parameter_set_id */
    h264_bits(&pps, extract32(mode, 31, 1), 1);
    h264_bits(&pps, 0, 1); /* bottom_field_pic_order_in_frame_present_flag */
    h264_ue(&pps, 0); /* one slice group */
    h264_ue(&pps, MAX(ref0, 1) - 1);
    h264_ue(&pps, MAX(ref1, 1) - 1);
    h264_bits(&pps, extract32(mode, 28, 1), 1);
    h264_bits(&pps, extract32(mode, 26, 2), 2);
    h264_se(&pps, (int)extract32(reg[STREAM_INFO], 25, 6) - 26);
    h264_se(&pps, 0); /* pic_init_qs_minus26 */
    h264_se(&pps, sextract32(stream, 19, 5));
    h264_bits(&pps, extract32(flags, 30, 1), 1);
    h264_bits(&pps, extract32(flags, 31, 1), 1);
    h264_bits(&pps, extract32(flags, 29, 1), 1);
    h264_bits(&pps, transform8, 1);
    h264_bits(&pps, matrices != NULL, 1);
    if (matrices && !h264_matrices(&pps, matrices, transform8)) {
        return false;
    }
    h264_se(&pps, sextract32(stream, 14, 5));
    picture->pps_length = h264_nal(&pps, 0x68, picture->pps);
    return true;
}

static unsigned h264_prefix(const uint8_t *stream, unsigned length,
                            unsigned *nal)
{
    unsigned zeros = 0;

    for (unsigned i = 0; i < length; i++) {
        uint8_t byte = stream[i];

        if (byte == 1 && zeros >= 2) {
            *nal = i + 1;
            return i - zeros;
        }
        zeros = byte == 0 ? zeros + 1 : 0;
    }
    *nal = length;
    return length;
}

static unsigned h264_read_ue(const uint8_t *data, unsigned bits, unsigned *pos)
{
    unsigned zeros = 0;
    unsigned value = 1;

    while (*pos < bits && !(data[*pos / 8] & BIT(7 - *pos % 8))) {
        (*pos)++;
        zeros++;
    }
    if (zeros > 16 || *pos + zeros >= bits) {
        *pos = bits;
        return UINT_MAX;
    }
    (*pos)++;
    for (unsigned i = 0; i < zeros; i++) {
        unsigned offset = (*pos)++;

        value = (value << 1) | ((data[offset / 8] >> (7 - offset % 8)) & 1);
    }
    return value - 1;
}

static bool h264_slice(const uint8_t *nal, unsigned length,
                       unsigned expected_pps, bool *first)
{
    uint8_t header[12];
    unsigned zeros = 0, pos = 0, size = 0;

    for (unsigned i = 1; i < length && size < sizeof(header); i++) {
        uint8_t byte = nal[i];

        if (zeros == 2 && byte == 3) {
            zeros = 0;
            continue;
        }
        header[size++] = byte;
        zeros = byte == 0 ? zeros + 1 : 0;
    }
    unsigned first_mb = h264_read_ue(header, size * 8, &pos);
    unsigned type = h264_read_ue(header, size * 8, &pos);
    unsigned pps = h264_read_ue(header, size * 8, &pos);

    *first = first_mb == 0;
    return !(nal[0] & 0x80) && first_mb != UINT_MAX &&
           type <= 9 && pps == expected_pps;
}

bool ipk_h264_picture(const uint32_t *reg, const uint8_t *stream,
                      unsigned length, unsigned width, unsigned height,
                      const uint8_t *matrices, GByteArray *sample,
                      IpkH264Picture *picture)
{
    unsigned poc_bits = extract32(reg[H264_REFS], 0, 8);
    unsigned frame_bits = extract32(reg[H264_MODE], 16, 5);
    unsigned pps = extract32(reg[H264_REFS], 24, 8);
    unsigned offset = extract32(reg[STREAM_CONTROL], 26, 6);
    bool annex_b = reg[STREAM_INFO] & START_CODES;
    unsigned prefix, nal;

    if ((reg[PIC_CONTROL] & (BIT(27) | BIT(22) | BIT(10))) ||
        (reg[STREAM_CONTROL] & BIT(0)) ||
        (reg[H264_MODE] & BIT(30)) ||
        (offset & 7) || offset / 8 >= length ||
        (poc_bits && (poc_bits < 4 || poc_bits > 16)) ||
        frame_bits < 4 || frame_bits > 16 ||
        extract32(reg[PIC_SIZE], 0, 5) > 16) {
        return false;
    }
    nal = prefix = offset / 8;
    if (annex_b) {
        unsigned first;

        if (h264_prefix(stream + prefix, length - prefix, &first) != 0) {
            return false;
        }
        nal += first;
    }

    /*
     * The driver can submit the rest of the stream. Only consume the slices
     * of this picture, leaving the next prefix for its software parser.
     */
    while (nal < length) {
        unsigned next_nal = length, next_prefix = length;
        unsigned type = stream[nal] & 0x1f;

        if (annex_b) {
            unsigned first;

            next_prefix = nal + 1 +
                h264_prefix(stream + nal + 1, length - nal - 1, &first);
            next_nal = nal + 1 + first;
        }
        if (type == NAL_SLICE || type == NAL_IDR) {
            bool first;
            unsigned bytes = next_prefix - nal;
            uint8_t size[4];

            if (!h264_slice(stream + nal, bytes, pps, &first)) {
                if (sample->len) {
                    break;
                }
                return false;
            }
            if (first && sample->len) {
                break;
            }
            if (!sample->len) {
                if (!first) {
                    return false;
                }
                picture->idr = type == NAL_IDR;
            }
            stl_be_p(size, bytes);
            g_byte_array_append(sample, size, sizeof(size));
            g_byte_array_append(sample, stream + nal, bytes);
        } else if (sample->len) {
            break;
        }
        prefix = next_prefix;
        nal = next_nal;
    }
    if (!sample->len) {
        return false;
    }
    picture->consumed = prefix;
    return h264_headers(reg, width, height, matrices, picture);
}
