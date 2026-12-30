/*
 * ARK1668E single-port DesignWare APB GPIO bank.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/host-utils.h"
#include "qemu/timer.h"
#include "qapi/visitor.h"
#include "hw/clock.h"
#include "hw/irq.h"
#include "hw/qdev-clock.h"
#include "hw/qdev-properties.h"
#include "hw/sysbus.h"
#include "qemu/module.h"

#define TYPE_IPK_GPIO "ipk-gpio"
OBJECT_DECLARE_SIMPLE_TYPE(IpkGpio, IPK_GPIO)

enum {
    GPIO_DATA = 0x00,
    GPIO_DIRECTION = 0x04,
    GPIO_IRQ_ENABLE = 0x30,
    GPIO_IRQ_MASK = 0x34,
    GPIO_IRQ_EDGE = 0x38,
    GPIO_IRQ_POLARITY = 0x3c,
    GPIO_IRQ_STATUS = 0x40,
    GPIO_IRQ_RAW = 0x44,
    GPIO_DEBOUNCE = 0x48,
    GPIO_IRQ_ACK = 0x4c,
    GPIO_EXTERNAL = 0x50,
    GPIO_SIZE = 0x80,
    GPIO_PINS = 32,
};

struct IpkGpio {
    SysBusDevice parent_obj;
    MemoryRegion io;
    qemu_irq irq, pins[GPIO_PINS];
    Clock *debounce_clock;
    QEMUTimer *debounce_timer;
    uint32_t regs[GPIO_SIZE / 4];
    uint32_t inputs, edge_pending;
    uint32_t debounce_sampled, debounce_active;
    uint32_t wired_inputs, input_pullups;
};

static uint32_t gpio_levels(IpkGpio *s)
{
    uint32_t outputs = s->regs[GPIO_DIRECTION / 4];

    return (s->regs[GPIO_DATA / 4] & outputs) | (s->inputs & ~outputs);
}

static uint32_t gpio_input_active(IpkGpio *s)
{
    return ~(s->inputs ^ s->regs[GPIO_IRQ_POLARITY / 4]);
}

static uint32_t gpio_irq_active(IpkGpio *s)
{
    uint32_t debounce = s->regs[GPIO_DEBOUNCE / 4];

    return (gpio_input_active(s) & ~debounce) | s->debounce_active;
}

static uint32_t gpio_irq_raw(IpkGpio *s)
{
    uint32_t edge = s->regs[GPIO_IRQ_EDGE / 4];
    uint32_t active = gpio_irq_active(s);
    uint32_t pending = (active & ~edge) | (s->edge_pending & edge);

    return pending & s->regs[GPIO_IRQ_ENABLE / 4] & ~s->regs[GPIO_DIRECTION / 4];
}

static uint32_t gpio_irq_status(IpkGpio *s)
{
    return gpio_irq_raw(s) & ~s->regs[GPIO_IRQ_MASK / 4];
}

static void gpio_update_irq(IpkGpio *s)
{
    qemu_set_irq(s->irq, gpio_irq_status(s) != 0);
}

static void gpio_refresh(IpkGpio *s)
{
    uint32_t levels = gpio_levels(s);

    for (unsigned pin = 0; pin < ARRAY_SIZE(s->pins); pin++) {
        qemu_set_irq(s->pins[pin], (levels >> pin) & 1);
    }
    gpio_update_irq(s);
}

static void gpio_latch_edges(IpkGpio *s, uint32_t previous)
{
    s->edge_pending |= gpio_irq_active(s) & ~previous &
                       s->regs[GPIO_IRQ_EDGE / 4] &
                       s->regs[GPIO_IRQ_ENABLE / 4] & ~s->regs[GPIO_DIRECTION / 4];
}

static uint32_t gpio_debounce_inputs(IpkGpio *s)
{
    return gpio_input_active(s) & s->regs[GPIO_DEBOUNCE / 4];
}

static void gpio_schedule_debounce(IpkGpio *s, uint32_t pending)
{
    unsigned rate = clock_get_hz(s->debounce_clock);

    if (!pending || !rate) {
        timer_del(s->debounce_timer);
    } else if (!timer_pending(s->debounce_timer)) {
        uint64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
        uint64_t tick = muldiv64(now, rate, NANOSECONDS_PER_SECOND) + 1;
        uint64_t deadline = muldiv64(tick, NANOSECONDS_PER_SECOND, rate);

        /* Apply each rising edge at its first representable nanosecond. */
        if (muldiv64(deadline, rate, NANOSECONDS_PER_SECOND) < tick) {
            deadline++;
        }
        timer_mod_ns(s->debounce_timer, deadline);
    }
}

static void gpio_update_debounce(IpkGpio *s)
{
    uint32_t active = gpio_debounce_inputs(s);

    /* The inactive input asynchronously clears the single-edge filter. */
    s->debounce_sampled &= active;
    s->debounce_active &= active;
    gpio_schedule_debounce(s, active & ~s->debounce_active);
}

static void gpio_debounce_sample(void *opaque)
{
    IpkGpio *s = opaque;
    uint32_t previous = gpio_irq_active(s);
    uint32_t active = gpio_debounce_inputs(s);

    s->debounce_active |= s->debounce_sampled & active;
    s->debounce_sampled = active;
    gpio_latch_edges(s, previous);
    gpio_update_irq(s);
    gpio_schedule_debounce(s, active & ~s->debounce_active);
}

