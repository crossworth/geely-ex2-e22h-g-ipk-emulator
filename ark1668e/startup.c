/*
 * ARK1668E startup peripherals for the IPK virtual board.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "qemu/bitops.h"
#include "qemu/error-report.h"
#include "qemu/host-utils.h"
#include "qemu/log.h"
#include "qemu/timer.h"
#include "qapi/error.h"
#include "chardev/char.h"
#include "hw/arm/virt.h"
#include "hw/clock.h"
#include "hw/irq.h"
#include "hw/qdev-clock.h"
#include "hw/qdev-properties.h"
#include "hw/sysbus.h"
#include "exec/address-spaces.h"
#include "system/block-backend.h"
#include "system/reset.h"
#include "system/runstate.h"
#include "system/watchdog.h"
#include "target/arm/cpu.h"
#include "target/arm/arm-powerctl.h"
#include "ipk-i2s.h"
#include <libfdt.h>

enum {
    BOOT_SRAM = 0x00300000,
    BOOT_SRAM_SIZE = 0x8000,
    DRAM_BASE = 0x40000000,
    DRAM_END = 0x60000000,
    ZIMAGE_ENTRY = 0x42100000,
    MAX_HANDOFF_DTB = 1024 * 1024,
    SREG_STRAPS = 0x000,
    RECOVERY_SHIFT = 2,
    RECOVERY_MASK = 3 << RECOVERY_SHIFT,
    SREG_CLK_SEL = 0x040,
    SREG_APB_CLK_EN = 0x048,
    SREG_LCD_CLK = 0x054,
    SREG_GPIO_DBCLK = 0x060,
    SREG_DEVICE_CLK_CFG3 = 0x06c,
    SREG_RST_B = 0x078,
    SREG_I2S1_NCO = 0x19c,
    SREG_CPU1 = 0x208,
    SREG_SPI_CLK = 0x228,
    SREG_LCD_PLL0 = 0x28c,
    SREG_LCD_PLL1 = 0x290,
    SREG_AXI_PLL = 0x298,
    SREG_AHB_PLL = 0x29c,
    SREG_APB_PLL = 0x2a0,
    SREG_AUDIO_PLL = 0x2a4,
    SREG_DDR_PLL = 0x2a8,
    SREG_TV_PLL = 0x2ac,
    SREG_MAC_PLL0 = 0x2b4,
    SREG_MAC_PLL1 = 0x2b8,
    PLL_ENABLE = 1 << 17,
    SSCG_POWER_DOWN = 1 << 27,
    SPI_CLK_GATE = 1 << 24,
    RTC_CLK_GATE = 1 << 6,
    I2S1_USE_AUDIO_PLL = 1 << 2,
    DDR_RESET_N = 1 << 1,
    DDR_MCSR = 0x004,
    DDR_INIT_START = 1 << 0,
    DDR_INIT_DONE = 1 << 8,
    DDR_PHY_CONFIG = 0x020,
    DDR_PHY_LOCK = 3u << 24,
    DDR_INIT_WAIT1 = 0x0a8,
    DDR_INIT_WAIT2 = 0x0ac,
    XTAL_RATE = 24000000,
    RTC_XTAL_RATE = 32768,
    TIMER_BASE = 0xe8600000,
    TIMER_CHANNEL_SIZE = 0x14,
    TIMER_COMMON_BASE = 0xa0,
    TIMER_COMMON_EOI = 0x04,
    TIMER_COMMON_RAW_STATUS = 0x08,
    TIMER_COMMON_SIZE = 0x0c,
    TIMER_RATE = XTAL_RATE,
    TIMER_ENABLE = 1,
    TIMER_PERIODIC = 2,
    TIMER_MASK = 4,
    WDT_ENABLE = 1,
    WDT_RESET = 2,
    WDT_INTERRUPT = 4,
    WDT_DIV_MASK = 3 << 4,
    RTC_ANAWEN = 0x04,
    RTC_ANACTL = 0x08,
    RTC_CNTH = 0x24,
    RTC_COUNTER_ENABLE = 1,
    RTC_ANALOG_WRITE = 1,
    RTC_COUNTER_WRITE = 1 << 7,
    GPIO_BASE = 0xe4600000,
    GPIO_BANK_SIZE = 0x80,
    ECSPI_GPIO_BANK = 5,
    ECSPI_CS_PIN = 1,
    ECSPI_READY_PIN = 31,
    TFT_GPIO_BANK = 5,
    TFT_RESET_PIN = 26,
    TFT_STANDBY_PIN = 27,
};

#define GPIO_DBCLK_XTAL (1u << 31)

typedef struct IpkTimer {
    MemoryRegion io;
    QEMUTimer *alarm;
    qemu_irq irq;
    int64_t start;
    uint64_t cycle_start;
    uint32_t load;
    uint32_t reload;
    uint32_t control;
    bool pending;
} IpkTimer;

typedef struct IpkWatchdog {
    MemoryRegion io;
    QEMUTimer *alarm;
    qemu_irq irq;
    int64_t start;
    uint64_t cycles_left;
    uint32_t cycle_fraction;
    uint32_t rate;
    uint32_t control;
    uint16_t prescale;
    uint16_t count;
    bool pending;
} IpkWatchdog;

typedef struct IpkRtc {
    MemoryRegion io;
    int64_t start_ns;
    uint64_t time_ns;
    uint32_t write_enable;
    bool running;
} IpkRtc;

typedef struct IpkStartup {
    MemoryRegion sram, sreg_io, ddr_io;
    MemoryRegion timer_common_io;
    Clock *gpio_debounce_clock, *ecspi_clock, *i2s1_clock;
    Clock *lcd_pixel_clock;
    DeviceState *i2s1;
    uint32_t sreg[0x1000 / 4];
    uint32_t ddr[0x200 / 4];
    QEMUTimer *ddr_init_alarm;
    int64_t ddr_init_sample;
    uint64_t ddr_init_remaining;
    uint8_t recovery_straps;
    IpkTimer timers[2];
    IpkWatchdog watchdog;
    IpkRtc rtc;
} IpkStartup;

static void watchdog_set_rate(IpkWatchdog *s, uint32_t rate);

static uint32_t pll_rate(uint32_t config)
{
    uint32_t ms = extract32(config, 0, 3);
    uint32_t ns = extract32(config, 3, 9);
    uint32_t ps = extract32(config, 12, 5);

    return config & PLL_ENABLE ?
           XTAL_RATE / MAX(1, ms) * MAX(1, ns) / MAX(1, ps) / 2 : 0;
}

static uint32_t sscg_rate(uint32_t cfg0, uint32_t cfg1)
{
    uint32_t nr = extract32(cfg0, 15, 7);
    uint32_t nfx = extract32(cfg1, 15, 9);
    uint32_t nff = extract32(cfg1, 0, 15);
    uint32_t od = extract32(cfg1, 24, 3);
    uint32_t input = XTAL_RATE / MAX(1, nr);

    if (cfg1 & SSCG_POWER_DOWN) {
        return 0;
    }
    return (input * (uint64_t)nfx + ((uint64_t)input * nff >> 15)) >> od;
}

static uint32_t apb_rate(IpkStartup *s)
{
    uint32_t select = s->sreg[SREG_CLK_SEL / 4];
    uint32_t divider = extract32(select, 4, 4) + 1;

    /* The APB mux uses one-hot inputs after the APB PLL selection. */
    switch (extract32(select, 0, 4)) {
    case 0:
        return pll_rate(s->sreg[SREG_APB_PLL / 4]) / divider;
    case 1:
        return pll_rate(s->sreg[SREG_AXI_PLL / 4]) / divider;
    case 2:
        return sscg_rate(s->sreg[SREG_MAC_PLL0 / 4],
                         s->sreg[SREG_MAC_PLL1 / 4]) / divider;
    case 4:
        return XTAL_RATE / divider;
    default:
        return 0;
    }
}

