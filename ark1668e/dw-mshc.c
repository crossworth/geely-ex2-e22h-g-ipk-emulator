/*
 * DesignWare Mobile Storage Host Controller with 32-bit IDMAC and PIO for the IPK.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/module.h"
#include "hw/irq.h"
#include "hw/resettable.h"
#include "hw/sd/sd.h"
#include "hw/sysbus.h"
#include "exec/address-spaces.h"
#include "system/dma.h"

#define TYPE_IPK_DW_MSHC "ipk-dw-mshc"
OBJECT_DECLARE_SIMPLE_TYPE(IPKDwMshc, IPK_DW_MSHC)

enum {
    CTRL = 0x00,
    CLKDIV = 0x08,
    CLKSRC = 0x0c,
    CLKENA = 0x10,
    TMOUT = 0x14,
    CTYPE = 0x18,
    BLKSIZ = 0x1c,
    BYTCNT = 0x20,
    INTMASK = 0x24,
    CMDARG = 0x28,
    CMD = 0x2c,
    RESP0 = 0x30,
    RESP1 = 0x34,
    MINTSTS = 0x40,
    RINTSTS = 0x44,
    STATUS = 0x48,
    FIFOTH = 0x4c,
    CDETECT = 0x50,
    WRTPRT = 0x54,
    TCBCNT = 0x5c,
    TBBCNT = 0x60,
    VERID = 0x6c,
    HCON = 0x70,
    BMOD = 0x80,
    PLDMND = 0x84,
    DBADDR = 0x88,
    IDSTS = 0x8c,
    IDINTEN = 0x90,
    DSCADDR = 0x94,
    BUFADDR = 0x98,
    DATA = 0x200,
    FIFO_WORDS = 64,
    CTRL_CONTROLLER_RESET = 1 << 0,
    CTRL_RESET_MASK = 7,
    CTRL_IRQ_ENABLE = 1 << 4,
    CTRL_DMA_ENABLE = 1 << 5,
    CTRL_USE_IDMAC = 1 << 25,
    BMOD_RESET = 1 << 0,
    BMOD_DMA_ENABLE = 1 << 7,
    DMA_TRANSMIT = 1 << 0,
    DMA_RECEIVE = 1 << 1,
    DMA_BUS_ERROR = 1 << 2,
    DMA_UNAVAILABLE = 1 << 4,
    DMA_NORMAL = 1 << 8,
    DMA_ABNORMAL = 1 << 9,
    DMA_SUSPENDED = 1 << 13,
    DESC_DISABLE_IRQ = 1 << 1,
    DESC_LAST = 1 << 2,
    DESC_CHAINED = 1 << 4,
    DESC_END_RING = 1 << 5,
    DESC_MAX_BYTES = 0x1fff,
    CMD_RESPONSE = 1 << 6,
    CMD_LONG = 1 << 7,
    CMD_DATA = 1 << 9,
    CMD_WRITE = 1 << 10,
    CMD_AUTO_STOP = 1 << 12,
    CMD_WAIT_PREVIOUS_DATA = 1 << 13,
    CMD_STOP_ABORT = 1 << 14,
    CMD_UPDATE_CLOCK = 1 << 21,
    IRQ_COMMAND_DONE = 1 << 2,
    IRQ_DATA_DONE = 1 << 3,
    IRQ_TXDR = 1 << 4,
    IRQ_RXDR = 1 << 5,
    IRQ_RESPONSE_TIMEOUT = 1 << 8,
    IRQ_DATA_TIMEOUT = 1 << 9,
    IRQ_HARDWARE_LOCKED = 1 << 12,
    IRQ_AUTO_STOP_DONE = 1 << 14,
    STATUS_FIFO_EMPTY = 1 << 2,
    STATUS_DATA_STATE_BUSY = 1 << 10,
};

#define DESC_OWN (1u << 31)
#define CMD_START (1u << 31)
#define REG(s, name) ((s)->regs[(name) / 4])

struct IPKDwMshc {
    SysBusDevice parent_obj;
    MemoryRegion mmio;
    SDBus bus;
    qemu_irq irq;
    uint32_t regs[DATA / 4];
    uint32_t remaining;
    uint32_t transferred;
    bool writing;
    bool auto_stop;
    bool idmac_suspended;
};

static uint32_t raw_interrupts(IPKDwMshc *s)
{
    uint32_t raw = REG(s, RINTSTS);
    if (s->remaining) {
        raw |= s->writing ? IRQ_TXDR : IRQ_RXDR;
    }
    return raw;
}

static void update_irq(IPKDwMshc *s)
{
    bool core_irq = (REG(s, CTRL) & CTRL_IRQ_ENABLE) &&
                    (raw_interrupts(s) & REG(s, INTMASK));
    bool idmac_irq = REG(s, IDSTS) & REG(s, IDINTEN) &
                     (DMA_NORMAL | DMA_ABNORMAL);

    qemu_set_irq(s->irq, core_irq || idmac_irq);
}

static void idmac_event(IPKDwMshc *s, uint32_t cause, uint32_t summary)
{
    uint32_t enabled = REG(s, IDINTEN);

    REG(s, IDSTS) |= cause;
    if ((enabled & cause) && (enabled & summary)) {
        REG(s, IDSTS) |= summary;
    }
}

static void process_command(IPKDwMshc *s);

static void complete_data(IPKDwMshc *s)
{
    REG(s, RINTSTS) |= IRQ_DATA_DONE;
    if (s->auto_stop) {
        SDRequest stop = { .cmd = 12 };
        uint8_t response[16];

        s->auto_stop = false;
        if (sdbus_do_command(&s->bus, &stop, response) == 4) {
            REG(s, RESP1) = ldl_be_p(response);
            REG(s, RINTSTS) |= IRQ_AUTO_STOP_DONE;
        } else {
            REG(s, RINTSTS) |= IRQ_RESPONSE_TIMEOUT;
        }
    }
    process_command(s);
    update_irq(s);
}

static void dma_failure(IPKDwMshc *s, uint32_t reason)
{
    idmac_event(s, reason, DMA_ABNORMAL);
    REG(s, RINTSTS) |= IRQ_DATA_TIMEOUT;
    s->remaining = 0;
    s->auto_stop = false;
    process_command(s);
}

static bool transfer_idmac_buffer(IPKDwMshc *s, uint32_t address, unsigned size)
{
    uint8_t buffer[DESC_MAX_BYTES];
    unsigned count = MIN(size, s->remaining);

    if (!count) {
        return true;
    }
    REG(s, BUFADDR) = address;
    if (s->writing) {
        if (dma_memory_read(&address_space_memory, address, buffer, count,
                            MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return false;
        }
        sdbus_write_data(&s->bus, buffer, count);
    } else {
        sdbus_read_data(&s->bus, buffer, count);
        if (dma_memory_write(&address_space_memory, address, buffer, count,
                             MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            return false;
        }
    }
    s->remaining -= count;
    s->transferred += count;
    return true;
}

static void transfer_idmac(IPKDwMshc *s, uint32_t descriptor)
{
    unsigned skip = extract32(REG(s, BMOD), 2, 5) * sizeof(uint32_t);
    uint32_t control = 0;

    s->idmac_suspended = false;
    while (s->remaining) {
        uint32_t words[4], sizes;
        unsigned first, second;

        REG(s, DSCADDR) = descriptor;
        if (dma_memory_read(&address_space_memory, descriptor, words,
                            sizeof(words), MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            dma_failure(s, DMA_BUS_ERROR);
            return;
        }
        control = le32_to_cpu(words[0]);
        if (!(control & DESC_OWN)) {
            s->idmac_suspended = true;
            idmac_event(s, DMA_UNAVAILABLE, DMA_ABNORMAL);
            return;
        }
        sizes = le32_to_cpu(words[1]);
        first = sizes & DESC_MAX_BYTES;
        second = control & DESC_CHAINED ? 0 : (sizes >> 13) & DESC_MAX_BYTES;
        if (!(first || second)) {
            dma_failure(s, DMA_UNAVAILABLE);
            return;
        }
        if (!transfer_idmac_buffer(s, le32_to_cpu(words[2]), first) ||
            (second && !transfer_idmac_buffer(s, le32_to_cpu(words[3]), second))) {
            dma_failure(s, DMA_BUS_ERROR);
            return;
        }
        words[0] = cpu_to_le32(control & ~DESC_OWN);
        if (dma_memory_write(&address_space_memory, descriptor, words, sizeof(words[0]),
                             MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
            dma_failure(s, DMA_BUS_ERROR);
            return;
        }
        if (s->remaining && (control & DESC_LAST)) {
            dma_failure(s, DMA_UNAVAILABLE);
            return;
        }
        if (control & DESC_CHAINED) {
            descriptor = le32_to_cpu(words[3]);
        } else if (control & DESC_END_RING) {
            descriptor = REG(s, DBADDR);
        } else {
            descriptor += sizeof(words) + skip;
        }
    }
    if (!(control & DESC_DISABLE_IRQ)) {
        idmac_event(s, s->writing ? DMA_TRANSMIT : DMA_RECEIVE, DMA_NORMAL);
    }
    complete_data(s);
}

static void send_command(IPKDwMshc *s, uint32_t command)
{
    SDRequest request = { .cmd = command & 0x3f, .arg = REG(s, CMDARG) };
    uint8_t response[16];
    int length;

    if (command & CMD_UPDATE_CLOCK) {
        return;
    }
    if ((command & CMD_STOP_ABORT) && s->remaining) {
        s->idmac_suspended = false;
        s->remaining = 0;
        s->auto_stop = false;
    }
    length = sdbus_do_command(&s->bus, &request, response);
    REG(s, RINTSTS) |= IRQ_COMMAND_DONE;
    if (command & CMD_RESPONSE) {
        if ((command & CMD_LONG) && length == sizeof(response)) {
            for (size_t word = 0; word < 4; word++) {
                REG(s, RESP0 + word * 4) = ldl_be_p(response + (3 - word) * 4);
            }
        } else if (!(command & CMD_LONG) && length == 4) {
            REG(s, RESP0) = ldl_be_p(response);
        } else {
            REG(s, RINTSTS) |= IRQ_RESPONSE_TIMEOUT;
            return;
        }
    }

    if (command & CMD_DATA) {
        s->idmac_suspended = false;
        s->remaining = REG(s, BYTCNT);
        s->transferred = 0;
        s->writing = command & CMD_WRITE;
        s->auto_stop = command & CMD_AUTO_STOP;
        if (!s->writing && !sdbus_data_ready(&s->bus)) {
            s->remaining = 0;
            REG(s, RINTSTS) |= IRQ_DATA_TIMEOUT;
        } else if ((REG(s, CTRL) & (CTRL_DMA_ENABLE | CTRL_USE_IDMAC)) ==
                   (CTRL_DMA_ENABLE | CTRL_USE_IDMAC) && (REG(s, BMOD) & BMOD_DMA_ENABLE)) {
            transfer_idmac(s, REG(s, DBADDR));
        }
    }
}

static void process_command(IPKDwMshc *s)
{
    uint32_t command = REG(s, CMD);

    if (!(command & CMD_START) ||
        ((command & CMD_WAIT_PREVIOUS_DATA) && s->remaining)) {
        return;
    }
    REG(s, CMD) &= ~CMD_START;
    send_command(s, command);
}

static bool command_register_locked(hwaddr addr)
{
    switch (addr) {
    case CMD:
    case CMDARG:
    case BYTCNT:
    case BLKSIZ:
    case CLKDIV:
    case CLKSRC:
    case CLKENA:
    case TMOUT:
    case CTYPE:
        return true;
    default:
        return false;
    }
}

static uint64_t dw_mshc_read(void *opaque, hwaddr addr, unsigned size)
{
    IPKDwMshc *s = opaque;
    switch (addr) {
    case MINTSTS:
        return raw_interrupts(s) & REG(s, INTMASK);
    case RINTSTS:
        return raw_interrupts(s);
    case STATUS:
        if (!s->remaining) {
            return STATUS_FIFO_EMPTY;
        }
        return STATUS_DATA_STATE_BUSY | (s->writing ? STATUS_FIFO_EMPTY :
                     MIN(DIV_ROUND_UP(s->remaining, 4), FIFO_WORDS) << 17);
    case CDETECT:
        return !sdbus_get_inserted(&s->bus);
    case WRTPRT:
        return sdbus_get_readonly(&s->bus);
    case VERID:
        return 0x5342290a;
    case HCON:
        return 1 << 7; /* Internal 32-bit DMA and 32-bit data port */
    case PLDMND:
        return 0;
    case IDSTS:
        return REG(s, IDSTS) | (s->idmac_suspended ? DMA_SUSPENDED : 0);
    case TCBCNT:
    case TBBCNT:
        return s->transferred;
    case DATA: {
        uint8_t bytes[4] = { 0 };
        unsigned count = MIN(s->remaining, sizeof(bytes));
        if (s->writing || !count || s->idmac_suspended) {
            return 0;
        }
        sdbus_read_data(&s->bus, bytes, count);
        s->remaining -= count;
        s->transferred += count;
        if (!s->remaining) {
            complete_data(s);
        }
        return ldl_le_p(bytes);
    }
    default:
        return addr < DATA ? REG(s, addr) : 0;
    }
}

