/*
 * Mali Utgard vertex command list and scalar shader execution.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include <math.h>
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/log.h"
#include "fpu/softfloat.h"
#include "ipk-mali.h"

enum {
    VS_MAX_SLOTS = 16,
    VS_MAX_BUNDLES = 512,
    VS_LOAD_SLOTS = 512,
    VS_MAX_WORK = 4 * 1024 * 1024,
    VS_SHADER_INFO = 0x10000040,
    VS_COUNTS = 0x10000042,
    VS_ATTRIBUTES = 0x20000000,
    VS_VARYINGS = 0x20000008,
    VS_POSITION_FORMAT = 0x20,
    VS_DISABLED_FORMAT = 0x3f,
    VS_ACC0 = 0, VS_ACC1, VS_MUL0, VS_MUL1, VS_PASS, VS_UNUSED, VS_COMPLEX,
    VS_NRESULTS,
};

typedef struct VsBuffer {
    uint32_t base, format;
} VsBuffer;

typedef struct VsDraw {
    hwaddr attributes, varyings, uniforms, program;
    unsigned bounds[2], uniform_bytes, program_bytes, bundles;
} VsDraw;

typedef struct VsVertex {
    float reg[VS_MAX_SLOTS][4], varying[VS_MAX_SLOTS][4];
    uint8_t written[VS_MAX_SLOTS];
    unsigned address[4];
    float port0[4], old_port0[4], uniform[4];
    float prev[VS_NRESULTS], prev2[VS_NRESULTS];
} VsVertex;

static unsigned vs_bits(const uint8_t *bundle, unsigned bit, unsigned width)
{
    const unsigned start = bit / 8;

    return extract32(bundle[start] | (bundle[start + 1] << 8),
                     bit % 8, width);
}

static float vs_operand(const VsVertex *v, unsigned source, float identity)
{
    static const unsigned back2[] = { VS_PASS, VS_ACC0, VS_ACC1, VS_MUL0, VS_MUL1 };

    switch (source) {
    case 0 ... 3:
        return v->port0[source];
    case 12 ... 15:
        return v->uniform[source - 12];
    case 16 ... 20:
        return v->prev[source - 16];
    case 22:
        return isnan(identity) ? v->prev[VS_COMPLEX] : identity;
    case 23 ... 27:
        return v->prev2[back2[source - 23]];
    case 28 ... 31:
        return v->old_port0[source - 28];
    default:
        return 0;
    }
}

static float vs_source(const VsVertex *v, const uint8_t *bundle,
                       unsigned field, unsigned reg1, float identity)
{
    unsigned code = vs_bits(bundle, field, 5);

    if (code >= 4 && code < 8) {
        return v->reg[reg1][code - 4];
    }
    return vs_operand(v, code, identity);
}

static float vs_accumulate(unsigned op, float a, float b)
{
    switch (op) {
    case 0: return a + b;
    case 1: return floorf(a);
    case 2: return a > 0 ? 1 : a < 0 ? -1 : 0;
    case 4: return a >= b;
    case 5: return a < b;
    case 6: return fminf(a, b);
    case 7: return fmaxf(a, b);
    default: g_assert_not_reached();
    }
}

static MaliJobResult vs_execute(MaliMmu *mmu, const uint8_t *b, VsVertex *v,
                                 hwaddr uniforms)
{
    unsigned reg1 = vs_bits(b, 63, 4);
    unsigned acc = vs_bits(b, 83, 3), mul = vs_bits(b, 100, 3);
    unsigned complex_op = vs_bits(b, 86, 4), pass_op = vs_bits(b, 103, 3);
    float result[VS_NRESULTS] = { 0 };
    float m[4], a[4], complex_input, pass_input;

    if (vs_bits(b, 69, 1) || acc == 3 ||
        (pass_op != 2 && pass_op != 4 && pass_op != 5 && pass_op != 6)) {
        return MALI_JOB_INVALID;
    }
    for (unsigned i = 0; i < 4; i++) {
        /* The complex ALU also supplies a multiplier operand in wide ops. */
        m[i] = vs_source(v, b, 5 * i, reg1, (i & 1) && mul == 0 ? 1 : NAN);
        a[i] = vs_source(v, b, 22 + 5 * i, reg1,
                         (i & 1) && vs_bits(b, 42 + i, 1) ? 0 : NAN);
        if (vs_bits(b, 42 + i, 1)) {
            a[i] = -a[i];
        }
    }
    result[VS_ACC0] = vs_accumulate(acc, a[0], a[1]);
    result[VS_ACC1] = vs_accumulate(acc, a[2], a[3]);
    switch (mul) {
    case 0:
        result[VS_MUL0] = m[0] * m[1];
        result[VS_MUL1] = m[2] * m[3];
        break;
    case 1:
        /* Model the lookup at full precision before its refinement. */
        result[VS_MUL0] = result[VS_MUL1] = m[0];
        break;
    case 3:
        result[VS_MUL0] = m[0];
        result[VS_MUL1] = m[2] * m[3];
        break;
    case 4:
        result[VS_MUL0] = result[VS_MUL1] = m[1] != 0 ? m[0] : m[2];
        break;
    default:
        return MALI_JOB_INVALID;
    }
    if (vs_bits(b, 20, 1)) {
        result[VS_MUL0] = -result[VS_MUL0];
    }
    if (vs_bits(b, 21, 1)) {
        result[VS_MUL1] = -result[VS_MUL1];
    }
    complex_input = vs_source(v, b, 106, reg1, NAN);
    switch (complex_op) {
    case 0: break;
    case 2: result[VS_COMPLEX] = exp2f(complex_input); break;
    case 3: result[VS_COMPLEX] = log2f(complex_input); break;
    case 4: result[VS_COMPLEX] = 1 / sqrtf(complex_input); break;
    case 5: result[VS_COMPLEX] = 1 / complex_input; break;
    case 9: result[VS_COMPLEX] = complex_input; break;
    case 12 ... 15:
        if (!isfinite(complex_input)) {
            return MALI_JOB_INVALID;
        }
        v->address[complex_op - 12] =
            (int)fmodf(complex_input, VS_LOAD_SLOTS) & (VS_LOAD_SLOTS - 1);
        result[VS_COMPLEX] = complex_input;
        break;
    default: return MALI_JOB_INVALID;
    }
    pass_input = vs_source(v, b, 111, reg1, NAN);
    result[VS_PASS] = pass_input;
    if (pass_op == 6) {
        /* Mali's two compilers supply the clamp limits in different orders. */
        float lo = fminf(v->uniform[0], v->uniform[1]);
        float hi = fmaxf(v->uniform[0], v->uniform[1]);

        result[VS_PASS] = fmaxf(fminf(pass_input, hi), lo);
    }
    for (unsigned i = 0; i < 4; i++) {
        unsigned src = vs_bits(b, 71 + 3 * i, 3);
        unsigned slot = vs_bits(b, i < 2 ? 90 : 95, 4);

        if (src == 7) {
            continue;
        }
        if (src == VS_UNUSED) {
            return MALI_JOB_INVALID;
        }
        if (vs_bits(b, i < 2 ? 67 : 68, 1)) {
            uint8_t data[4];

            if (!uniforms) {
                return MALI_JOB_INVALID;
            }
            stl_le_p(data, mali_float_bits(result[src]));
            if (!mali_access(mmu, uniforms + 16 * v->address[0] + 4 * i,
                             data, sizeof(data), true)) {
                return MALI_JOB_BUS_ERROR;
            }
        } else if (vs_bits(b, i < 2 ? 94 : 99, 1)) {
            v->varying[slot][i] = result[src];
            v->written[slot] |= BIT(i);
        } else {
            v->reg[slot][i] = result[src];
        }
    }
    memcpy(v->prev2, v->prev, sizeof(v->prev));
    memcpy(v->prev, result, sizeof(result));
    return MALI_JOB_DONE;
}