static unsigned ecspi_rate(IpkStartup *s)
{
    uint32_t select = s->sreg[SREG_SPI_CLK / 4];
    uint32_t divider = 2 * (extract32(select, 0, 4) + 1);

    if (!(s->sreg[SREG_APB_CLK_EN / 4] & SPI_CLK_GATE)) {
        return 0;
    }

    switch (extract32(select, 4, 4)) {
    case 0:
        return pll_rate(s->sreg[SREG_AHB_PLL / 4]) / divider;
    case 1:
        return pll_rate(s->sreg[SREG_AXI_PLL / 4]) / divider;
    case 2:
        return pll_rate(s->sreg[SREG_APB_PLL / 4]) / divider;
    case 4:
        return XTAL_RATE / divider;
    default:
        return 0;
    }
}

static unsigned gpio_debounce_rate(IpkStartup *s)
{
    if (s->sreg[SREG_GPIO_DBCLK / 4] & GPIO_DBCLK_XTAL) {
        return XTAL_RATE;
    }
    return s->sreg[SREG_APB_CLK_EN / 4] & RTC_CLK_GATE ? RTC_XTAL_RATE : 0;
}

static uint32_t i2s1_clock_rate(IpkStartup *s)
{
    return s->sreg[SREG_DEVICE_CLK_CFG3 / 4] & I2S1_USE_AUDIO_PLL ?
           pll_rate(s->sreg[SREG_AUDIO_PLL / 4]) : XTAL_RATE;
}

static uint32_t ddr_clock_rate(IpkStartup *s)
{
    uint32_t config = s->sreg[SREG_DEVICE_CLK_CFG3 / 4];

    /* DEVICE_CLK_CFG3 selects the DDR PLL with source 2 in the SPL. */
    return extract32(config, 18, 3) == 2 ?
           pll_rate(s->sreg[SREG_DDR_PLL / 4]) /
           (extract32(config, 22, 4) + 1) : 0;
}

static void ddr_init_complete(void *opaque)
{
    IpkStartup *s = opaque;

    s->ddr_init_remaining = 0;
    s->ddr[DDR_MCSR / 4] |= DDR_INIT_DONE;
}

