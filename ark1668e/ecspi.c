/*
 * ARK1668E enhanced SPI master.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/fifo32.h"
#include "chardev/char-fe.h"
#include "hw/clock.h"
#include "hw/irq.h"
#include "hw/qdev-clock.h"
#include "hw/qdev-properties-system.h"
#include "hw/ssi/ssi.h"
#include "hw/sysbus.h"
#include "qemu/module.h"
#include "qemu/timer.h"

#define TYPE_IPK_ECSPI "ipk-ecspi"
OBJECT_DECLARE_SIMPLE_TYPE(IpkEcspi, IPK_ECSPI)

enum {
    CTRL = 0x08,
    CONFIG = 0x0c,
    INT = 0x10,
    DMA = 0x14,
    STAT = 0x18,
    PERIOD = 0x1c,
    TEST = 0x20,
    RXDATA = 0x50,
    TXDATA = 0x460,
    ENABLE = 1 << 0,
    XCH = 1 << 2,
    SMC = 1 << 3,
    TE = 1 << 0,
    TDR = 1 << 1,
    TF = 1 << 2,
    RR = 1 << 3,
    RDR = 1 << 4,
    RF = 1 << 5,
    RO = 1 << 6,
    TC = 1 << 7,
    REN = 1 << 8,
    FIFO_WORDS = 64,
    WIRE_BYTES = FIFO_WORDS * 4,
    WIRE_CS_HIGH = 1 << 7,
    WIRE_TIMED = 1 << 6,
    WIRE_WIDTHS = 1 << 5,
    WIRE_TIMED_HEADER = 2 + sizeof(uint64_t),
};

struct IpkEcspi {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq, ready;
    SSIBus *bus;
    Clock *input_clock;
    QEMUTimer *clock;
    uint32_t rate;
    int64_t clock_start;
    uint64_t clock_budget;
    CharBackend link;
    Fifo32 tx, rx;
    uint32_t ctrl, config, interrupt, dma, period, test, status;
    unsigned remaining;
    /* The wire uses LE16 lengths. Bit 15 carries the master's CS level.
     * Bit 14 adds an LE64 nanosecond interval per octet. In timed requests,
     * bit 13 adds one bit width per payload octet after the interval. Partial
     * octets keep valid bits in the low lanes in either direction. Zero ends
     * the selection toward the MCU and announces a PE3 level in reverse. */
    uint8_t word_bits[FIFO_WORDS], received[WIRE_BYTES + 2];
    uint8_t result[WIRE_BYTES];
    unsigned words, inflight, received_size;
    bool cs_high, burst_done, link_open, link_clocked;
};

static void ecspi_exchange(IpkEcspi *s);

static uint32_t ecspi_status(IpkEcspi *s)
{
    unsigned tx = fifo32_num_used(&s->tx);
    unsigned rx = fifo32_num_used(&s->rx);

    return s->status | (!s->words && !tx ? TE : 0) |
           (!s->words && tx <= extract32(s->dma, 0, 6) ? TDR : 0) |
           (tx == FIFO_WORDS ? TF : 0) | (rx ? RR : 0) |
           (rx > extract32(s->dma, 16, 6) ? RDR : 0) |
           (rx == FIFO_WORDS ? RF : 0);
}

static void ecspi_update_irq(IpkEcspi *s)
{
    qemu_set_irq(s->irq, (s->ctrl & ENABLE) &&
                        (s->interrupt & ecspi_status(s)) != 0);
}

static void ecspi_set_cs(void *opaque, int line, int level)
{
    IpkEcspi *s = opaque;
    DeviceState *peer = ssi_get_cs(s->bus, 0);

    if (s->cs_high != (level != 0) && s->link_clocked) {
        const uint8_t release[] = { 0, 0 };

        s->link_clocked = false;
        qemu_chr_fe_write_all(&s->link, release, sizeof(release));
    }
    s->cs_high = level;
    if (peer && object_property_find(OBJECT(peer), SSI_GPIO_CS "[0]")) {
        qemu_set_irq(qdev_get_gpio_in_named(peer, SSI_GPIO_CS, 0), level);
    }
}

static uint32_t ecspi_byte_mask(unsigned bits, unsigned offset)
{
    return MAKE_64BIT_MASK(0, MIN(bits - offset, 8));
}

