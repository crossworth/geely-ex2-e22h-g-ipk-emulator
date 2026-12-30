/* SPDX-License-Identifier: GPL-2.0-or-later */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "ipk-vdec-jpeg.h"

const uint8_t ipk_jpeg_zigzag[64] = {
    0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
    12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
    35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
    58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
};

typedef struct JpegHuffman {
    const uint8_t *symbols;
    unsigned first[16], index[16];
} JpegHuffman;

typedef struct JpegBits {
    const uint8_t *position, *end;
    unsigned byte, remaining;
} JpegBits;

typedef struct JpegScan {
    JpegHuffman huffman[2][2];
    const uint8_t *quant[3];
    const uint8_t *frame, *components;
    unsigned restart;
} JpegScan;

static bool jpeg_huffman_table(JpegHuffman *table, const uint8_t *data,
                               unsigned length)
{
    unsigned code = 0, index = 0;

    if (length < 16) {
        return false;
    }
    for (unsigned i = 0; i < 16; i++) {
        table->first[i] = code;
        table->index[i] = index;
        index += data[i];
        code += data[i];
        if (code >= (2u << i)) {
            return false;
        }
        code <<= 1;
    }
    if (length - 16 != index || !index) {
        return false;
    }
    table->symbols = data + 16;
    return true;
}

static bool jpeg_read_header(JpegBits *bits, JpegScan *scan)
{
    const uint8_t *p = bits->position;

    if (bits->end - p < 2 || lduw_be_p(p) != 0xffd8) {
        return false;
    }
    p += 2;
    while (bits->end - p >= 4 && p[0] == 0xff) {
        unsigned marker = p[1], length = lduw_be_p(p + 2);
        const uint8_t *data = p + 4;

        if (length < 2 || length > bits->end - p - 2) {
            return false;
        }
        p += 2 + length;
        length -= 2;
        switch (marker) {
        case 0xdb:
            if (length != 65 || data[0] >= G_N_ELEMENTS(scan->quant)) {
                return false;
            }
            scan->quant[data[0]] = data + 1;
            break;
        case 0xc4:
            if (!length || (data[0] & ~0x11) ||
                !jpeg_huffman_table(&scan->huffman[data[0] >> 4][data[0] & 1],
                                    data + 1, length - 1)) {
                return false;
            }
            break;
        case 0xc0:
            if (length != 15 || data[0] != 8 || data[5] != 3) {
                return false;
            }
            scan->frame = data;
            break;
        case 0xdd:
            if (length != 2) {
                return false;
            }
            scan->restart = lduw_be_p(data);
            break;
        case 0xda:
            if (length != 10 || data[0] != 3 || data[7] || data[8] != 63 || data[9]) {
                return false;
            }
            scan->components = data + 1;
            bits->position = p;
            return scan->frame != NULL;
        default:
            return false;
        }
    }
    return false;
}

static int jpeg_bit(JpegBits *bits)
{
    if (!bits->remaining) {
        if (bits->position == bits->end) {
            return -1;
        }
        bits->byte = *bits->position++;
        if (bits->byte == 0xff) {
            if (bits->position == bits->end || *bits->position != 0) {
                return -1;
            }
            bits->position++;
        }
        bits->remaining = 8;
    }
    return (bits->byte >> --bits->remaining) & 1;
}

static int jpeg_symbol(JpegBits *bits, const JpegHuffman *table)
{
    const uint8_t *counts = table->symbols - 16;
    unsigned code = 0;

    for (unsigned i = 0; i < 16; i++) {
        int bit = jpeg_bit(bits);
        if (bit < 0) {
            break;
        }
        code = code * 2 + bit;
        if (code - table->first[i] < counts[i]) {
            return table->symbols[table->index[i] + code - table->first[i]];
        }
    }
    return -1;
}