static void ddr_init_schedule(IpkStartup *s, int64_t now, uint32_t rate)
{
    s->ddr_init_sample = now;
    if (s->ddr_init_remaining && rate) {
        timer_mod_ns(s->ddr_init_alarm,
                     now + DIV_ROUND_UP(s->ddr_init_remaining, rate));
    } else {
        timer_del(s->ddr_init_alarm);
    }
}

static void ddr_init_change_clock(IpkStartup *s, uint32_t old_rate)
{
    uint32_t rate = ddr_clock_rate(s);
    int64_t now;
    uint64_t elapsed;

    if (rate == old_rate) {
        return;
    }
    now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    elapsed = now - s->ddr_init_sample;
    if (old_rate && elapsed >= DIV_ROUND_UP(s->ddr_init_remaining, old_rate)) {
        ddr_init_complete(s);
    } else {
        s->ddr_init_remaining -= elapsed * old_rate;
    }
    ddr_init_schedule(s, now, rate);
}

static uint32_t lcd_pixel_rate(IpkStartup *s)
{
    uint32_t select = s->sreg[SREG_LCD_CLK / 4];
    unsigned prediv = MAX(1, extract32(select, 4, 3));
    unsigned div = MAX(1, extract32(select, 19, 4));
    uint32_t rate;

    switch (extract32(select, 7, 4)) {
    case 0:
        rate = sscg_rate(s->sreg[SREG_LCD_PLL0 / 4],
                         s->sreg[SREG_LCD_PLL1 / 4]);
        break;
    case 1:
        rate = pll_rate(s->sreg[SREG_AXI_PLL / 4]);
        break;
    case 2:
        rate = pll_rate(s->sreg[SREG_TV_PLL / 4]);
        break;
    case 4:
        rate = XTAL_RATE;
        break;
    default:
        return 0;
    }

    return rate / prediv / div;
}

static uint64_t sreg_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkStartup *s = opaque;
    uint32_t value = s->sreg[addr / 4];

    if (addr == SREG_STRAPS) {
        value = (value & ~RECOVERY_MASK) | (s->recovery_straps << RECOVERY_SHIFT);
    }
    return value;
}

static void sreg_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkStartup *s = opaque;
    uint32_t old = s->sreg[addr / 4];
    bool ddr_clock_changed = s->ddr_init_remaining &&
                            (addr == SREG_DEVICE_CLK_CFG3 || addr == SREG_DDR_PLL);
    uint32_t old_ddr_rate = ddr_clock_changed ? ddr_clock_rate(s) : 0;

    s->sreg[addr / 4] = value;
    switch (addr) {
    case SREG_APB_CLK_EN:
    case SREG_SPI_CLK:
    case SREG_AXI_PLL:
    case SREG_AHB_PLL:
    case SREG_APB_PLL:
        clock_update_hz(s->ecspi_clock, ecspi_rate(s));
        break;
    case SREG_DEVICE_CLK_CFG3:
    case SREG_AUDIO_PLL:
        clock_update_hz(s->i2s1_clock, i2s1_clock_rate(s));
        break;
    case SREG_I2S1_NCO:
        ipk_i2s_set_nco(s->i2s1, value);
        break;
    }
    switch (addr) {
    case SREG_CLK_SEL:
    case SREG_AXI_PLL:
    case SREG_APB_PLL:
    case SREG_MAC_PLL0:
    case SREG_MAC_PLL1:
        watchdog_set_rate(&s->watchdog, apb_rate(s));
        break;
    }
    switch (addr) {
    case SREG_LCD_CLK:
    case SREG_LCD_PLL0:
    case SREG_LCD_PLL1:
    case SREG_AXI_PLL:
    case SREG_TV_PLL:
        clock_update_hz(s->lcd_pixel_clock, lcd_pixel_rate(s));
        break;
    }
    if ((addr == SREG_GPIO_DBCLK && ((old ^ value) & GPIO_DBCLK_XTAL)) ||
        (addr == SREG_APB_CLK_EN && ((old ^ value) & RTC_CLK_GATE))) {
        clock_update_hz(s->gpio_debounce_clock, gpio_debounce_rate(s));
    }
    if (ddr_clock_changed) {
        ddr_init_change_clock(s, old_ddr_rate);
    }
    if (addr == SREG_RST_B && ((old ^ value) & DDR_RESET_N)) {
        s->ddr[DDR_PHY_CONFIG / 4] &= ~DDR_PHY_LOCK;
        if (value & DDR_RESET_N) {
            s->ddr[DDR_PHY_CONFIG / 4] |= DDR_PHY_LOCK;
        } else {
            timer_del(s->ddr_init_alarm);
            s->ddr_init_remaining = 0;
            s->ddr[DDR_MCSR / 4] &= ~(DDR_INIT_START | DDR_INIT_DONE);
        }
    }
    if (addr == SREG_CPU1 && !(old & 0x80) && (value & 0x80)) {
        /* The original Linux writes the secondary entry trampoline here. */
        arm_set_cpu_on(1, BOOT_SRAM, 0, 1, false);
    }
}

static uint64_t ddr_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkStartup *s = opaque;

    return s->ddr[addr / 4];
}

