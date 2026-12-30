/*
 * ARK1668E I2S1 serial audio and DMA interface.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "audio/audio.h"
#include "exec/address-spaces.h"
#include "qapi/error.h"
#include "hw/clock.h"
#include "hw/irq.h"
#include "hw/qdev-clock.h"
#include "hw/qdev-properties.h"
#include "hw/sysbus.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/fifo8.h"
#include "qemu/fifo32.h"
#include "qemu/host-utils.h"
#include "qemu/module.h"
#include "qemu/timer.h"
#include "ipk-axi-dmac.h"
#include "ipk-i2s.h"

OBJECT_DECLARE_SIMPLE_TYPE(IpkI2s, IPK_I2S)

enum {
    SACR0 = 0x00,
    SACR1 = 0x04,
    SASR0 = 0x0c,
    SAIMR = 0x14,
    SAICR = 0x18,
    SADR = 0x80,
    ENB = 1 << 0,
    TDMAEN = 1 << 3,
    RESET = 1 << 4,
    RDMAEN = 1 << 6,
    MODE_32BIT = 1 << 22,
    MONO = 1 << 23,
    DREC = 1 << 0,
    DRPL = 1 << 1,
    TNF = 1 << 0,
    RNE = 1 << 1,
    BUSY = 1 << 2,
    TFS = 1 << 3,
    RFS = 1 << 4,
    TUR = 1 << 5,
    ROR = 1 << 6,
    AUDIO_CFG3 = 0xe490024c,
    AUDIO_CFG4 = 0xe4900250,
    NCO_FRAME_RATIO = 512,
    FIFO_WORDS = 32,
    PCM_BATCH_FRAMES = 16,
    MAX_ELAPSED_FRAMES = 4096,
    PCM_FRAME_BYTES = 4,
    SPEAKER_POWER_DOWN = 1 << 9,
};

typedef struct IpkI2sPacer {
    int64_t updated_at;
    uint64_t phase;
    unsigned frames;
} IpkI2sPacer;

struct IpkI2s {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq, tx_dma, rx_dma;
    DeviceState *dmac;
    Clock *nco_parent;
    QEMUTimer *tick, *rx_tick;
    Fifo32 tx, rx;
    Fifo8 pcm;
    char *rx_path;
    FILE *rx_file;
    QEMUSoundCard card;
    SWVoiceOut *out;
    uint32_t regs[SADR / 4];
    uint32_t flags;
    unsigned host_rate;
    uint32_t nco;
    /* LRCK is parent_hz * step / (modulo * 512). Pace the wire in ns. */
    uint64_t wire_step, wire_period;
    IpkI2sPacer tx_pacer, rx_pacer;
    bool tx_clocking, rx_clocking;
};

static bool i2s_playing(const IpkI2s *s)
{
    return (s->regs[SACR0 / 4] & (ENB | MODE_32BIT)) == ENB &&
           !(s->regs[SACR1 / 4] & DRPL);
}

static bool i2s_recording(const IpkI2s *s)
{
    return (s->regs[SACR0 / 4] & (ENB | MODE_32BIT | MONO)) == ENB &&
           !(s->regs[SACR1 / 4] & DREC);
}

static uint32_t i2s_status(IpkI2s *s)
{
    unsigned tx = fifo32_num_used(&s->tx);
    unsigned rx = fifo32_num_used(&s->rx);
    unsigned tx_threshold = extract32(s->regs[SACR0 / 4], 8, 5);
    unsigned rx_threshold = extract32(s->regs[SACR0 / 4], 16, 5);
    uint32_t status = s->flags | (tx << 8) | (rx << 16);

    if (tx < FIFO_WORDS) {
        status |= TNF;
    }
    if (tx <= tx_threshold) {
        status |= TFS;
    }
    if (rx) {
        status |= RNE;
        if (rx >= rx_threshold) {
            status |= RFS;
        }
    }
    if (i2s_playing(s) || i2s_recording(s)) {
        status |= BUSY;
    }
    return status;
}