static void ecspi_complete(IpkEcspi *s, const uint8_t *bytes)
{
    for (unsigned word = 0; word < s->words; word++) {
        unsigned bits = s->word_bits[word];
        uint32_t rx = 0;

        for (unsigned offset = 0; offset < bits; offset += 8) {
            rx |= ((uint32_t)*bytes++ & ecspi_byte_mask(bits, offset)) << offset;
        }
        if (s->status & REN) {
            if (fifo32_is_full(&s->rx)) {
                s->status |= RO;
            } else {
                fifo32_push(&s->rx, rx);
            }
        }
    }
    s->words = 0;
    s->ctrl &= ~XCH;
    if (s->burst_done) {
        s->status |= TC;
    }
}

static void ecspi_try_complete(IpkEcspi *s)
{
    if (s->words && !s->inflight && !s->clock_budget) {
        ecspi_complete(s, s->result);
        if ((s->ctrl & SMC) && !fifo32_is_empty(&s->tx)) {
            ecspi_exchange(s);
        }
    }
    ecspi_update_irq(s);
}

static void ecspi_clock_done(void *opaque)
{
    IpkEcspi *s = opaque;

    s->clock_budget = 0;
    ecspi_try_complete(s);
}

static void ecspi_schedule(IpkEcspi *s, int64_t now)
{
    s->clock_start = now;
    timer_mod_ns(s->clock, now + DIV_ROUND_UP(s->clock_budget, s->rate));
}

static bool ecspi_exchange_requested(IpkEcspi *s)
{
    return (s->ctrl & XCH) ||
           ((s->ctrl & SMC) && !fifo32_is_empty(&s->tx));
}

static void ecspi_clock_changed(void *opaque, ClockEvent event)
{
    IpkEcspi *s = opaque;
    uint32_t rate = clock_get_hz(s->input_clock);

    if (!s->words && !ecspi_exchange_requested(s)) {
        s->rate = rate;
        return;
    }

    int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

    if (s->clock_budget && s->rate) {
        uint64_t elapsed = now - s->clock_start;
        uint64_t duration = DIV_ROUND_UP(s->clock_budget, s->rate);

        s->clock_budget = elapsed >= duration ? 0 :
                          s->clock_budget - elapsed * s->rate;
    }
    timer_del(s->clock);
    s->rate = rate;

    if (s->clock_budget) {
        if (s->rate) {
            ecspi_schedule(s, now);
        }
        return;
    }
    ecspi_try_complete(s);
    if (s->rate && !s->words && ecspi_exchange_requested(s)) {
        ecspi_exchange(s);
        ecspi_update_irq(s);
    }
}