static bool jpeg_value(JpegBits *bits, unsigned size, int *value)
{
    unsigned magnitude = 0;

    for (unsigned i = 0; i < size; i++) {
        int bit = jpeg_bit(bits);
        if (bit < 0) {
            return false;
        }
        magnitude = magnitude * 2 + bit;
    }
    *value = magnitude;
    if (size && magnitude < (1u << (size - 1))) {
        *value -= (1 << size) - 1;
    }
    return true;
}

static bool jpeg_block(JpegBits *bits, const JpegHuffman *dc,
                       const JpegHuffman *ac, const uint8_t *quant,
                       int *predictor, int32_t coefficient[64])
{
    int category = jpeg_symbol(bits, dc), value;

    if (category < 0 || category > 11 || !jpeg_value(bits, category, &value)) {
        return false;
    }
    *predictor += value;
    if (*predictor < -2048 || *predictor > 2047) {
        return false;
    }
    coefficient[0] = *predictor * quant[0];
    for (unsigned i = 1; i < 64;) {
        int symbol = jpeg_symbol(bits, ac);
        if (symbol <= 0) {
            return symbol == 0;
        }
        if (symbol == 0xf0) {
            i += 16;
            if (i > 64) {
                return false;
            }
            continue;
        }
        i += symbol >> 4;
        unsigned size = symbol & 15;
        if (i >= 64 || !size || size > 10 || !jpeg_value(bits, size, &value)) {
            return false;
        }
        coefficient[ipk_jpeg_zigzag[i]] = value * quant[i];
        i++;
    }
    return true;
}

/* cos((2*x+1)*u*pi/16) * C(u), scaled by 2**14. */
static const int16_t jpeg_idct_basis[8][8] = {
    { 11585, 16069, 15137, 13623, 11585, 9102, 6270, 3196 },
    { 11585, 13623, 6270, -3196, -11585, -16069, -15137, -9102 },
    { 11585, 9102, -6270, -16069, -11585, 3196, 15137, 13623 },
    { 11585, 3196, -15137, -9102, 11585, 13623, -6270, -16069 },
    { 11585, -3196, -15137, 9102, 11585, -13623, -6270, 16069 },
    { 11585, -9102, -6270, 16069, -11585, -3196, 15137, -13623 },
    { 11585, -13623, 6270, 3196, -11585, 16069, -15137, 9102 },
    { 11585, -16069, 15137, -13623, 11585, -9102, 6270, -3196 },
};

static void jpeg_idct(uint8_t *out, unsigned stride, unsigned step,
                      const int32_t coefficient[64])
{
    int64_t horizontal[8][8];

    for (unsigned v = 0; v < 8; v++) {
        for (unsigned x = 0; x < 8; x++) {
            int64_t sum = 0;
            for (unsigned u = 0; u < 8; u++) {
                sum += (int64_t)coefficient[8 * v + u] * jpeg_idct_basis[x][u];
            }
            horizontal[x][v] = sum;
        }
    }
    for (unsigned y = 0; y < 8; y++) {
        for (unsigned x = 0; x < 8; x++) {
            int64_t sum = 0;
            for (unsigned v = 0; v < 8; v++) {
                sum += horizontal[x][v] * jpeg_idct_basis[y][v];
            }
            out[y * stride + x * step] = CLAMP(((sum + (1 << 29)) >> 30) + 128,
                                             0, 255);
        }
    }
}

static bool jpeg_marker(JpegBits *bits, uint8_t marker)
{
    const uint8_t *start = bits->position;

    bits->remaining = 0;
    while (bits->position != bits->end && *bits->position == 0xff) {
        bits->position++;
    }
    return bits->position != start && bits->position != bits->end &&
           *bits->position++ == marker;
}

static void jpeg_pad(uint8_t *pixels, unsigned step, unsigned width,
                     unsigned height, unsigned coded_width, unsigned coded_height)
{
    for (unsigned y = 0; y < coded_height; y++) {
        uint8_t *row = pixels + y * width * step;
        for (unsigned x = coded_width; x < width; x++) {
            memcpy(row + x * step, row + (coded_width - 1) * step, step);
        }
    }
    for (unsigned y = coded_height; y < height; y++) {
        memcpy(pixels + y * width * step,
               pixels + (coded_height - 1) * width * step, width * step);
    }
}