static void ddr_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkStartup *s = opaque;

    if (addr == DDR_PHY_CONFIG) {
        value = (value & ~DDR_PHY_LOCK) | (s->ddr[addr / 4] & DDR_PHY_LOCK);
    }
    if (addr == DDR_MCSR) {
        value = (value & ~DDR_INIT_DONE) | (s->ddr[addr / 4] & DDR_INIT_DONE);
        if ((value & DDR_INIT_START) && !s->ddr_init_remaining &&
            (s->sreg[SREG_RST_B / 4] & DDR_RESET_N)) {
            uint64_t cycles = (uint64_t)s->ddr[DDR_INIT_WAIT1 / 4] +
                              s->ddr[DDR_INIT_WAIT2 / 4];

            value &= ~DDR_INIT_DONE;
            /* Use scaled cycles to preserve phase through clock changes. */
            s->ddr_init_remaining = MAX(1, cycles) * NANOSECONDS_PER_SECOND;
            ddr_init_schedule(s, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL),
                              ddr_clock_rate(s));
        }
    }
    s->ddr[addr / 4] = value;
}

static uint64_t timer_ticks(uint64_t elapsed_ns)
{
    return muldiv64(elapsed_ns, TIMER_RATE, NANOSECONDS_PER_SECOND);
}

static void timer_schedule(IpkTimer *s)
{
    uint64_t ticks = s->cycle_start + s->reload + 1;
    uint64_t elapsed_ns = muldiv64(ticks, NANOSECONDS_PER_SECOND, TIMER_RATE);

    /* Round up the deadline without shifting the phase of later cycles. */
    if (timer_ticks(elapsed_ns) < ticks) {
        elapsed_ns++;
    }
    timer_mod_ns(s->alarm, s->start + elapsed_ns);
}

static bool timer_interrupt_pending(const IpkTimer *s)
{
    return s->pending && !(s->control & TIMER_MASK);
}

static void timer_update_irq(IpkTimer *s)
{
    qemu_set_irq(s->irq, timer_interrupt_pending(s));
}

static void timer_clear_irq(IpkTimer *s)
{
    s->pending = false;
    timer_update_irq(s);
}

static void timer_expire(void *opaque)
{
    IpkTimer *s = opaque;
    uint64_t ticks = timer_ticks(qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) -
                                 s->start);
    uint64_t period;

    s->cycle_start += (uint64_t)s->reload + 1;
    s->reload = (s->control & TIMER_PERIODIC) ? s->load : UINT32_MAX;
    period = (uint64_t)s->reload + 1;
    s->cycle_start += (ticks - s->cycle_start) / period * period;
    s->pending = true;
    timer_update_irq(s);
    timer_schedule(s);
}

static uint64_t timer_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkTimer *s = opaque;

    switch (addr) {
    case 0:
        return s->load;
    case 4:
        if (s->control & TIMER_ENABLE) {
            uint64_t ticks = timer_ticks(qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) -
                                         s->start) - s->cycle_start;

            return s->reload - MIN(ticks, s->reload);
        }
        return 0;
    case 8:
        return s->control;
    case 0xc:
        timer_clear_irq(s);
        return 0;
    case 0x10:
        return timer_interrupt_pending(s);
    default:
        return 0;
    }
}

static void timer_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkTimer *s = opaque;
    uint32_t old = s->control;

    if (addr == 0) {
        s->load = value;
        return;
    }
    if (addr != 8) {
        return;
    }
    s->control = value & 7;

    if (!(s->control & TIMER_ENABLE)) {
        timer_del(s->alarm);
        s->pending = false;
    } else if (!(old & TIMER_ENABLE)) {
        /* Both modes begin with the programmed count. */
        s->start = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
        s->cycle_start = 0;
        s->reload = s->load;
        timer_schedule(s);
    }
    timer_update_irq(s);
}

static uint64_t timer_common_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkStartup *s = opaque;
    uint32_t status = 0;

    for (unsigned i = 0; i < ARRAY_SIZE(s->timers); i++) {
        IpkTimer *timer = &s->timers[i];

        if (addr == TIMER_COMMON_EOI) {
            timer_clear_irq(timer);
        } else if (addr == TIMER_COMMON_RAW_STATUS ? timer->pending :
                   timer_interrupt_pending(timer)) {
            status |= BIT(i);
        }
    }
    return status;
}

static void timer_common_write(void *opaque, hwaddr addr, uint64_t value,
                               unsigned size)
{
}

static uint32_t watchdog_divider(IpkWatchdog *s)
{
    return MAX(1, s->prescale) << (4 + ((s->control >> 4) & 3));
}

static uint64_t watchdog_elapsed(IpkWatchdog *s, int64_t now,
                                 uint32_t *cycle_fraction)
{
    uint64_t elapsed = now - s->start;
    uint64_t scaled = elapsed % NANOSECONDS_PER_SECOND * s->rate +
                      s->cycle_fraction;

    *cycle_fraction = scaled % NANOSECONDS_PER_SECOND;
    return elapsed / NANOSECONDS_PER_SECOND * s->rate +
           scaled / NANOSECONDS_PER_SECOND;
}