static void ecspi_exchange(IpkEcspi *s)
{
    unsigned channel = extract32(s->ctrl, 18, 2);
    unsigned burst = extract32(s->ctrl, 20, 12) + 1;
    bool loopback = s->test & BIT(31);
    bool selected = channel == 0 && s->cs_high == !!(s->config & BIT(12));
    bool peer = selected && ssi_get_cs(s->bus, 0);
    bool remote = channel == 0 && !loopback && s->link_open;
    uint8_t packet[WIRE_TIMED_HEADER + 2 * WIRE_BYTES];
    uint8_t *payload = packet + WIRE_TIMED_HEADER;
    unsigned size = 0, clocks = 0;
    bool partial = false;

    if (!s->rate || s->words || s->inflight || !(s->ctrl & BIT(4 + channel))) {
        return;
    }

    s->burst_done = false;
    while (!fifo32_is_empty(&s->tx)) {
        uint32_t tx = fifo32_pop(&s->tx);
        unsigned bits;

        if (s->remaining == 0) {
            s->remaining = burst;
        }
        bits = (s->remaining % 32) ?: 32;
        s->remaining -= bits;
        s->word_bits[s->words++] = bits;
        partial |= bits % 8 != 0;
        clocks += bits;
        s->burst_done |= s->remaining == 0;

        /* ARKE uses the least significant byte first in each FIFO word. */
        for (unsigned offset = 0; offset < bits; offset += 8) {
            uint32_t mask = ecspi_byte_mask(bits, offset);
            uint32_t byte = (tx >> offset) & mask;

            if (!remote && !loopback) {
                byte = peer ? ssi_transfer(s->bus, byte) : mask;
            }
            payload[size++] = byte;
        }
    }
    if (!clocks) {
        s->ctrl &= ~XCH;
        return;
    }

    unsigned pre = extract32(s->ctrl, 12, 4) + 1;
    unsigned post = extract32(s->ctrl, 8, 4);

    /* Express the remaining input cycles in billionths across clock changes. */
    s->clock_budget = (uint64_t)clocks * (pre << post) * NANOSECONDS_PER_SECOND;
    ecspi_schedule(s, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL));
    if (remote) {
        uint64_t octet_ns = DIV_ROUND_UP(8 * (uint64_t)(pre << post) *
                                        NANOSECONDS_PER_SECOND, s->rate);
        unsigned packet_size = WIRE_TIMED_HEADER + size;

        packet[0] = size;
        packet[1] = (size >> 8) | WIRE_TIMED | (s->cs_high ? WIRE_CS_HIGH : 0) |
                    (partial ? WIRE_WIDTHS : 0);
        stq_le_p(packet + 2, octet_ns);
        if (partial) {
            uint8_t *widths = payload;

            memmove(payload + size, payload, size);
            payload += size;
            packet_size += size;
            for (unsigned word = 0; word < s->words; word++) {
                unsigned bits = s->word_bits[word];

                for (unsigned offset = 0; offset < bits; offset += 8) {
                    *widths++ = MIN(bits - offset, 8);
                }
            }
        }
        s->inflight = size;
        if (qemu_chr_fe_write_all(&s->link, packet, packet_size) == packet_size) {
            s->link_clocked = true;
            return;
        }
        s->inflight = 0;
        memset(payload, 0xff, size);
    }
    memcpy(s->result, payload, size);
}

static int ecspi_can_receive(void *opaque)
{
    return WIRE_BYTES + 2;
}

static void ecspi_receive(void *opaque, const uint8_t *bytes, int size)
{
    IpkEcspi *s = opaque;

    while (size-- > 0) {
        unsigned count;

        s->received[s->received_size++] = *bytes++;
        if (s->received_size < 2) {
            continue;
        }
        count = s->received[0] | (s->received[1] << 8);
        if (count > WIRE_BYTES) {
            s->received_size = 0;
            continue;
        }
        if (s->received_size < 2 + MAX(count, 1)) {
            continue;
        }
        s->received_size = 0;
        if (count == 0) {
            qemu_set_irq(s->ready, s->received[2] != 0);
        } else if (count == s->inflight) {
            s->inflight = 0;
            if (s->words) {
                memcpy(s->result, s->received + 2, count);
            } else if (s->ctrl & XCH) {
                /* The previous exchange completed after a controller reset. */
                ecspi_exchange(s);
            }
            ecspi_try_complete(s);
        }
    }
}

static void ecspi_link_event(void *opaque, QEMUChrEvent event)
{
    IpkEcspi *s = opaque;

    if (event == CHR_EVENT_OPENED) {
        s->link_open = true;
    } else if (event == CHR_EVENT_CLOSED) {
        bool awaiting_reply = s->inflight != 0;

        s->link_open = s->link_clocked = false;
        s->received_size = s->inflight = 0;
        if (s->words && awaiting_reply) {
            memset(s->result, 0xff, sizeof(s->result));
        } else if (!s->words && (s->ctrl & XCH)) {
            ecspi_exchange(s);
        }
        ecspi_try_complete(s);
        qemu_irq_lower(s->ready);
    }
}

static uint64_t ecspi_read(void *opaque, hwaddr offset, unsigned size)
{
    IpkEcspi *s = opaque;
    uint32_t value;

    switch (offset) {
    case CTRL: return s->ctrl;
    case CONFIG: return s->config;
    case INT: return s->interrupt;
    case DMA: return s->dma;
    case STAT: return ecspi_status(s);
    case PERIOD: return s->period;
    case TEST: return s->test;
    case RXDATA:
        value = fifo32_is_empty(&s->rx) ? 0 : fifo32_pop(&s->rx);
        ecspi_update_irq(s);
        return value;
    default: return 0;
    }
}