bool ipk_jpeg_decode(const uint8_t *image, size_t length, unsigned width,
                     unsigned height, unsigned chroma_x_shift,
                     unsigned chroma_y_shift, uint8_t *output)
{
    JpegBits bits = { .position = image, .end = image + length };
    JpegScan scan = { 0 };
    const uint8_t *quant[3];
    const JpegHuffman *dc[3], *ac[3];
    int predictor[3] = { 0 };
    unsigned h_blocks = 1u << chroma_x_shift, v_blocks = 1u << chroma_y_shift;
    unsigned mcu_width = h_blocks * 8, mcu_height = v_blocks * 8;
    unsigned chroma_width = width >> chroma_x_shift;
    uint8_t *planes[] = { output, output + width * height, output + width * height + 1 };
    unsigned stride[] = { width, chroma_width * 2, chroma_width * 2 };
    unsigned coded_width, coded_height, restart_index = 0;

    if (!jpeg_read_header(&bits, &scan)) {
        return false;
    }
    coded_width = lduw_be_p(scan.frame + 3);
    coded_height = lduw_be_p(scan.frame + 1);
    if (!coded_width || !coded_height || coded_width % mcu_width ||
        coded_height % mcu_height || coded_width > width || coded_height > height) {
        return false;
    }
    for (unsigned i = 0; i < 3; i++) {
        const uint8_t *component = scan.frame + 6 + 3 * i;
        unsigned select = scan.components[2 * i + 1];
        unsigned sampling = i ? 0x11 : (h_blocks << 4) | v_blocks;
        if (component[0] != i + 1 || component[1] != sampling ||
            component[2] >= G_N_ELEMENTS(scan.quant) || (select & ~0x11) ||
            scan.components[2 * i] != i + 1) {
            return false;
        }
        quant[i] = scan.quant[component[2]];
        dc[i] = &scan.huffman[0][select >> 4];
        ac[i] = &scan.huffman[1][select & 1];
        if (!quant[i] || !dc[i]->symbols || !ac[i]->symbols) {
            return false;
        }
    }
    unsigned columns = coded_width / mcu_width;
    unsigned units = columns * (coded_height / mcu_height);
    for (unsigned unit = 0; unit < units; unit++) {
        if (scan.restart && unit && unit % scan.restart == 0) {
            if (!jpeg_marker(&bits, 0xd0 + (restart_index++ & 7))) {
                return false;
            }
            memset(predictor, 0, sizeof(predictor));
        }
        for (unsigned i = 0; i < 3; i++) {
            unsigned horizontal = i ? 1 : h_blocks, vertical = i ? 1 : v_blocks;
            unsigned x = unit % columns * horizontal * 8;
            unsigned y = unit / columns * vertical * 8;
            unsigned step = i ? 2 : 1;
            for (unsigned row = 0; row < vertical; row++) {
                for (unsigned col = 0; col < horizontal; col++) {
                    int32_t coefficient[64] = { 0 };
                    uint8_t *block = planes[i] + (y + 8 * row) * stride[i] +
                                     (x + 8 * col) * step;
                    if (!jpeg_block(&bits, dc[i], ac[i], quant[i], &predictor[i], coefficient)) {
                        return false;
                    }
                    jpeg_idct(block, stride[i], step, coefficient);
                }
            }
        }
    }
    if (!jpeg_marker(&bits, 0xd9)) {
        return false;
    }
    jpeg_pad(output, 1, width, height, coded_width, coded_height);
    jpeg_pad(planes[1], 2, chroma_width, height >> chroma_y_shift,
             coded_width >> chroma_x_shift, coded_height >> chroma_y_shift);
    return true;
}