static void watchdog_schedule(IpkWatchdog *s)
{
    int64_t fraction, remaining, start;
    uint64_t seconds;

    if (!s->rate || !s->cycles_left) {
        timer_del(s->alarm);
        return;
    }

    /* Keep fractional input cycles when the APB clock changes speed. */
    fraction = (int64_t)(s->cycles_left % s->rate) * NANOSECONDS_PER_SECOND -
               s->cycle_fraction;
    seconds = s->cycles_left / s->rate;
    if (seconds > (INT64_MAX - s->start) / NANOSECONDS_PER_SECOND) {
        timer_mod_ns(s->alarm, INT64_MAX);
        return;
    }
    start = s->start + seconds * NANOSECONDS_PER_SECOND;
    remaining = fraction / s->rate + (fraction % s->rate > 0);
    timer_mod_ns(s->alarm, start + MIN(remaining, INT64_MAX - start));
}

static void watchdog_reload(IpkWatchdog *s)
{
    s->cycles_left = MAX(1, s->count) * (uint64_t)watchdog_divider(s);
    s->cycle_fraction = 0;
    s->start = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
    watchdog_schedule(s);
}

static void watchdog_expire(void *opaque)
{
    IpkWatchdog *s = opaque;

    s->cycles_left = 0;
    s->pending = true;
    qemu_set_irq(s->irq, !!(s->control & WDT_INTERRUPT));
    if (s->control & WDT_RESET) {
        watchdog_perform_action();
    }
}

static void watchdog_set_rate(IpkWatchdog *s, uint32_t rate)
{
    if (s->rate == rate) {
        return;
    }
    if (s->cycles_left) {
        int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);
        uint64_t elapsed = watchdog_elapsed(s, now, &s->cycle_fraction);

        s->start = now;
        if (elapsed >= s->cycles_left) {
            timer_del(s->alarm);
            watchdog_expire(s);
        } else {
            s->cycles_left -= elapsed;
        }
    }
    s->rate = rate;
    watchdog_schedule(s);
}

static uint64_t watchdog_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkWatchdog *s = opaque;

    switch (addr) {
    case 0x00:
        return s->control;
    case 0x04:
        return s->prescale;
    case 0x08:
        return s->count;
    case 0x0c:
        if (s->cycles_left && s->count) {
            uint32_t fraction;
            uint64_t elapsed = watchdog_elapsed(
                s, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL), &fraction);
            uint64_t remaining = s->cycles_left - MIN(s->cycles_left, elapsed);

            return DIV_ROUND_UP(remaining, watchdog_divider(s));
        }
        return 0;
    case 0x10:
        return s->pending;
    default:
        return 0;
    }
}

static void watchdog_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkWatchdog *s = opaque;
    uint32_t old = s->control;

    switch (addr) {
    case 0x00:
        s->control = value & (WDT_ENABLE | WDT_RESET | WDT_INTERRUPT |
                              WDT_DIV_MASK);
        break;
    case 0x04:
        s->prescale = value;
        break;
    case 0x08:
        s->count = value;
        break;
    case 0x10:
        s->pending = false;
        qemu_irq_lower(s->irq);
        return;
    default:
        return;
    }

    if (!(s->control & WDT_ENABLE)) {
        timer_del(s->alarm);
        s->cycles_left = 0;
    } else if (addr != 0 ||
               ((old ^ s->control) & (WDT_ENABLE | WDT_DIV_MASK))) {
        watchdog_reload(s);
    }
    qemu_set_irq(s->irq, s->pending && (s->control & WDT_INTERRUPT));
}

static uint64_t rtc_now(IpkRtc *s, int64_t now)
{
    return s->time_ns + (s->running ? now - s->start_ns : 0);
}

static uint64_t rtc_read(void *opaque, hwaddr addr, unsigned size)
{
    IpkRtc *s = opaque;

    switch (addr) {
    case RTC_ANAWEN:
        return s->write_enable;
    case RTC_ANACTL:
        return s->running ? RTC_COUNTER_ENABLE : 0;
    case RTC_CNTH:
        return (uint32_t)(rtc_now(s, qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL)) /
                          NANOSECONDS_PER_SECOND);
    default:
        return 0;
    }
}

static void rtc_write(void *opaque, hwaddr addr, uint64_t value, unsigned size)
{
    IpkRtc *s = opaque;

    switch (addr) {
    case RTC_ANAWEN:
        s->write_enable = value & (RTC_ANALOG_WRITE | RTC_COUNTER_WRITE);
        break;
    case RTC_ANACTL:
        if ((s->write_enable & RTC_ANALOG_WRITE) &&
            s->running != !!(value & RTC_COUNTER_ENABLE)) {
            int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

            s->time_ns = rtc_now(s, now);
            s->start_ns = now;
            s->running = value & RTC_COUNTER_ENABLE;
        }
        break;
    case RTC_CNTH:
        if (s->write_enable & RTC_COUNTER_WRITE) {
            /* CNTH sets the seconds field while the oscillator keeps phase. */
            int64_t now = qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL);

            s->time_ns = (uint32_t)value * (uint64_t)NANOSECONDS_PER_SECOND +
                         rtc_now(s, now) % NANOSECONDS_PER_SECOND;
            s->start_ns = now;
        }
        break;
    }
}