static void i2s_update(IpkI2s *s)
{
    uint32_t status = i2s_status(s);

    qemu_set_irq(s->irq, status & s->regs[SAIMR / 4]);
    qemu_set_irq(s->tx_dma, i2s_playing(s) && (status & TFS) &&
                 (s->regs[SACR0 / 4] & TDMAEN));
    qemu_set_irq(s->rx_dma, i2s_recording(s) && (status & RFS) &&
                 (s->regs[SACR0 / 4] & RDMAEN));
}

static unsigned i2s_host_rate(uint32_t parent_hz, uint32_t nco)
{
    static const unsigned rates[] = {
        8000, 11025, 16000, 22050, 32000, 44100, 48000,
        64000, 88200, 96000, 176400, 192000,
    };
    unsigned step = nco >> 16;
    unsigned divisor = nco & 0xffff;
    uint64_t rate;

    /* Recover the nominal ALSA rate from the driver's truncated divisor. */
    if (step == NCO_FRAME_RATIO && divisor) {
        for (unsigned i = 0; i < ARRAY_SIZE(rates); i++) {
            if (divisor == parent_hz / rates[i]) {
                return rates[i];
            }
        }
    }
    rate = divisor ? muldiv64(parent_hz, step, divisor * NCO_FRAME_RATIO) : 0;
    return rate >= 8000 && rate <= 192000 ? rate : 0;
}

static void i2s_host_write(void *opaque, int available)
{
    IpkI2s *s = opaque;

    while (available >= PCM_FRAME_BYTES && !fifo8_is_empty(&s->pcm)) {
        unsigned length, written;
        const uint8_t *data = fifo8_peek_bufptr(&s->pcm,
            MIN(available, fifo8_num_used(&s->pcm)), &length);

        length = QEMU_ALIGN_DOWN(length, PCM_FRAME_BYTES);
        if (!length) {
            break;
        }
        written = AUD_write(s->out, (void *)data, length);
        fifo8_drop(&s->pcm, written);
        available -= written;
        if (written < length) {
            break;
        }
    }
}

static unsigned i2s_frames_in_fifo(IpkI2s *s)
{
    return fifo32_num_used(&s->tx) * ((s->regs[SACR0 / 4] & MONO) ? 2 : 1);
}

static void i2s_emit(IpkI2s *s, unsigned frames)
{
    bool mono = s->regs[SACR0 / 4] & MONO;
    uint32_t dac = ldl_le_phys(&address_space_memory, AUDIO_CFG3);
    uint32_t speaker = ldl_le_phys(&address_space_memory, AUDIO_CFG4);
    unsigned left = extract32(dac, 6, 6);
    unsigned right = extract32(dac, 0, 6);
    uint8_t pcm[PCM_BATCH_FRAMES * PCM_FRAME_BYTES];
    unsigned length = 0;

    if (speaker & SPEAKER_POWER_DOWN) {
        left = right = 0;
    }
    /* Use linear gain for the DAC codes until the analog response is known. */
    for (unsigned i = 0; i < frames; i += mono ? 2 : 1) {
        uint32_t word = fifo32_pop(&s->tx);
        int low = (int16_t)word;
        int high = (int16_t)(word >> 16);

        stw_le_p(pcm + length, low * (int)left / 63);
        stw_le_p(pcm + length + 2, (mono ? low : high) * (int)right / 63);
        length += PCM_FRAME_BYTES;
        if (mono) {
            stw_le_p(pcm + length, high * (int)left / 63);
            stw_le_p(pcm + length + 2, high * (int)right / 63);
            length += PCM_FRAME_BYTES;
        }
    }
    if (s->out && s->host_rate && fifo8_num_free(&s->pcm) >= length) {
        fifo8_push_all(&s->pcm, pcm, length);
    }
    i2s_update(s);
}