static bool jpeg_refine(JpegBits *bits, int delta, int *coefficient)
{
    int bit = jpeg_bit(bits);
    if (bit < 0) {
        return false;
    }
    if (bit && !(*coefficient & delta)) {
        *coefficient += *coefficient < 0 ? -delta : delta;
    }
    return true;
}

static bool jpeg_decode_ac_scan(JpegBits *bits, const JpegHuffman *table,
                                const IpkJpegScan *scan, unsigned *eob_run,
                                int coefficient[64])
{
    unsigned index = scan->first;
    int delta = 1 << scan->low;

    while (index <= scan->last && !*eob_run) {
        int symbol = jpeg_symbol(bits, table), value = 0;
        if (symbol < 0) {
            return false;
        }
        unsigned zeros = symbol >> 4;
        unsigned size = symbol & 15;

        if (!size && zeros != 15) {
            unsigned extra = 0;
            for (unsigned i = 0; i < zeros; i++) {
                int bit = jpeg_bit(bits);
                if (bit < 0) {
                    return false;
                }
                extra = (extra << 1) | bit;
            }
            *eob_run = (1u << zeros) + extra;
            break;
        }
        if (!size) {
            zeros++;
        } else if (size > (scan->high ? 1 : 10) ||
                   !jpeg_value(bits, size, &value)) {
            return false;
        }
        while (index <= scan->last) {
            int *current = &coefficient[index];
            if (scan->high && *current) {
                if (!jpeg_refine(bits, delta, current)) {
                    return false;
                }
            } else if (!zeros) {
                break;
            } else if (!--zeros && !size) {
                index++;
                break;
            }
            index++;
        }
        if (zeros || (size && index > scan->last)) {
            return false;
        }
        if (size) {
            coefficient[index++] = value * delta;
        }
    }
    if (*eob_run) {
        if (scan->high) {
            for (; index <= scan->last; index++) {
                if (coefficient[index] && !jpeg_refine(bits, delta, &coefficient[index])) {
                    return false;
                }
            }
        }
        (*eob_run)--;
    }
    return true;
}

static bool jpeg_progressive_block(JpegBits *bits, const JpegHuffman *table,
                                   const IpkJpegScan *scan, int *predictor,
                                   unsigned *eob_run, uint8_t *packed)
{
    int coefficient[64];

    /* The SDK allocates 96 bytes per 64 coefficients. The workspace is
     * opaque to the driver. Keep signed 12-bit values in scan order. */
    for (unsigned i = 0; i < 64; i += 2, packed += 3) {
        coefficient[i] = sextract32(packed[0] | (packed[1] << 8), 0, 12);
        coefficient[i + 1] = sextract32((packed[1] >> 4) | (packed[2] << 4), 0, 12);
    }
    packed -= IPK_JPEG_COEFFICIENT_BYTES;

    if (scan->first) {
        if (!jpeg_decode_ac_scan(bits, table, scan, eob_run, coefficient)) {
            return false;
        }
    } else if (scan->high) {
        int bit = jpeg_bit(bits);
        if (bit < 0) {
            return false;
        }
        coefficient[0] |= bit << scan->low;
    } else {
        int size = jpeg_symbol(bits, table), difference;
        if (size < 0 || size > 11 || !jpeg_value(bits, size, &difference)) {
            return false;
        }
        *predictor += difference;
        if (*predictor < -2048 || *predictor > 2047) {
            return false;
        }
        coefficient[0] = *predictor * (1 << scan->low);
    }
    for (unsigned i = 0; i < 64; i += 2, packed += 3) {
        int a = coefficient[i], b = coefficient[i + 1];
        if (a < -2048 || a > 2047 || b < -2048 || b > 2047) {
            return false;
        }
        packed[0] = a;
        packed[1] = ((a >> 8) & 15) | ((b & 15) << 4);
        packed[2] = (b >> 4) & 255;
    }
    return true;
}