static void dw_mshc_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IPKDwMshc *s = opaque;

    if ((REG(s, CMD) & CMD_START) && command_register_locked(addr)) {
        REG(s, RINTSTS) |= IRQ_HARDWARE_LOCKED;
        update_irq(s);
        return;
    }
    switch (addr) {
    case CTRL:
        REG(s, CTRL) = value & ~CTRL_RESET_MASK;
        if (value & CTRL_RESET_MASK) {
            REG(s, RINTSTS) = 0;
            s->remaining = 0;
            s->transferred = 0;
            s->auto_stop = false;
            s->idmac_suspended = false;
            if (value & CTRL_CONTROLLER_RESET) {
                REG(s, CMD) &= ~CMD_START;
            } else {
                process_command(s);
            }
        }
        break;
    case CMD:
        REG(s, CMD) = value;
        process_command(s);
        break;
    case RINTSTS:
        REG(s, RINTSTS) &= ~value;
        break;
    case BMOD:
        REG(s, BMOD) = value & ~BMOD_RESET;
        if (value & BMOD_RESET) {
            REG(s, IDSTS) = 0;
            if (s->idmac_suspended) {
                s->idmac_suspended = false;
                s->remaining = 0;
                s->auto_stop = false;
                process_command(s);
            }
        }
        break;
    case IDSTS:
        REG(s, IDSTS) &= ~value;
        break;
    case PLDMND:
        if (s->idmac_suspended) {
            transfer_idmac(s, REG(s, DSCADDR));
        }
        break;
    case DSCADDR:
    case BUFADDR:
        break;
    case DATA: {
        uint8_t bytes[4];
        unsigned count = MIN(s->remaining, sizeof(bytes));
        if (s->writing && count && !s->idmac_suspended) {
            stl_le_p(bytes, value);
            sdbus_write_data(&s->bus, bytes, count);
            s->remaining -= count;
            s->transferred += count;
            if (!s->remaining) {
                complete_data(s);
            }
        }
        break;
    }
    default:
        if (addr < DATA) {
            REG(s, addr) = value;
        }
        break;
    }
    update_irq(s);
}