static void i2s_advance_pacer(IpkI2s *s, IpkI2sPacer *pacer, int64_t now)
{
    uint64_t elapsed = now - pacer->updated_at;
    uint64_t low, high;

    pacer->updated_at = now;
    if (!elapsed || !s->wire_step) {
        return;
    }
    mulu64(&low, &high, elapsed, s->wire_step);
    low += pacer->phase;
    high += low < pacer->phase;
    pacer->phase = divu128(&low, &high, s->wire_period);
    pacer->frames += high ? MAX_ELAPSED_FRAMES - pacer->frames :
        MIN(low, MAX_ELAPSED_FRAMES - pacer->frames);
}

static void i2s_tick(void *opaque)
{
    IpkI2s *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    unsigned remaining;

    i2s_advance_pacer(s, &s->tx_pacer, now);
    remaining = s->tx_pacer.frames;
    if (s->regs[SACR0 / 4] & MONO) {
        remaining &= ~1u;
    }
    s->tx_pacer.frames -= remaining;
    while (remaining) {
        unsigned batch = MIN(remaining, PCM_BATCH_FRAMES);

        /*
         * Virtual timers can be delivered after several FIFO lengths have
         * elapsed. Let DMA refill between groups of samples clocked out.
         * This runs outside the I2S MMIO handlers, which use deferred DMA.
         */
        if (s->dmac && (s->regs[SACR0 / 4] & TDMAEN) &&
            (i2s_status(s) & TFS)) {
            ipk_axi_dmac_service(s->dmac);
        }
        batch = MIN(batch, i2s_frames_in_fifo(s));
        if (!batch) {
            s->tx_clocking = false;
            s->flags |= TUR;
            i2s_update(s);
            return;
        }
        i2s_emit(s, batch);
        remaining -= batch;
    }
    if (s->wire_step) {
        timer_mod_ns(s->tick, now + SCALE_MS);
    }
}

static void i2s_rx_tick(void *opaque)
{
    IpkI2s *s = opaque;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    unsigned remaining;

    i2s_advance_pacer(s, &s->rx_pacer, now);
    remaining = s->rx_pacer.frames;
    s->rx_pacer.frames = 0;
    while (remaining) {
        uint8_t pcm[PCM_BATCH_FRAMES * PCM_FRAME_BYTES] = { 0 };
        unsigned batch = MIN(remaining, PCM_BATCH_FRAMES);
        unsigned accepted = MIN(batch, fifo32_num_free(&s->rx));

        if (s->rx_file) {
            fread(pcm, PCM_FRAME_BYTES, batch, s->rx_file);
        }
        for (unsigned i = 0; i < accepted; i++) {
            fifo32_push(&s->rx, ldl_le_p(pcm + i * PCM_FRAME_BYTES));
        }
        if (accepted < batch) {
            s->flags |= ROR;
        }
        i2s_update(s);
        /* Drain before clocking the next batch, as for transmit DMA. */
        if (s->dmac && (s->regs[SACR0 / 4] & RDMAEN) &&
            (i2s_status(s) & RFS)) {
            ipk_axi_dmac_service(s->dmac);
        }
        remaining -= batch;
    }
    if (s->wire_step) {
        timer_mod_ns(s->rx_tick, now + SCALE_MS);
    }
}

static void i2s_start_tx(IpkI2s *s)
{
    if (s->tx_clocking || !s->wire_step || !i2s_playing(s) ||
        fifo32_is_empty(&s->tx)) {
        return;
    }
    s->tx_pacer = (IpkI2sPacer) {
        .updated_at = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL),
    };
    s->tx_clocking = true;
    timer_mod_ns(s->tick, s->tx_pacer.updated_at + SCALE_MS);
}

static void i2s_retime(QEMUTimer *timer, const IpkI2sPacer *pacer,
                       bool clock_running, int64_t now)
{
    if (pacer->frames) {
        /* Finish frames clocked by the previous source outside the MMIO handler. */
        timer_mod_ns(timer, now);
    } else if (clock_running) {
        timer_mod_ns(timer, now + SCALE_MS);
    } else {
        timer_del(timer);
    }
}

