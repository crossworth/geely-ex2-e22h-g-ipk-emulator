/*
 * ARK1668E DesignWare AXI DMA. The board connects HSUART0 RX to request 14.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/main-loop.h"
#include "qemu/module.h"
#include "exec/address-spaces.h"
#include "hw/irq.h"
#include "hw/sysbus.h"
#include "system/dma.h"
#include "ipk-axi-dmac.h"

OBJECT_DECLARE_SIMPLE_TYPE(IpkAxiDmac, IPK_AXI_DMAC)

enum {
    CHANNELS = 8,
    REQUESTS = 32,
    CHANNEL_STRIDE = 0x100,
    DMAC_CFG = 0x10,
    DMAC_CHEN = 0x18,
    DMAC_INTSTATUS = 0x30,
    DMAC_RESET = 0x58,
    DMAC_ENABLE = 1,
    DMAC_IRQ_ENABLE = 2,
    CH_SAR = 0x00,
    CH_DAR = 0x08,
    CH_BLOCK_TS = 0x10,
    CH_CTL = 0x18,
    CH_CFG = 0x20,
    CH_LLP = 0x28,
    CH_STATUS = 0x30,
    CH_BLK_TFR_RESUMEREQ = 0x48,
    CH_INTSTATUS_EN = 0x80,
    CH_INTSTATUS = 0x88,
    CH_INTSIGNAL_EN = 0x90,
    CH_INTCLEAR = 0x98,
    BLOCK_MASK = 0x1fffff,
    LINKED_LIST = 0x0f,
    IRQ_BLOCK = 1 << 0,
    IRQ_COMPLETE = 1 << 1,
    IRQ_SOURCE_ERROR = 1 << 5,
    IRQ_DEST_ERROR = 1 << 6,
    IRQ_LLI_READ_ERROR = 1 << 9,
    IRQ_LLI_WRITE_ERROR = 1 << 10,
    IRQ_LLI_INVALID = 1 << 13,
    IRQ_SUSPENDED = 1 << 29,
    IRQ_DISABLED = 1 << 30,
    LLI_IOC = 1 << 26,
    LLI_LAST = 1 << 30,
};

#define LLI_VALID BIT(31)
#define CHREG(c, offset) ((c)->reg[(offset) / 8])

typedef struct IpkAxiChannel {
    uint64_t reg[CHANNEL_STRIDE / 8];
    dma_addr_t descriptor;
    bool loaded;
    bool waiting_for_lli;
} IpkAxiChannel;

struct IpkAxiDmac {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq;
    QEMUBH *bh;
    IpkAxiChannel channel[CHANNELS];
    uint32_t requests;
    uint32_t cfg;
    uint8_t enabled;
    uint8_t suspended;
};

static uint32_t dmac_pending(IpkAxiDmac *s)
{
    uint32_t pending = 0;

    for (unsigned i = 0; i < CHANNELS; i++) {
        IpkAxiChannel *c = &s->channel[i];

        if (CHREG(c, CH_INTSTATUS) & CHREG(c, CH_INTSIGNAL_EN)) {
            pending |= BIT(i);
        }
    }
    return pending;
}

static void dmac_update_irq(IpkAxiDmac *s)
{
    qemu_set_irq(s->irq, (s->cfg & DMAC_IRQ_ENABLE) && dmac_pending(s));
}

static void dmac_raise(IpkAxiChannel *c, uint32_t event)
{
    CHREG(c, CH_INTSTATUS) |= event & CHREG(c, CH_INTSTATUS_EN);
}

static void dmac_stop_channel(IpkAxiDmac *s, unsigned i)
{
    IpkAxiChannel *c = &s->channel[i];

    s->enabled &= ~BIT(i);
    s->suspended &= ~BIT(i);
    c->loaded = false;
    c->waiting_for_lli = false;
}

static uint32_t dmac_load(IpkAxiChannel *c)
{
    uint64_t lli[5];

    c->descriptor = 0;
    if ((CHREG(c, CH_CFG) & 0xf) == LINKED_LIST) {
        dma_addr_t address = CHREG(c, CH_LLP) & ~63ull;

        if (dma_memory_read(&address_space_memory, address, lli, sizeof(lli),
                            MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return IRQ_LLI_READ_ERROR;
        }
        if (!(le64_to_cpu(lli[4]) >> 32 & LLI_VALID)) {
            return IRQ_LLI_INVALID;
        }
        c->descriptor = address;
        CHREG(c, CH_SAR) = le64_to_cpu(lli[0]);
        CHREG(c, CH_DAR) = le64_to_cpu(lli[1]);
        CHREG(c, CH_BLOCK_TS) = le64_to_cpu(lli[2]);
        CHREG(c, CH_LLP) = le64_to_cpu(lli[3]) & ~63ull;
        CHREG(c, CH_CTL) = le64_to_cpu(lli[4]);
    }
    CHREG(c, CH_STATUS) = 0;
    c->loaded = true;
    return 0;
}

static uint32_t dmac_copy(IpkAxiChannel *c, unsigned src_width,
                          unsigned dst_width, bool src_fixed, bool dst_fixed)
{
    uint8_t data[128];
    dma_addr_t src = CHREG(c, CH_SAR);
    dma_addr_t dst = CHREG(c, CH_DAR);

    /*
     * For peripheral-to-RAM transfers, commit each received item to RAM.
     * The partial word is therefore visible when the guest suspends the
     * channel to read the UART buffer before its descriptor is full.
     */
    if (dst_fixed && src_width != dst_width) {
        return IRQ_DEST_ERROR;
    }
    if (dma_memory_read(&address_space_memory, src, data, src_width,
                        MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
        return IRQ_SOURCE_ERROR;
    }
    if (dma_memory_write(&address_space_memory, dst, data, src_width,
                         MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
        return IRQ_DEST_ERROR;
    }
    if (!src_fixed) {
        CHREG(c, CH_SAR) += src_width;
    }
    if (!dst_fixed) {
        CHREG(c, CH_DAR) += src_width;
    }
    CHREG(c, CH_STATUS)++;
    return 0;
}

static uint32_t dmac_finish(IpkAxiChannel *c)
{
    uint32_t ctl_hi = CHREG(c, CH_CTL) >> 32;
    bool linked = (CHREG(c, CH_CFG) & 0xf) == LINKED_LIST;
    uint32_t event = 0;

    c->loaded = false;
    if (linked &&
        stl_le_dma(&address_space_memory, c->descriptor + 36,
                   ctl_hi & ~LLI_VALID, MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
        return IRQ_LLI_WRITE_ERROR;
    }
    if (ctl_hi & LLI_IOC) {
        event |= IRQ_BLOCK;
    }
    if (!linked || (ctl_hi & LLI_LAST)) {
        event |= IRQ_COMPLETE;
    }
    return event;
}

static bool dmac_ready(IpkAxiDmac *s, IpkAxiChannel *c, unsigned flow)
{
    if (flow == 0) {
        return true;
    }
    if (flow == 1 && !(CHREG(c, CH_CFG) & BIT_ULL(36))) {
        return s->requests & BIT(extract32(CHREG(c, CH_CFG), 11, 5));
    }
    if (flow == 2 && !(CHREG(c, CH_CFG) & BIT_ULL(35))) {
        return s->requests & BIT(extract32(CHREG(c, CH_CFG), 4, 5));
    }
    return false;
}

static void dmac_run(void *opaque)
{
    IpkAxiDmac *s = opaque;

    if (!(s->cfg & DMAC_ENABLE)) {
        return;
    }
    for (unsigned i = 0; i < CHANNELS; i++) {
        IpkAxiChannel *c = &s->channel[i];
        unsigned flow = extract64(CHREG(c, CH_CFG), 32, 3);
        unsigned remaining = 4096;

        if (c->waiting_for_lli || (s->suspended & BIT(i)) ||
            !(s->enabled & BIT(i))) {
            continue;
        }
        while (remaining && (s->enabled & BIT(i))) {
            uint32_t event = c->loaded ? 0 : dmac_load(c);
            uint32_t ctl = CHREG(c, CH_CTL);

            if (!event && !dmac_ready(s, c, flow)) {
                break;
            }
            if (!event) {
                event = dmac_copy(c, 1u << extract32(ctl, 8, 3),
                                  1u << extract32(ctl, 11, 3),
                                  ctl & BIT(4), ctl & BIT(6));
                remaining--;
                if (!event && CHREG(c, CH_STATUS) >
                    (CHREG(c, CH_BLOCK_TS) & BLOCK_MASK)) {
                    event = dmac_finish(c);
                }
            }
            if (event == IRQ_LLI_INVALID) {
                /* Resume requests re-fetch the LLI currently in CH_LLP. */
                c->waiting_for_lli = true;
                dmac_raise(c, event);
                break;
            }
            if (event & ~IRQ_BLOCK) {
                dmac_stop_channel(s, i);
                if (!(event & IRQ_COMPLETE)) {
                    event |= IRQ_DISABLED;
                }
            }
            dmac_raise(c, event);
        }
        if (!remaining && (s->enabled & BIT(i))) {
            qemu_bh_schedule(s->bh);
        }
    }
    dmac_update_irq(s);
}

static void dmac_request(void *opaque, int line, int level)
{
    IpkAxiDmac *s = opaque;

    s->requests = deposit32(s->requests, line, 1, level != 0);
    if (level) {
        qemu_bh_schedule(s->bh);
    }
}

void ipk_axi_dmac_service(DeviceState *dev)
{
    dmac_run(IPK_AXI_DMAC(dev));
}

static void dmac_clear(IpkAxiDmac *s)
{
    qemu_bh_cancel(s->bh);
    memset(s->channel, 0, sizeof(s->channel));
    s->cfg = 0;
    s->enabled = 0;
    s->suspended = 0;
    dmac_update_irq(s);
}

static void dmac_reset(DeviceState *dev)
{
    IpkAxiDmac *s = IPK_AXI_DMAC(dev);

    s->requests = 0;
    dmac_clear(s);
}

static uint64_t dmac_read(void *opaque, hwaddr offset, unsigned size)
{
    IpkAxiDmac *s = opaque;
    unsigned channel = offset / CHANNEL_STRIDE;
    unsigned shift = (offset & 4) * 8;
    uint64_t result = 0;

    if (channel > CHANNELS) {
        return 0;
    }
    if (channel) {
        IpkAxiChannel *c = &s->channel[channel - 1];
        unsigned reg = offset % CHANNEL_STRIDE & ~7u;

        return CHREG(c, reg) >> shift;
    }
    switch (offset & ~7) {
    case DMAC_CFG:
        result = s->cfg;
        break;
    case DMAC_CHEN:
        result = s->enabled | ((uint32_t)s->suspended << 16);
        break;
    case DMAC_INTSTATUS:
        result = dmac_pending(s);
        break;
    }
    return result >> shift;
}

static void dmac_channel_enable(IpkAxiDmac *s, uint32_t value)
{
    for (unsigned i = 0; i < CHANNELS; i++) {
        IpkAxiChannel *c = &s->channel[i];

        if (value & BIT(i + 8)) {
            if (!(value & BIT(i))) {
                if (s->enabled & BIT(i)) {
                    dmac_raise(c, IRQ_DISABLED);
                }
                dmac_stop_channel(s, i);
                continue;
            }
            if (!(s->enabled & BIT(i))) {
                CHREG(c, CH_STATUS) = 0;
            }
            s->enabled |= BIT(i);
        }
        if (value & BIT(i + 24)) {
            bool pause = value & BIT(i + 16);

            s->suspended = deposit32(s->suspended, i, 1, pause);
            if (pause) {
                dmac_raise(c, IRQ_SUSPENDED);
            }
        }
    }
}

static void dmac_write(void *opaque, hwaddr offset, uint64_t value,
                       unsigned size)
{
    IpkAxiDmac *s = opaque;
    unsigned channel = offset / CHANNEL_STRIDE;
    unsigned shift = (offset & 4) * 8;

    if (channel > CHANNELS) {
        return;
    }
    if (channel) {
        IpkAxiChannel *c = &s->channel[channel - 1];
        unsigned reg = offset % CHANNEL_STRIDE & ~7u;

        switch (reg) {
        case CH_BLK_TFR_RESUMEREQ:
            if (!shift) {
                c->waiting_for_lli = false;
            }
            break;
        case CH_INTCLEAR:
            CHREG(c, CH_INTSTATUS) &= ~(value << shift);
            break;
        case CH_STATUS:
        case CH_INTSTATUS:
            break;
        default:
            CHREG(c, reg) = deposit64(CHREG(c, reg), shift, size * 8, value);
            break;
        }
    } else if (!shift) {
        switch (offset) {
        case DMAC_CFG:
            s->cfg = value & (DMAC_ENABLE | DMAC_IRQ_ENABLE);
            if (!(s->cfg & DMAC_ENABLE)) {
                for (unsigned i = 0; i < CHANNELS; i++) {
                    dmac_stop_channel(s, i);
                }
            }
            break;
        case DMAC_CHEN:
            if (s->cfg & DMAC_ENABLE) {
                dmac_channel_enable(s, value);
            }
            break;
        case DMAC_RESET:
            if (value & 1) {
                dmac_clear(s);
            }
            break;
        }
    }
    dmac_update_irq(s);
    qemu_bh_schedule(s->bh);
}

static const MemoryRegionOps dmac_ops = {
    .read = dmac_read,
    .write = dmac_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 8 },
    .impl = { .min_access_size = 4, .max_access_size = 8 },
};

static void dmac_init(Object *obj)
{
    IpkAxiDmac *s = IPK_AXI_DMAC(obj);
    SysBusDevice *bus = SYS_BUS_DEVICE(obj);

    s->bh = qemu_bh_new(dmac_run, s);
    memory_region_init_io(&s->io, obj, &dmac_ops, s, TYPE_IPK_AXI_DMAC, 0x1000);
    sysbus_init_mmio(bus, &s->io);
    sysbus_init_irq(bus, &s->irq);
    qdev_init_gpio_in_named(DEVICE(obj), dmac_request, "request", REQUESTS);
}

static void dmac_finalize(Object *obj)
{
    qemu_bh_delete(IPK_AXI_DMAC(obj)->bh);
}

static void dmac_class_init(ObjectClass *klass, void *data)
{
    device_class_set_legacy_reset(DEVICE_CLASS(klass), dmac_reset);
}

static const TypeInfo dmac_info = {
    .name = TYPE_IPK_AXI_DMAC,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkAxiDmac),
    .instance_init = dmac_init,
    .instance_finalize = dmac_finalize,
    .class_init = dmac_class_init,
};

static void dmac_register(void)
{
    type_register_static(&dmac_info);
}

type_init(dmac_register)