static MaliJobResult vs_load(MaliMmu *mmu, const uint8_t *bundle, VsVertex *v,
                              hwaddr uniforms)
{
    static const unsigned fields[] = { 0, 5, 10, 15, 22, 27, 32, 37, 106, 111 };
    unsigned off = vs_bits(bundle, 55, 3), slot = vs_bits(bundle, 46, 9);
    bool used = vs_bits(bundle, 103, 3) == 6;
    uint8_t data[16];

    for (unsigned i = 0; i < ARRAY_SIZE(fields); i++) {
        unsigned source = vs_bits(bundle, fields[i], 5);

        if (source >= 9 && source <= 11) {
            return MALI_JOB_INVALID;
        }
        used |= source >= 12 && source <= 15;
    }
    if (!used) {
        return MALI_JOB_DONE;
    }
    if (!uniforms || (off != 7 && (off < 1 || off > 3))) {
        return MALI_JOB_INVALID;
    }
    if (off != 7) {
        slot = (slot + v->address[off]) & (VS_LOAD_SLOTS - 1);
    }
    if (!mali_access(mmu, uniforms + 16 * slot, data, sizeof(data), false)) {
        return MALI_JOB_BUS_ERROR;
    }
    for (unsigned i = 0; i < 4; i++) {
        v->uniform[i] = mali_float(ldl_le_p(data + 4 * i));
    }
    return MALI_JOB_DONE;
}