static void jpeg_progressive_output(const IpkJpegScanComponent *comp,
                                    unsigned columns, unsigned rows)
{
    for (unsigned y = 0; y < rows; y++) {
        for (unsigned x = 0; x < columns; x++) {
            unsigned stride = comp->block_stride * 8;
            const uint8_t *packed = comp->coefficients +
                (y * comp->block_stride + x) * IPK_JPEG_COEFFICIENT_BYTES;
            int32_t coefficient[64];
            for (unsigned i = 0; i < 64; i += 2, packed += 3) {
                unsigned a = ipk_jpeg_zigzag[i], b = ipk_jpeg_zigzag[i + 1];
                coefficient[a] = comp->quant[a] * sextract32(packed[0] | (packed[1] << 8), 0, 12);
                coefficient[b] = comp->quant[b] * sextract32((packed[1] >> 4) | (packed[2] << 4), 0, 12);
            }
            jpeg_idct(comp->pixels + 8 * y * stride + 8 * x, stride, 1, coefficient);
        }
    }
    jpeg_pad(comp->pixels, 1, comp->block_stride * 8, comp->block_rows * 8,
             columns * 8, rows * 8);
}

bool ipk_jpeg_decode_scan(const IpkJpegScan *scan, const uint8_t *data,
                          size_t length, size_t *consumed)
{
    JpegBits bits = { .position = data, .end = data + length };
    JpegHuffman huffman[3];
    int predictor[3] = { 0 };
    unsigned eob_run = 0, restart_index = 0;

    if (!scan->components || scan->components > 3 || !scan->columns || !scan->rows ||
        scan->first > scan->last || scan->last > 63 ||
        (!scan->first && scan->last) || (scan->first && scan->components != 1) ||
        scan->low > 13 || (scan->high && scan->high != scan->low + 1)) {
        return false;
    }
    for (unsigned i = 0; i < scan->components; i++) {
        const IpkJpegScanComponent *comp = &scan->component[i];
        unsigned length = 16;
        for (unsigned n = 0; n < 16; n++) {
            length += comp->huffman[n];
        }
        if (!(scan->high && !scan->first) &&
            (length > sizeof(comp->huffman) ||
             !jpeg_huffman_table(&huffman[i], comp->huffman, length))) {
            return false;
        }
        if (scan->columns * comp->horizontal > comp->block_stride ||
            scan->rows * comp->vertical > comp->block_rows) {
            return false;
        }
    }

    for (unsigned mcu = 0; mcu < scan->rows * scan->columns; mcu++) {
        if (scan->restart && mcu && mcu % scan->restart == 0) {
            if (eob_run || !jpeg_marker(&bits, 0xd0 + (restart_index++ & 7))) {
                return false;
            }
            memset(predictor, 0, sizeof(predictor));
        }
        for (unsigned i = 0; i < scan->components; i++) {
            const IpkJpegScanComponent *comp = &scan->component[i];
            unsigned x = mcu % scan->columns * comp->horizontal;
            unsigned y = mcu / scan->columns * comp->vertical;
            for (unsigned row = 0; row < comp->vertical; row++) {
                for (unsigned col = 0; col < comp->horizontal; col++) {
                    uint8_t *block = comp->coefficients +
                        ((y + row) * comp->block_stride + x + col) * IPK_JPEG_COEFFICIENT_BYTES;
                    if (!jpeg_progressive_block(&bits, &huffman[i], scan,
                                                &predictor[i], &eob_run, block)) {
                        return false;
                    }
                }
            }
        }
    }
    if (eob_run) {
        return false;
    }
    for (unsigned i = 0; i < scan->components; i++) {
        const IpkJpegScanComponent *comp = &scan->component[i];
        if (comp->pixels) {
            jpeg_progressive_output(comp, scan->columns * comp->horizontal,
                                    scan->rows * comp->vertical);
        }
    }
    *consumed = bits.position - data;
    return true;
}