static const MemoryRegionOps dw_mshc_ops = {
    .read = dw_mshc_read,
    .write = dw_mshc_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void dw_mshc_reset(Object *obj, ResetType type)
{
    IPKDwMshc *s = IPK_DW_MSHC(obj);
    memset(s->regs, 0, sizeof(s->regs));
    REG(s, FIFOTH) = (FIFO_WORDS - 1) << 16;
    s->remaining = 0;
    s->transferred = 0;
    s->writing = false;
    s->auto_stop = false;
    s->idmac_suspended = false;
    update_irq(s);
}

static void dw_mshc_init(Object *obj)
{
    IPKDwMshc *s = IPK_DW_MSHC(obj);
    memory_region_init_io(&s->mmio, obj, &dw_mshc_ops, s, TYPE_IPK_DW_MSHC, 0x1000);
    sysbus_init_mmio(SYS_BUS_DEVICE(obj), &s->mmio);
    sysbus_init_irq(SYS_BUS_DEVICE(obj), &s->irq);
    qbus_init(&s->bus, sizeof(s->bus), TYPE_SD_BUS, DEVICE(obj), "sd-bus");
}

static void dw_mshc_class_init(ObjectClass *klass, void *data)
{
    ResettableClass *reset = RESETTABLE_CLASS(klass);
    reset->phases.hold = dw_mshc_reset;
}

static const TypeInfo dw_mshc_types[] = {
    {
        .name = TYPE_IPK_DW_MSHC,
        .parent = TYPE_SYS_BUS_DEVICE,
        .instance_size = sizeof(IPKDwMshc),
        .instance_init = dw_mshc_init,
        .class_init = dw_mshc_class_init,
    },
};
DEFINE_TYPES(dw_mshc_types)