#define WORD_IO(prefix) {                            \
    .read = prefix ## _read, .write = prefix ## _write, \
    .endianness = DEVICE_LITTLE_ENDIAN,                \
    .valid = { .min_access_size = 4, .max_access_size = 4 }, \
    .impl = { .min_access_size = 4, .max_access_size = 4 },  \
}

static const MemoryRegionOps sreg_ops = WORD_IO(sreg);
static const MemoryRegionOps ddr_ops = WORD_IO(ddr);
static const MemoryRegionOps timer_ops = WORD_IO(timer);
static const MemoryRegionOps timer_common_ops = WORD_IO(timer_common);
static const MemoryRegionOps watchdog_ops = WORD_IO(watchdog);
static const MemoryRegionOps rtc_ops = WORD_IO(rtc);
static void startup_reset(void *opaque)
{
    IpkStartup *s = opaque;

    memset(s->sreg, 0, sizeof(s->sreg));
    memset(s->ddr, 0, sizeof(s->ddr));
    timer_del(s->ddr_init_alarm);
    s->ddr_init_remaining = 0;
    /* Reset the write permissions while the backup counter keeps running. */
    s->rtc.write_enable = 0;
    clock_update_hz(s->gpio_debounce_clock, 0);
    clock_update_hz(s->ecspi_clock, 0);
    ipk_i2s_set_nco(s->i2s1, 0);
    clock_update_hz(s->i2s1_clock, i2s1_clock_rate(s));
    clock_update_hz(s->lcd_pixel_clock, 0);

    for (unsigned i = 0; i < ARRAY_SIZE(s->timers); i++) {
        IpkTimer *t = &s->timers[i];

        timer_del(t->alarm);
        t->load = 0;
        t->control = 0;
        t->pending = false;
        timer_update_irq(t);
    }

    timer_del(s->watchdog.alarm);
    s->watchdog.cycles_left = 0;
    s->watchdog.rate = apb_rate(s);
    s->watchdog.control = 0;
    s->watchdog.prescale = 0;
    s->watchdog.count = 0;
    s->watchdog.pending = false;
    qemu_irq_lower(s->watchdog.irq);
}

static void map_io(VirtMachineState *vms, MemoryRegion *region,
                   const MemoryRegionOps *ops, void *opaque, const char *name,
                   hwaddr address, size_t size)
{
    memory_region_init_io(region, OBJECT(vms), ops, opaque, name, size);
    memory_region_add_subregion(get_system_memory(), address, region);
}

static void ipk_kernel_handoff(ARMCPU *cpu)
{
    static const char *const disabled[] = {
        "/soc/i2s-adc@e4000000",
        "/soc/i2s2-dac@e4800000",
    };
    VirtMachineState *vms = VIRT_MACHINE(qdev_get_machine());
    Object *mali = object_resolve_path_component(OBJECT(vms), "ipk-mali");
    hwaddr addr = cpu->env.regs[2];
    struct fdt_header header;
    uint32_t size;
    int gpu_node;
    g_autofree uint8_t *fdt = NULL;
    int err;

    if (cpu->env.regs[0] != 0 || (addr & 7) || addr < DRAM_BASE ||
        addr > DRAM_END - sizeof(header) ||
        address_space_read(&address_space_memory, addr, MEMTXATTRS_UNSPECIFIED,
                           &header, sizeof(header)) != MEMTX_OK ||
        fdt_check_header(&header)) {
        return;
    }
    size = fdt_totalsize(&header);
    if (size < sizeof(header) || size > MAX_HANDOFF_DTB || size > DRAM_END - addr) {
        return;
    }
    fdt = g_malloc(size);
    if (address_space_read(&address_space_memory, addr, MEMTXATTRS_UNSPECIFIED,
                           fdt, size) != MEMTX_OK || fdt_check_full(fdt, size)) {
        return;
    }
    for (size_t i = 0; i < ARRAY_SIZE(disabled); i++) {
        int node = fdt_path_offset(fdt, disabled[i]);

        if (node == -FDT_ERR_NOTFOUND) {
            continue;
        }
        err = node < 0 ? node : fdt_setprop_string(fdt, node, "status", "disabled");
        if (err) {
            goto fail;
        }
    }
    gpu_node = fdt_path_offset(fdt, "/soc/gpu@e9000000");
    if (gpu_node >= 0) {
        bool enabled = mali && object_property_get_bool(mali, "enabled", &error_abort);

        err = fdt_setprop_string(fdt, gpu_node, "status", enabled ? "okay" : "disabled");
        if (err) {
            goto fail;
        }
    }
    if (vms->ipk_boot_args && vms->ipk_boot_args[0]) {
        int node = fdt_path_offset(fdt, "/chosen");
        int len;
        const char *old;
        g_autofree char *suffix = g_strconcat(" ", vms->ipk_boot_args, NULL);
        g_autofree char *args = NULL;

        if (node == -FDT_ERR_NOTFOUND) {
            node = fdt_add_subnode(fdt, 0, "chosen");
        }
        if (node < 0) {
            err = node;
            goto fail;
        }
        old = fdt_getprop(fdt, node, "bootargs", &len);
        if (!old || len <= 0 || old[len - 1] != '\0') {
            args = g_strdup(vms->ipk_boot_args);
        } else if (strcmp(old, vms->ipk_boot_args) && !g_str_has_suffix(old, suffix)) {
            args = g_strconcat(old, suffix, NULL);
        }
        if (args && (err = fdt_setprop_string(fdt, node, "bootargs", args))) {
            goto fail;
        }
    }
    address_space_write(&address_space_memory, addr, MEMTXATTRS_UNSPECIFIED,
                        fdt, size);
    return;

fail:
    qemu_log_mask(LOG_GUEST_ERROR, "IPK kernel handoff DTB: %s\n", fdt_strerror(err));
}