static void i2s_sync(IpkI2s *s, uint32_t nco)
{
    uint32_t parent_hz = clock_get_hz(s->nco_parent);
    unsigned divisor = nco & 0xffff;
    uint64_t wire_step = divisor ? (uint64_t)parent_hz * (nco >> 16) : 0;
    bool retime = wire_step != s->wire_step || nco != s->nco;
    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

    if (retime) {
        if (s->tx_clocking) {
            i2s_advance_pacer(s, &s->tx_pacer, now);
        }
        if (s->rx_clocking) {
            i2s_advance_pacer(s, &s->rx_pacer, now);
        }
        if (nco != s->nco) {
            /* Start the new divisor at a fresh phase after accounting for whole frames. */
            s->tx_pacer.phase = 0;
            s->rx_pacer.phase = 0;
        }
        s->nco = nco;
        s->wire_step = wire_step;
        s->wire_period = (uint64_t)divisor * NCO_FRAME_RATIO * NANOSECONDS_PER_SECOND;
    }

    if (i2s_playing(s)) {
        /* Let frames already clocked out drain through an inactive PLL. */
        unsigned rate = parent_hz ? i2s_host_rate(parent_hz, nco) : s->host_rate;

        if (rate && rate != s->host_rate) {
            audsettings settings = {
                .freq = rate,
                .nchannels = 2,
                .fmt = AUDIO_FORMAT_S16,
                .endianness = 0,
            };

            fifo8_reset(&s->pcm);
            s->out = AUD_open_out(&s->card, s->out, TYPE_IPK_I2S, s,
                                  i2s_host_write, &settings);
        }
        s->host_rate = rate;
        if (s->out) {
            AUD_set_active_out(s->out, rate != 0);
        }
        if (retime && s->tx_clocking) {
            i2s_retime(s->tick, &s->tx_pacer, s->wire_step != 0, now);
        }
        i2s_start_tx(s);
    } else {
        timer_del(s->tick);
        s->tx_clocking = false;
        if (s->out) {
            AUD_set_active_out(s->out, false);
        }
    }
    if (!i2s_recording(s)) {
        timer_del(s->rx_tick);
        s->rx_clocking = false;
    } else if (!s->rx_clocking) {
        if (s->rx_file) {
            rewind(s->rx_file);
        }
        s->rx_pacer = (IpkI2sPacer) { .updated_at = now };
        s->rx_clocking = true;
        i2s_retime(s->rx_tick, &s->rx_pacer, s->wire_step != 0, now);
    } else if (retime) {
        i2s_retime(s->rx_tick, &s->rx_pacer, s->wire_step != 0, now);
    }
    i2s_update(s);
}

static void i2s_clock_changed(void *opaque, ClockEvent event)
{
    IpkI2s *s = opaque;

    i2s_sync(s, s->nco);
}

void ipk_i2s_set_nco(DeviceState *dev, uint32_t nco)
{
    IpkI2s *s = IPK_I2S(dev);

    if (nco != s->nco) {
        i2s_sync(s, nco);
    }
}

static void i2s_clear(IpkI2s *s)
{
    memset(s->regs, 0, sizeof(s->regs));
    s->regs[SACR1 / 4] = DRPL | DREC;
    s->flags = 0;
    fifo32_reset(&s->tx);
    fifo32_reset(&s->rx);
    fifo8_reset(&s->pcm);
    i2s_sync(s, s->nco);
}

static uint64_t i2s_read(void *opaque, hwaddr reg, unsigned size)
{
    IpkI2s *s = opaque;

    if (reg == SASR0) {
        return i2s_status(s);
    }
    if (reg == SADR && !fifo32_is_empty(&s->rx)) {
        uint32_t word = fifo32_pop(&s->rx);

        i2s_update(s);
        return word;
    }
    return reg < SADR ? s->regs[reg / 4] : 0;
}