static MaliJobResult vs_attributes(MaliMmu *mmu, VsBuffer buffer,
                                   unsigned index, float *dest)
{
    unsigned channels = (buffer.format & 3) + 1;
    unsigned type = extract32(buffer.format, 2, 6);
    unsigned stride = buffer.format >> 11;
    unsigned bytes = type == 3 ? 2 : 4;
    uint8_t data[16];
    float_status fp = { 0 };

    if (type != 0 && type != 3) {
        qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex attribute "
                      "format %08x\n", buffer.format);
        return MALI_JOB_INVALID;
    }
    if (!mali_access(mmu, buffer.base + (hwaddr)index * stride,
                     data, channels * bytes, false)) {
        return MALI_JOB_BUS_ERROR;
    }
    for (unsigned i = 0; i < channels; i++) {
        uint32_t bits = bytes == 4 ? ldl_le_p(data + 4 * i) :
            float32_val(float16_to_float32(lduw_le_p(data + 2 * i), true, &fp));

        dest[i] = mali_float(bits);
    }
    for (unsigned i = channels; i < 4; i++) {
        dest[i] = i == 3;
    }
    return MALI_JOB_DONE;
}

static MaliJobResult vs_exports(MaliMmu *mmu, const VsVertex *v,
                                const VsBuffer *buffers, unsigned count,
                                unsigned index)
{
    float_status fp = { 0 };

    for (unsigned slot = 0; slot < VS_MAX_SLOTS; slot++) {
        if (!v->written[slot]) {
            continue;
        }
        if (slot >= count) {
            qemu_log_mask(LOG_UNIMP, "ipk-mali: vertex varying slot %u has "
                          "only %u descriptors\n", slot, count);
            return MALI_JOB_INVALID;
        }
        unsigned fmt = buffers[slot].format;
        if ((fmt & 63) == VS_DISABLED_FORMAT) {
            continue;
        }
        bool position = (fmt & 63) == VS_POSITION_FORMAT;
        unsigned lanes = position ? 4 : (fmt & 3) + 1;
        unsigned bytes = (fmt & 0x0c) == 0x0c ? 2 : 4;
        hwaddr base = buffers[slot].base + (hwaddr)index * (fmt >> 11);

        for (unsigned i = 0; i < lanes; i++) {
            uint8_t data[4];
            uint32_t value = mali_float_bits(v->varying[slot][i]);

            if (!(v->written[slot] & BIT(i))) {
                continue;
            }
            if (bytes == 2) {
                stw_le_p(data, float16_val(float32_to_float16(value, true, &fp)));
            } else {
                stl_le_p(data, value);
            }
            if (!mali_access(mmu, base + bytes * i, data, bytes, true)) {
                return MALI_JOB_BUS_ERROR;
            }
        }
    }
    return MALI_JOB_DONE;
}

static bool vs_buffers(MaliMmu *mmu, hwaddr address, unsigned count,
                        VsBuffer *buffers)
{
    uint8_t bytes[8 * VS_MAX_SLOTS];

    if (!mali_access(mmu, address, bytes, count * 8, false)) {
        return false;
    }
    for (unsigned i = 0; i < count; i++) {
        buffers[i].base = ldl_le_p(bytes + i * 8);
        buffers[i].format = ldl_le_p(bytes + i * 8 + 4);
    }
    return true;
}