static void ipk_bootstrap_reset(void *opaque)
{
    BlockBackend *emmc = opaque;
    uint8_t spl[BOOT_SRAM_SIZE];

    if (blk_pread(emmc, 0, sizeof(spl), spl, 0) < 0 ||
        memcmp(spl + 4, "ARKB", 4) ||
        address_space_write(&address_space_memory, BOOT_SRAM,
                            MEMTXATTRS_UNSPECIFIED, spl, sizeof(spl)) != MEMTX_OK) {
        error_report("IPK eMMC: failed to load the ARKB bootstrap into SRAM");
        qemu_system_shutdown_request_with_code(SHUTDOWN_CAUSE_GUEST_PANIC, EXIT_FAILURE);
        return;
    }
    cpu_set_pc(qemu_get_cpu(0), BOOT_SRAM);
}

void ipk_register_bootstrap(BlockBackend *emmc)
{
    /* Register after arm_load_kernel() has installed the CPU reset handlers. */
    qemu_register_reset(ipk_bootstrap_reset, emmc);
}

static void ipk_create_gpio(VirtMachineState *vms, DeviceState *ecspi,
                            DeviceState *lcdc, Clock *debounce_clock)
{
    static const unsigned spi[] = { 1, 46, 47, 48, 49, 50 };

    for (unsigned bank = 0; bank < ARRAY_SIZE(spi); bank++) {
        g_autofree char *name = g_strdup_printf("ipk-gpio%u", bank);
        DeviceState *dev = qdev_new("ipk-gpio");
        SysBusDevice *bus = SYS_BUS_DEVICE(dev);

        if (bank == ECSPI_GPIO_BANK) {
            qdev_prop_set_uint32(dev, "input-pullups", 1u << ECSPI_CS_PIN);
            qdev_prop_set_uint32(dev, "wired-inputs",
                                 (1u << ECSPI_CS_PIN) | (1u << ECSPI_READY_PIN));
        }
        object_property_add_child(OBJECT(vms), name, OBJECT(dev));
        qdev_connect_clock_in(dev, "dbclk", debounce_clock);
        sysbus_realize_and_unref(bus, &error_fatal);
        sysbus_mmio_map(bus, 0, GPIO_BASE + bank * GPIO_BANK_SIZE);
        sysbus_connect_irq(bus, 0, qdev_get_gpio_in(vms->gic, spi[bank]));

        if (bank == ECSPI_GPIO_BANK) {
            qdev_connect_gpio_out_named(ecspi, "ready", 0,
                                       qdev_get_gpio_in(dev, ECSPI_READY_PIN));
            qdev_connect_gpio_out(dev, ECSPI_CS_PIN,
                                 qdev_get_gpio_in_named(ecspi, "cs", 0));
        }
        if (bank == TFT_GPIO_BANK) {
            qdev_connect_gpio_out(dev, TFT_RESET_PIN, qdev_get_gpio_in_named(lcdc, "panel", 0));
            qdev_connect_gpio_out(dev, TFT_STANDBY_PIN, qdev_get_gpio_in_named(lcdc, "panel", 1));
        }
    }
}