static void i2s_write(void *opaque, hwaddr reg, uint64_t value, unsigned size)
{
    IpkI2s *s = opaque;

    switch (reg) {
    case SACR0:
        if (value & RESET) {
            i2s_clear(s);
        }
        s->regs[reg / 4] = value & ~RESET;
        i2s_sync(s, s->nco);
        break;
    case SACR1:
        s->regs[reg / 4] = value;
        i2s_sync(s, s->nco);
        break;
    case SASR0:
        break;
    case SAICR:
        s->flags &= ~value;
        i2s_update(s);
        break;
    case SAIMR:
        s->regs[reg / 4] = value;
        i2s_update(s);
        break;
    case SADR:
        if (!fifo32_is_full(&s->tx)) {
            fifo32_push(&s->tx, value);
        }
        i2s_start_tx(s);
        i2s_update(s);
        break;
    default:
        if (reg < SADR) {
            s->regs[reg / 4] = value;
        }
        break;
    }
}

static const MemoryRegionOps i2s_ops = {
    .read = i2s_read,
    .write = i2s_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void i2s_realize(DeviceState *dev, Error **errp)
{
    IpkI2s *s = IPK_I2S(dev);
    Error *err = NULL;

    if (s->rx_path) {
        s->rx_file = fopen(s->rx_path, "rb");
        if (!s->rx_file) {
            error_setg_errno(errp, errno, "cannot open I2S input '%s'", s->rx_path);
            return;
        }
    }
    AUD_register_card(TYPE_IPK_I2S, &s->card, &err);
    if (err) {
        g_clear_pointer(&s->rx_file, fclose);
        error_propagate(errp, err);
    }
}

static void i2s_unrealize(DeviceState *dev)
{
    IpkI2s *s = IPK_I2S(dev);

    timer_del(s->tick);
    timer_del(s->rx_tick);
    g_clear_pointer(&s->rx_file, fclose);
    AUD_close_out(&s->card, s->out);
    AUD_remove_card(&s->card);
}

static void i2s_reset(DeviceState *dev)
{
    i2s_clear(IPK_I2S(dev));
}

static void i2s_init(Object *obj)
{
    IpkI2s *s = IPK_I2S(obj);
    SysBusDevice *bus = SYS_BUS_DEVICE(obj);

    s->tick = timer_new_ns(QEMU_CLOCK_VIRTUAL, i2s_tick, s);
    s->rx_tick = timer_new_ns(QEMU_CLOCK_VIRTUAL, i2s_rx_tick, s);
    s->nco_parent = qdev_init_clock_in(DEVICE(obj), "nco-parent", i2s_clock_changed,
                                      s, ClockUpdate);
    fifo32_create(&s->tx, FIFO_WORDS);
    fifo32_create(&s->rx, FIFO_WORDS);
    fifo8_create(&s->pcm, 2048 * PCM_FRAME_BYTES);
    memory_region_init_io(&s->io, obj, &i2s_ops, s, TYPE_IPK_I2S, 0x1000);
    sysbus_init_mmio(bus, &s->io);
    sysbus_init_irq(bus, &s->irq);
    qdev_init_gpio_out_named(DEVICE(obj), &s->tx_dma, "tx-dma", 1);
    qdev_init_gpio_out_named(DEVICE(obj), &s->rx_dma, "rx-dma", 1);
}

static void i2s_finalize(Object *obj)
{
    IpkI2s *s = IPK_I2S(obj);

    timer_free(s->tick);
    timer_free(s->rx_tick);
    fifo32_destroy(&s->tx);
    fifo32_destroy(&s->rx);
    fifo8_destroy(&s->pcm);
}

static const Property i2s_properties[] = {
    DEFINE_PROP_LINK("dmac", IpkI2s, dmac, TYPE_IPK_AXI_DMAC, DeviceState *),
    DEFINE_PROP_STRING("input-file", IpkI2s, rx_path),
};

static void i2s_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = i2s_realize;
    dc->unrealize = i2s_unrealize;
    device_class_set_legacy_reset(dc, i2s_reset);
    device_class_set_props(dc, i2s_properties);
}

static const TypeInfo i2s_info = {
    .name = TYPE_IPK_I2S,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkI2s),
    .instance_init = i2s_init,
    .instance_finalize = i2s_finalize,
    .class_init = i2s_class_init,
};

static void i2s_register(void)
{
    type_register_static(&i2s_info);
}

type_init(i2s_register)