static MaliJobResult vs_draw(MaliMmu *mmu, const VsDraw *draw, unsigned count,
                             unsigned *budget)
{
    VsBuffer attributes[VS_MAX_SLOTS], varyings[VS_MAX_SLOTS];
    uint8_t program[16 * VS_MAX_BUNDLES];

    if (!count || !draw->bundles || draw->bundles > VS_MAX_BUNDLES ||
        draw->bundles * 16 > draw->program_bytes || !draw->bounds[0] ||
        !draw->bounds[1] || draw->uniform_bytes > VS_LOAD_SLOTS * 16 ||
        count > *budget / draw->bundles) {
        qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex draw "
                      "(vertices %u bundles %u program %u uniform %u slots %u/%u)\n",
                      count, draw->bundles, draw->program_bytes, draw->uniform_bytes,
                      draw->bounds[0], draw->bounds[1]);
        return MALI_JOB_INVALID;
    }
    *budget -= count * draw->bundles;
    if (!vs_buffers(mmu, draw->attributes, draw->bounds[0], attributes) ||
        !vs_buffers(mmu, draw->varyings, draw->bounds[1], varyings) ||
        !mali_access(mmu, draw->program, program, draw->bundles * 16, false)) {
        return MALI_JOB_BUS_ERROR;
    }
    for (unsigned index = 0; index < count; index++) {
        VsVertex v = { 0 };

        for (unsigned i = 0; i < draw->bundles; i++) {
            const uint8_t *b = program + 16 * i;
            unsigned slot = vs_bits(b, 58, 4);
            MaliJobResult result = vs_load(mmu, b, &v, draw->uniforms);

            if (result != MALI_JOB_DONE) {
                if (result == MALI_JOB_INVALID) {
                    qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex operands "
                                  "at shader 0x%" HWADDR_PRIx " bundle %u\n",
                                  draw->program, i);
                }
                return result;
            }
            memcpy(v.old_port0, v.port0, sizeof(v.port0));
            if (vs_bits(b, 62, 1)) {
                if (slot >= draw->bounds[0]) {
                    qemu_log_mask(LOG_UNIMP, "ipk-mali: vertex attribute slot %u "
                                  "has only %u descriptors\n", slot, draw->bounds[0]);
                    return MALI_JOB_INVALID;
                }
                result = vs_attributes(mmu, attributes[slot], index, v.port0);
                if (result != MALI_JOB_DONE) {
                    return result;
                }
            } else {
                memcpy(v.port0, v.reg[slot], sizeof(v.port0));
            }
            result = vs_execute(mmu, b, &v, draw->uniforms);
            if (result != MALI_JOB_DONE) {
                if (result == MALI_JOB_INVALID) {
                    qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex bundle %u "
                                  "at shader 0x%" HWADDR_PRIx " "
                                  "(%08x %08x %08x %08x)\n", i, draw->program,
                                  ldl_le_p(b), ldl_le_p(b + 4),
                                  ldl_le_p(b + 8), ldl_le_p(b + 12));
                }
                return result;
            }
        }
        MaliJobResult exported = vs_exports(mmu, &v, varyings, draw->bounds[1], index);

        if (exported != MALI_JOB_DONE) {
            return exported;
        }
    }
    return MALI_JOB_DONE;
}

MaliJobResult mali_vertex_list(MaliMmu *mmu, hwaddr start, hwaddr end)
{
    VsDraw draw = { 0 };
    unsigned budget = VS_MAX_WORK;
    hwaddr pc = start;

    if ((start & 7) || (end & 7)) {
        qemu_log_mask(LOG_UNIMP, "ipk-mali: invalid vertex list bounds "
                      "0x%" HWADDR_PRIx "..0x%" HWADDR_PRIx "\n", start, end);
        return MALI_JOB_INVALID;
    }
    for (unsigned commands = 0; pc != end && commands < MALI_GP_MAX_COMMANDS;
         commands++) {
        uint8_t entry[8];
        uint32_t arg, op;

        if (!mali_access(mmu, pc, entry, sizeof(entry), false)) {
            return MALI_JOB_BUS_ERROR;
        }
        arg = ldl_le_p(entry);
        op = ldl_le_p(entry + 4);
        pc += sizeof(entry);
        if (op == MALI_GP_JUMP && !(arg & 7)) {
            pc = arg;
            continue;
        }
        switch (op >> 28) {
        case 0: {
            unsigned count = ((op & 0xffff) << 8) | (arg >> 24);
            MaliJobResult result = vs_draw(mmu, &draw, count, &budget);

            if (result != MALI_JOB_DONE) {
                return result;
            }
            break;
        }
        case 1:
            if (op == VS_SHADER_INFO) {
                draw.bundles = extract32(arg, 10, 9) + 1;
            } else if (op == VS_COUNTS) {
                draw.bounds[0] = extract32(arg, 24, 4) + 1;
                draw.bounds[1] = extract32(arg, 8, 4) + 1;
            } else if (op != 0x10000041) {
                qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex command "
                              "%08x %08x\n", arg, op);
                return MALI_JOB_INVALID;
            }
            break;
        case 2:
            if ((op & 0xf001ffff) == VS_ATTRIBUTES) {
                draw.attributes = arg;
            } else if ((op & 0xf001ffff) == VS_VARYINGS) {
                draw.varyings = arg;
            } else {
                qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex descriptor "
                              "command %08x %08x\n", arg, op);
                return MALI_JOB_INVALID;
            }
            break;
        case 3:
            draw.uniforms = arg;
            draw.uniform_bytes = extract32(op, 12, 16);
            break;
        case 4:
            draw.program = arg;
            draw.program_bytes = extract32(op, 12, 16);
            break;
        case 5:
        case 6:
            /* The GP runs the two lists in order, satisfying the semaphores. */
            break;
        default:
            qemu_log_mask(LOG_UNIMP, "ipk-mali: unsupported vertex command "
                          "%08x %08x\n", arg, op);
            return MALI_JOB_INVALID;
        }
    }
    return pc == end ? MALI_JOB_DONE : MALI_JOB_INVALID;
}