void ipk_create_startup(VirtMachineState *vms, DeviceState *dmac)
{
    static const unsigned mali_spi[] = { 32, 51, 53, 54, 55, 56 };
    IpkStartup *s = g_new0(IpkStartup, 1);
    DeviceState *ecspi = qdev_new("ipk-ecspi");
    SysBusDevice *ecspi_bus = SYS_BUS_DEVICE(ecspi);
    Chardev *spi = qemu_chr_find("ipk-spi-link");
    DeviceState *i2s = qdev_new(TYPE_IPK_I2S);
    SysBusDevice *i2s_bus = SYS_BUS_DEVICE(i2s);
    SysBusDevice *mali = SYS_BUS_DEVICE(qdev_new("ipk-mali"));
    DeviceState *lcdc = qdev_new("ipk-lcdc");
    SysBusDevice *lcdc_bus = SYS_BUS_DEVICE(lcdc);
    ARMCPU *cpu = ARM_CPU(qemu_get_cpu(0));

    s->recovery_straps = vms->ipk_recovery;
    cpu->boot_handoff_pc = ZIMAGE_ENTRY;
    cpu->boot_handoff = ipk_kernel_handoff;

    s->lcd_pixel_clock = clock_new(OBJECT(vms), "ipk-lcd-pixel-clock");
    qdev_connect_clock_in(lcdc, "pixel", s->lcd_pixel_clock);
    sysbus_realize_and_unref(lcdc_bus, &error_fatal);
    sysbus_mmio_map(lcdc_bus, 0, 0xe0500000);
    sysbus_connect_irq(lcdc_bus, 0, qdev_get_gpio_in(vms->gic, 9));
    sysbus_create_simple("ipk-axi-scale", 0xe0700000,
                         qdev_get_gpio_in(vms->gic, 30));
    sysbus_create_simple("ipk-vdec", 0xe0900000,
                         qdev_get_gpio_in(vms->gic, 24));
    object_property_add_child(OBJECT(vms), "ipk-mali", OBJECT(mali));
    sysbus_realize_and_unref(mali, &error_fatal);
    sysbus_mmio_map(mali, 0, 0xe9000000);
    for (unsigned i = 0; i < ARRAY_SIZE(mali_spi); i++) {
        sysbus_connect_irq(mali, i, qdev_get_gpio_in(vms->gic, mali_spi[i]));
    }
    object_property_set_link(OBJECT(i2s), "dmac", OBJECT(dmac), &error_fatal);
    s->i2s1 = i2s;
    s->i2s1_clock = clock_new(OBJECT(vms), "ipk-i2s1-clock");
    qdev_connect_clock_in(i2s, "nco-parent", s->i2s1_clock);
    sysbus_realize_and_unref(i2s_bus, &error_fatal);
    sysbus_mmio_map(i2s_bus, 0, 0xe4200000);
    sysbus_connect_irq(i2s_bus, 0, qdev_get_gpio_in(vms->gic, 19));
    qdev_connect_gpio_out_named(i2s, "rx-dma", 0,
                               qdev_get_gpio_in_named(dmac, "request", 25));
    qdev_connect_gpio_out_named(i2s, "tx-dma", 0,
                               qdev_get_gpio_in_named(dmac, "request", 26));

    if (spi) {
        qdev_prop_set_chr(ecspi, "chardev", spi);
    }
    s->ecspi_clock = clock_new(OBJECT(vms), "ipk-ecspi-clock");
    qdev_connect_clock_in(ecspi, "per", s->ecspi_clock);
    sysbus_realize_and_unref(ecspi_bus, &error_fatal);
    sysbus_mmio_map(ecspi_bus, 0, 0xe4f00000);
    sysbus_connect_irq(ecspi_bus, 0, qdev_get_gpio_in(vms->gic, 60));
    s->gpio_debounce_clock = clock_new(OBJECT(vms), "ipk-gpio-dbclk");
    ipk_create_gpio(vms, ecspi, lcdc, s->gpio_debounce_clock);
    memory_region_init_ram_nomigrate(&s->sram, OBJECT(vms),
                                      "ipk.boot-sram", BOOT_SRAM_SIZE, &error_fatal);
    memory_region_add_subregion_overlap(get_system_memory(), BOOT_SRAM,
                                         &s->sram, 1);
    map_io(vms, &s->sreg_io, &sreg_ops, s, "ipk.sreg", 0xe4900000,
           sizeof(s->sreg));
    s->ddr_init_alarm = timer_new_ns(QEMU_CLOCK_VIRTUAL, ddr_init_complete, s);
    map_io(vms, &s->ddr_io, &ddr_ops, s, "ipk.ddr", 0xe9100000,
           sizeof(s->ddr));

    for (unsigned i = 0; i < ARRAY_SIZE(s->timers); i++) {
        IpkTimer *t = &s->timers[i];

        t->alarm = timer_new_ns(QEMU_CLOCK_VIRTUAL, timer_expire, t);
        t->irq = qdev_get_gpio_in(vms->gic, 7 + i);
        map_io(vms, &t->io, &timer_ops, t, i ? "ipk.timer1" : "ipk.timer0",
               TIMER_BASE + i * TIMER_CHANNEL_SIZE, TIMER_CHANNEL_SIZE);
    }
    map_io(vms, &s->timer_common_io, &timer_common_ops, s, "ipk.timer-common",
           TIMER_BASE + TIMER_COMMON_BASE, TIMER_COMMON_SIZE);

    s->watchdog.alarm = timer_new_ns(QEMU_CLOCK_VIRTUAL, watchdog_expire,
                                     &s->watchdog);
    s->watchdog.irq = qdev_get_gpio_in(vms->gic, 3);
    map_io(vms, &s->watchdog.io, &watchdog_ops, &s->watchdog, "ipk.wdt",
           0xe4b00000, 0x20);
    map_io(vms, &s->rtc.io, &rtc_ops, &s->rtc, "ipk.rtc", 0xe4c00000, 0x100);
    qemu_register_reset(startup_reset, s);
}