static void ecspi_clear(IpkEcspi *s)
{
    timer_del(s->clock);
    s->clock_budget = 0;
    s->ctrl = s->config = s->interrupt = s->dma = s->period = s->test = 0;
    s->status = s->remaining = s->words = 0;
    s->burst_done = false;
    fifo32_reset(&s->tx);
    fifo32_reset(&s->rx);
}

static void ecspi_write(void *opaque, hwaddr offset, uint64_t value,
                        unsigned size)
{
    IpkEcspi *s = opaque;

    switch (offset) {
    case CTRL:
        if (!(value & ENABLE)) {
            ecspi_clear(s);
            break;
        }
        if ((value ^ s->ctrl) & (MAKE_64BIT_MASK(20, 12) |
                                 MAKE_64BIT_MASK(18, 2))) {
            s->remaining = 0;
        }
        s->ctrl = value;
        if (value & XCH) {
            ecspi_exchange(s);
        }
        break;
    case CONFIG: s->config = value; break;
    case INT: s->interrupt = value & UINT8_MAX; break;
    case DMA: s->dma = value; break;
    case STAT:
        s->status = (s->status & ~(value & (TC | RO))) | (value & REN);
        break;
    case PERIOD: s->period = value; break;
    case TEST: s->test = value & BIT(31); break;
    case TXDATA:
        if ((s->ctrl & ENABLE) && !fifo32_is_full(&s->tx)) {
            fifo32_push(&s->tx, value);
            if (s->ctrl & SMC) {
                ecspi_exchange(s);
            }
        }
        break;
    default: break;
    }
    ecspi_update_irq(s);
}

static const MemoryRegionOps ecspi_ops = {
    .read = ecspi_read,
    .write = ecspi_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void ecspi_reset(DeviceState *dev)
{
    IpkEcspi *s = IPK_ECSPI(dev);

    ecspi_clear(s);
    ecspi_set_cs(s, 0, 1);
    ecspi_update_irq(s);
}

static void ecspi_init(Object *obj)
{
    IpkEcspi *s = IPK_ECSPI(obj);
    SysBusDevice *sbd = SYS_BUS_DEVICE(obj);

    fifo32_create(&s->tx, FIFO_WORDS);
    fifo32_create(&s->rx, FIFO_WORDS);
    s->clock = timer_new_ns(QEMU_CLOCK_VIRTUAL, ecspi_clock_done, s);
    s->input_clock = qdev_init_clock_in(DEVICE(obj), "per", ecspi_clock_changed,
                                       s, ClockUpdate);
    memory_region_init_io(&s->io, obj, &ecspi_ops, s, TYPE_IPK_ECSPI, 0x1000);
    sysbus_init_mmio(sbd, &s->io);
    sysbus_init_irq(sbd, &s->irq);
    s->bus = ssi_create_bus(DEVICE(obj), "ipk-spi");
    qdev_init_gpio_in_named(DEVICE(obj), ecspi_set_cs, "cs", 1);
    qdev_init_gpio_out_named(DEVICE(obj), &s->ready, "ready", 1);
}

static void ecspi_finalize(Object *obj)
{
    IpkEcspi *s = IPK_ECSPI(obj);

    timer_free(s->clock);
    fifo32_destroy(&s->tx);
    fifo32_destroy(&s->rx);
}

static void ecspi_realize(DeviceState *dev, Error **errp)
{
    IpkEcspi *s = IPK_ECSPI(dev);

    qemu_chr_fe_set_handlers(&s->link, ecspi_can_receive, ecspi_receive,
                             ecspi_link_event, NULL, s, NULL, true);
}

static const Property ecspi_properties[] = {
    DEFINE_PROP_CHR("chardev", IpkEcspi, link),
};

static void ecspi_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = ecspi_realize;
    device_class_set_legacy_reset(dc, ecspi_reset);
    device_class_set_props(dc, ecspi_properties);
}

static const TypeInfo ecspi_info = {
    .name = TYPE_IPK_ECSPI,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkEcspi),
    .instance_init = ecspi_init,
    .instance_finalize = ecspi_finalize,
    .class_init = ecspi_class_init,
};

static void ecspi_register_types(void)
{
    type_register_static(&ecspi_info);
}

type_init(ecspi_register_types)