static void gpio_debounce_clock_changed(void *opaque, ClockEvent event)
{
    IpkGpio *s = opaque;

    /* A pending deadline belongs to the previous clock's edges. */
    timer_del(s->debounce_timer);
    s->debounce_sampled = s->debounce_active;
    gpio_update_debounce(s);
}

static void gpio_set_levels(IpkGpio *s, uint32_t levels)
{
    uint32_t previous = gpio_irq_active(s);

    s->inputs = levels;
    gpio_update_debounce(s);
    gpio_latch_edges(s, previous);
    gpio_refresh(s);
}

static void gpio_set_pin(void *opaque, int pin, int level)
{
    IpkGpio *s = opaque;

    gpio_set_levels(s, deposit32(s->inputs, pin, 1, level != 0));
}

static uint64_t gpio_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkGpio *s = opaque;

    switch (addr) {
    case GPIO_IRQ_RAW:
        return gpio_irq_raw(s);
    case GPIO_IRQ_STATUS:
        return gpio_irq_status(s);
    case GPIO_IRQ_ACK:
        return 0;
    case GPIO_EXTERNAL:
        return gpio_levels(s);
    default:
        return s->regs[addr / 4];
    }
}

static void gpio_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkGpio *s = opaque;

    switch (addr) {
    case GPIO_IRQ_ACK:
        s->edge_pending &= ~value;
        break;
    case GPIO_IRQ_RAW:
    case GPIO_IRQ_STATUS:
    case GPIO_EXTERNAL:
        return;
    case GPIO_IRQ_ENABLE:
        s->edge_pending &= value;
        /* A disabled source loses its pending edge. */
        /* fall through */
    default:
        s->regs[addr / 4] = value;
        break;
    }
    if (addr == GPIO_DEBOUNCE || addr == GPIO_IRQ_POLARITY) {
        gpio_update_debounce(s);
    }
    gpio_refresh(s);
}

static const MemoryRegionOps gpio_ops = {
    .read = gpio_read,
    .write = gpio_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void gpio_get_inputs(Object *obj, Visitor *v, const char *name,
                            void *opaque, Error **errp)
{
    uint32_t inputs = IPK_GPIO(obj)->inputs;

    visit_type_uint32(v, name, &inputs, errp);
}

static void gpio_set_inputs(Object *obj, Visitor *v, const char *name,
                            void *opaque, Error **errp)
{
    IpkGpio *s = IPK_GPIO(obj);
    uint32_t inputs;

    if (visit_type_uint32(v, name, &inputs, errp)) {
        gpio_set_levels(s, (inputs & ~s->wired_inputs) | (s->inputs & s->wired_inputs));
    }
}

static void gpio_reset(DeviceState *dev)
{
    IpkGpio *s = IPK_GPIO(dev);

    memset(s->regs, 0, sizeof(s->regs));
    s->edge_pending = 0;
    s->debounce_sampled = 0;
    s->debounce_active = 0;
    timer_del(s->debounce_timer);
    gpio_refresh(s);
}

static void gpio_realize(DeviceState *dev, Error **errp)
{
    IpkGpio *s = IPK_GPIO(dev);

    s->inputs = s->input_pullups;
}

static void gpio_init(Object *obj)
{
    IpkGpio *s = IPK_GPIO(obj);
    SysBusDevice *bus = SYS_BUS_DEVICE(obj);

    memory_region_init_io(&s->io, obj, &gpio_ops, s, TYPE_IPK_GPIO, GPIO_SIZE);
    sysbus_init_mmio(bus, &s->io);
    sysbus_init_irq(bus, &s->irq);
    qdev_init_gpio_in(DEVICE(obj), gpio_set_pin, GPIO_PINS);
    qdev_init_gpio_out(DEVICE(obj), s->pins, GPIO_PINS);
    s->debounce_timer = timer_new_ns(QEMU_CLOCK_VIRTUAL, gpio_debounce_sample, s);
    s->debounce_clock = qdev_init_clock_in(DEVICE(obj), "dbclk",
                                          gpio_debounce_clock_changed, s,
                                          ClockUpdate);
}

static void gpio_finalize(Object *obj)
{
    timer_free(IPK_GPIO(obj)->debounce_timer);
}

static const Property gpio_properties[] = {
    DEFINE_PROP_UINT32("wired-inputs", IpkGpio, wired_inputs, 0),
    DEFINE_PROP_UINT32("input-pullups", IpkGpio, input_pullups, 0),
};

static void gpio_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = gpio_realize;
    device_class_set_legacy_reset(dc, gpio_reset);
    device_class_set_props(dc, gpio_properties);
    object_class_property_add(klass, "inputs", "uint32", gpio_get_inputs,
                              gpio_set_inputs, NULL, NULL);
}

static const TypeInfo gpio_type = {
    .name = TYPE_IPK_GPIO,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkGpio),
    .instance_init = gpio_init,
    .instance_finalize = gpio_finalize,
    .class_init = gpio_class_init,
};

static void gpio_register(void)
{
    type_register_static(&gpio_type);
}

type_init(gpio_register)
