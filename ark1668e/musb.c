/*
 * "Inventra" High-speed Dual-Role Controller (MUSB-HDRC), Mentor Graphics,
 * USB2.0 OTG compliant core used in various chips.
 *
 * Copyright (C) 2008 Nokia Corporation
 * Written by Andrzej Zaborowski <andrew@openedhand.com>
 *
 * This program is free software; you can redistribute it and/or
 * modify it under the terms of the GNU General Public License as
 * published by the Free Software Foundation; either version 2 or
 * (at your option) version 3 of the License.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License along
 * with this program; if not, see <http://www.gnu.org/licenses/>.
 *
 * ARK1668E host-mode integration with the QEMU USB bus and 4 KiB FIFO RAM.
 *
 * Based on hw/usb/hcd-musb.c from QEMU v9.1.0.
 */
#include "qemu/osdep.h"
#include "qemu/timer.h"
#include "hw/usb.h"
#include "hw/irq.h"
#include "hw/sysbus.h"
#include "migration/blocker.h"
#include "qapi/error.h"
#include "qemu/module.h"

enum musb_irq_source_e {
    musb_irq_suspend = 0,
    musb_irq_resume,
    musb_irq_rst_babble,
    musb_irq_sof,
    musb_irq_connect,
    musb_irq_disconnect,
    musb_irq_vbus_request,
    musb_irq_vbus_error,
};

typedef struct MUSBState MUSBState;

/* Common USB registers */
#define MUSB_HDRC_FADDR         0x00    /* 8-bit */
#define MUSB_HDRC_POWER         0x01    /* 8-bit */

#define MUSB_HDRC_INTRTX        0x02    /* 16-bit */
#define MUSB_HDRC_INTRRX        0x04
#define MUSB_HDRC_INTRTXE       0x06
#define MUSB_HDRC_INTRRXE       0x08
#define MUSB_HDRC_INTRUSB       0x0a    /* 8 bit */
#define MUSB_HDRC_INTRUSBE      0x0b    /* 8 bit */
#define MUSB_HDRC_FRAME         0x0c    /* 16-bit */
#define MUSB_HDRC_INDEX         0x0e    /* 8 bit */
#define MUSB_HDRC_TESTMODE      0x0f    /* 8 bit */

/* Per-EP registers in indexed mode */
#define MUSB_HDRC_EP_IDX        0x10    /* 8-bit */

/* EP FIFOs */
#define MUSB_HDRC_FIFO          0x20

/* Additional Control Registers */
#define MUSB_HDRC_DEVCTL        0x60    /* 8 bit */

/* These are indexed */
#define MUSB_HDRC_TXFIFOSZ      0x62    /* 8 bit (see masks) */
#define MUSB_HDRC_RXFIFOSZ      0x63    /* 8 bit (see masks) */
#define MUSB_HDRC_TXFIFOADDR    0x64    /* 16 bit offset shifted right 3 */
#define MUSB_HDRC_RXFIFOADDR    0x66    /* 16 bit offset shifted right 3 */

/* Some more registers */
#define MUSB_HDRC_VCTRL         0x68    /* 8 bit */
#define MUSB_HDRC_HWVERS        0x6c    /* 8 bit */

/* Added in HDRC 1.9(?) & MHDRC 1.4 */
/* ULPI pass-through */
#define MUSB_HDRC_ULPI_VBUSCTL  0x70
#define MUSB_HDRC_ULPI_REGDATA  0x74
#define MUSB_HDRC_ULPI_REGADDR  0x75
#define MUSB_HDRC_ULPI_REGCTL   0x76

/* Extended config & PHY control */
#define MUSB_HDRC_ENDCOUNT      0x78    /* 8 bit */
#define MUSB_HDRC_DMARAMCFG     0x79    /* 8 bit */
#define MUSB_HDRC_PHYWAIT       0x7a    /* 8 bit */
#define MUSB_HDRC_PHYVPLEN      0x7b    /* 8 bit */
#define MUSB_HDRC_HS_EOF1       0x7c    /* 8 bit, units of 546.1 us */
#define MUSB_HDRC_FS_EOF1       0x7d    /* 8 bit, units of 533.3 ns */
#define MUSB_HDRC_LS_EOF1       0x7e    /* 8 bit, units of 1.067 us */

/* Per-EP BUSCTL registers */
#define MUSB_HDRC_BUSCTL        0x80

/* Per-EP registers in flat mode */
#define MUSB_HDRC_EP            0x100

/* offsets to registers in flat model */
#define MUSB_HDRC_TXMAXP        0x00    /* 16 bit apparently */
#define MUSB_HDRC_TXCSR         0x02    /* 16 bit apparently */
#define MUSB_HDRC_CSR0          MUSB_HDRC_TXCSR         /* re-used for EP0 */
#define MUSB_HDRC_RXMAXP        0x04    /* 16 bit apparently */
#define MUSB_HDRC_RXCSR         0x06    /* 16 bit apparently */
#define MUSB_HDRC_RXCOUNT       0x08    /* 16 bit apparently */
#define MUSB_HDRC_COUNT0        MUSB_HDRC_RXCOUNT       /* re-used for EP0 */
#define MUSB_HDRC_TXTYPE        0x0a    /* 8 bit apparently */
#define MUSB_HDRC_TYPE0         MUSB_HDRC_TXTYPE        /* re-used for EP0 */
#define MUSB_HDRC_TXINTERVAL    0x0b    /* 8 bit apparently */
#define MUSB_HDRC_NAKLIMIT0     MUSB_HDRC_TXINTERVAL    /* re-used for EP0 */
#define MUSB_HDRC_RXTYPE        0x0c    /* 8 bit apparently */
#define MUSB_HDRC_RXINTERVAL    0x0d    /* 8 bit apparently */
#define MUSB_HDRC_FIFOSIZE      0x0f    /* 8 bit apparently */
#define MUSB_HDRC_CONFIGDATA    MUSB_HDRC_FIFOSIZE     /* re-used for EP0 */

/* "Bus control" registers */
#define MUSB_HDRC_TXFUNCADDR    0x00
#define MUSB_HDRC_TXHUBADDR     0x02
#define MUSB_HDRC_TXHUBPORT     0x03

#define MUSB_HDRC_RXFUNCADDR    0x04
#define MUSB_HDRC_RXHUBADDR     0x06
#define MUSB_HDRC_RXHUBPORT     0x07

/*
 * MUSBHDRC Register bit masks
 */

/* POWER */
#define MGC_M_POWER_ISOUPDATE           0x80
#define MGC_M_POWER_SOFTCONN            0x40
#define MGC_M_POWER_HSENAB              0x20
#define MGC_M_POWER_HSMODE              0x10
#define MGC_M_POWER_RESET               0x08
#define MGC_M_POWER_RESUME              0x04
#define MGC_M_POWER_SUSPENDM            0x02
#define MGC_M_POWER_ENSUSPEND           0x01

/* INTRUSB */
#define MGC_M_INTR_SUSPEND              0x01
#define MGC_M_INTR_RESUME               0x02
#define MGC_M_INTR_RESET                0x04
#define MGC_M_INTR_BABBLE               0x04
#define MGC_M_INTR_SOF                  0x08
#define MGC_M_INTR_CONNECT              0x10
#define MGC_M_INTR_DISCONNECT           0x20
#define MGC_M_INTR_SESSREQ              0x40
#define MGC_M_INTR_VBUSERROR            0x80    /* FOR SESSION END */
#define MGC_M_INTR_EP0                  0x01    /* FOR EP0 INTERRUPT */

/* DEVCTL */
#define MGC_M_DEVCTL_BDEVICE            0x80
#define MGC_M_DEVCTL_FSDEV              0x40
#define MGC_M_DEVCTL_LSDEV              0x20
#define MGC_M_DEVCTL_VBUS               0x18
#define MGC_S_DEVCTL_VBUS               3
#define MGC_M_DEVCTL_HM                 0x04
#define MGC_M_DEVCTL_HR                 0x02
#define MGC_M_DEVCTL_SESSION            0x01

/* TESTMODE */
#define MGC_M_TEST_FORCE_HOST           0x80
#define MGC_M_TEST_FIFO_ACCESS          0x40
#define MGC_M_TEST_FORCE_FS             0x20
#define MGC_M_TEST_FORCE_HS             0x10
#define MGC_M_TEST_PACKET               0x08
#define MGC_M_TEST_K                    0x04
#define MGC_M_TEST_J                    0x02
#define MGC_M_TEST_SE0_NAK              0x01

/* CSR0 */
#define MGC_M_CSR0_FLUSHFIFO            0x0100
#define MGC_M_CSR0_TXPKTRDY             0x0002
#define MGC_M_CSR0_RXPKTRDY             0x0001

/* CSR0 in Peripheral mode */
#define MGC_M_CSR0_P_SVDSETUPEND        0x0080
#define MGC_M_CSR0_P_SVDRXPKTRDY        0x0040
#define MGC_M_CSR0_P_SENDSTALL          0x0020
#define MGC_M_CSR0_P_SETUPEND           0x0010
#define MGC_M_CSR0_P_DATAEND            0x0008
#define MGC_M_CSR0_P_SENTSTALL          0x0004

/* CSR0 in Host mode */
#define MGC_M_CSR0_H_NO_PING            0x0800
#define MGC_M_CSR0_H_WR_DATATOGGLE      0x0400  /* set to allow setting: */
#define MGC_M_CSR0_H_DATATOGGLE         0x0200  /* data toggle control */
#define MGC_M_CSR0_H_NAKTIMEOUT         0x0080
#define MGC_M_CSR0_H_STATUSPKT          0x0040
#define MGC_M_CSR0_H_REQPKT             0x0020
#define MGC_M_CSR0_H_ERROR              0x0010
#define MGC_M_CSR0_H_SETUPPKT           0x0008
#define MGC_M_CSR0_H_RXSTALL            0x0004

/* CONFIGDATA */
#define MGC_M_CONFIGDATA_MPRXE          0x80    /* auto bulk pkt combining */
#define MGC_M_CONFIGDATA_MPTXE          0x40    /* auto bulk pkt splitting */
#define MGC_M_CONFIGDATA_BIGENDIAN      0x20
#define MGC_M_CONFIGDATA_HBRXE          0x10    /* HB-ISO for RX */
#define MGC_M_CONFIGDATA_HBTXE          0x08    /* HB-ISO for TX */
#define MGC_M_CONFIGDATA_DYNFIFO        0x04    /* dynamic FIFO sizing */
#define MGC_M_CONFIGDATA_SOFTCONE       0x02    /* SoftConnect */
#define MGC_M_CONFIGDATA_UTMIDW         0x01    /* Width, 0 => 8b, 1 => 16b */

/* TXCSR in Peripheral and Host mode */
#define MGC_M_TXCSR_AUTOSET             0x8000
#define MGC_M_TXCSR_ISO                 0x4000
#define MGC_M_TXCSR_MODE                0x2000
#define MGC_M_TXCSR_DMAENAB             0x1000
#define MGC_M_TXCSR_FRCDATATOG          0x0800
#define MGC_M_TXCSR_DMAMODE             0x0400
#define MGC_M_TXCSR_CLRDATATOG          0x0040
#define MGC_M_TXCSR_FLUSHFIFO           0x0008
#define MGC_M_TXCSR_FIFONOTEMPTY        0x0002
#define MGC_M_TXCSR_TXPKTRDY            0x0001

/* TXCSR in Peripheral mode */
#define MGC_M_TXCSR_P_INCOMPTX          0x0080
#define MGC_M_TXCSR_P_SENTSTALL         0x0020
#define MGC_M_TXCSR_P_SENDSTALL         0x0010
#define MGC_M_TXCSR_P_UNDERRUN          0x0004

/* TXCSR in Host mode */
#define MGC_M_TXCSR_H_WR_DATATOGGLE     0x0200
#define MGC_M_TXCSR_H_DATATOGGLE        0x0100
#define MGC_M_TXCSR_H_NAKTIMEOUT        0x0080
#define MGC_M_TXCSR_H_RXSTALL           0x0020
#define MGC_M_TXCSR_H_ERROR             0x0004

/* RXCSR in Peripheral and Host mode */
#define MGC_M_RXCSR_AUTOCLEAR           0x8000
#define MGC_M_RXCSR_DMAENAB             0x2000
#define MGC_M_RXCSR_DISNYET             0x1000
#define MGC_M_RXCSR_DMAMODE             0x0800
#define MGC_M_RXCSR_INCOMPRX            0x0100
#define MGC_M_RXCSR_CLRDATATOG          0x0080
#define MGC_M_RXCSR_FLUSHFIFO           0x0010
#define MGC_M_RXCSR_DATAERROR           0x0008
#define MGC_M_RXCSR_FIFOFULL            0x0002
#define MGC_M_RXCSR_RXPKTRDY            0x0001

/* RXCSR in Peripheral mode */
#define MGC_M_RXCSR_P_ISO               0x4000
#define MGC_M_RXCSR_P_SENTSTALL         0x0040
#define MGC_M_RXCSR_P_SENDSTALL         0x0020
#define MGC_M_RXCSR_P_OVERRUN           0x0004

/* RXCSR in Host mode */
#define MGC_M_RXCSR_H_AUTOREQ           0x4000
#define MGC_M_RXCSR_H_WR_DATATOGGLE     0x0400
#define MGC_M_RXCSR_H_DATATOGGLE        0x0200
#define MGC_M_RXCSR_H_RXSTALL           0x0040
#define MGC_M_RXCSR_H_REQPKT            0x0020
#define MGC_M_RXCSR_H_ERROR             0x0004

/* HUBADDR */
#define MGC_M_HUBADDR_MULTI_TT          0x80

/* ULPI: Added in HDRC 1.9(?) & MHDRC 1.4 */
#define MGC_M_ULPI_VBCTL_USEEXTVBUSIND  0x02
#define MGC_M_ULPI_VBCTL_USEEXTVBUS     0x01
#define MGC_M_ULPI_REGCTL_INT_ENABLE    0x08
#define MGC_M_ULPI_REGCTL_READNOTWRITE  0x04
#define MGC_M_ULPI_REGCTL_COMPLETE      0x02
#define MGC_M_ULPI_REGCTL_REG           0x01

/* #define MUSB_DEBUG */

#ifdef MUSB_DEBUG
#define TRACE(fmt, ...) fprintf(stderr, "%s@%d: " fmt "\n", __func__, \
                                __LINE__, ##__VA_ARGS__)
#else
#define TRACE(...)
#endif


static void musb_attach(USBPort *port);
static void musb_detach(USBPort *port);
static void musb_child_detach(USBPort *port, USBDevice *child);
static void musb_schedule_cb(USBPort *port, USBPacket *p);
static void musb_async_cancel_device(MUSBState *s, USBDevice *dev);

static USBPortOps musb_port_ops = {
    .attach = musb_attach,
    .detach = musb_detach,
    .child_detach = musb_child_detach,
    .complete = musb_schedule_cb,
};

static USBBusOps musb_bus_ops = {
};

typedef struct MUSBPacket MUSBPacket;
typedef struct MUSBEndPoint MUSBEndPoint;

struct MUSBPacket {
    USBPacket p;
    MUSBEndPoint *ep;
    int dir;
};

struct MUSBEndPoint {
    uint16_t faddr[2];
    uint8_t haddr[2];
    uint8_t hport[2];
    uint16_t csr[2];
    uint16_t maxp[2];
    uint16_t rxcount;
    uint8_t type[2];
    uint8_t interval[2];
    uint8_t config;
    uint8_t fifosize;
    int timeout[2];     /* Always in microframes */

    uint8_t fifo_size[2];
    int fifolen[2];
    uint16_t fifoaddr[2];
    MUSBPacket packey[2];
    int status[2];

    /* For callbacks' use */
    int epnum;
    int interrupt[2];
    MUSBState *musb;
    USBCallback *delayed_cb[2];
    QEMUTimer *intv_timer[2];
};

struct MUSBState {
    SysBusDevice parent_obj;
    MemoryRegion mmio;
    qemu_irq irq;
    Error *migration_blocker;
    USBBus bus;
    USBPort port;

    int idx;
    uint8_t devctl;
    uint8_t power;
    uint8_t faddr;

    uint8_t intr;
    uint8_t mask;
    uint16_t tx_intr;
    uint16_t tx_mask;
    uint16_t rx_intr;
    uint16_t rx_mask;

    bool session;

    uint8_t buf[4096];

        /* Duplicating the world since 2008!...  probably we should have 32
         * logical, single endpoints instead.  */
    MUSBEndPoint ep[16];
};

static void musb_reset(DeviceState *dev)
{
    MUSBState *s = (MUSBState *)dev;
    int i;

    s->faddr = 0x00;
    s->devctl = 0;
    s->power = MGC_M_POWER_HSENAB;
    s->tx_intr = 0x0000;
    s->rx_intr = 0x0000;
    s->tx_mask = 0xffff;
    s->rx_mask = 0xffff;
    s->intr = 0x00;
    s->mask = 0x06;
    s->idx = 0;

    s->session = false;
    memset(s->buf, 0, sizeof(s->buf));

    for (i = 0; i < 16; i++) {
        MUSBEndPoint *ep = &s->ep[i];
        for (int dir = 0; dir < 2; dir++) {
            USBPacket *packet = &ep->packey[dir].p;
            if (usb_packet_is_inflight(packet)) {
                usb_cancel_packet(packet);
            }
            if (ep->intv_timer[dir]) {
                timer_del(ep->intv_timer[dir]);
            }
            ep->fifoaddr[dir] = 0;
            ep->fifo_size[dir] = 3; /* 64 bytes */
            ep->fifolen[dir] = 0;
            ep->csr[dir] = 0;
            ep->maxp[dir] = 64;
            ep->type[dir] = ep->interval[dir] = ep->faddr[dir] = 0;
            ep->haddr[dir] = ep->hport[dir] = 0;
            ep->status[dir] = 0;
        }
        ep->rxcount = 0;
        ep->fifosize = 0;
    }
    s->ep[0].config = MGC_M_CONFIGDATA_SOFTCONE | MGC_M_CONFIGDATA_DYNFIFO;
    qemu_irq_lower(s->irq);
}

static void musb_update_irq(MUSBState *s)
{
    qemu_set_irq(s->irq, (s->intr & s->mask) ||
                         (s->tx_intr & s->tx_mask) ||
                         (s->rx_intr & s->rx_mask));
}

static void musb_intr_set(MUSBState *s, int line, int level)
{
    s->intr = level ? s->intr | BIT(line) : s->intr & ~BIT(line);
    musb_update_irq(s);
}

static void musb_tx_intr_set(MUSBState *s, int line, int level)
{
    s->tx_intr = level ? s->tx_intr | BIT(line) : s->tx_intr & ~BIT(line);
    musb_update_irq(s);
}

static void musb_rx_intr_set(MUSBState *s, int line, int level)
{
    if (!line) {
        musb_tx_intr_set(s, line, level);
        return;
    }
    s->rx_intr = level ? s->rx_intr | BIT(line) : s->rx_intr & ~BIT(line);
    musb_update_irq(s);
}

static void musb_session_update(MUSBState *s, bool attached, bool was_connected)
{
    bool connected = attached && s->session;

    s->devctl = s->session ? MGC_M_DEVCTL_SESSION | MGC_M_DEVCTL_HM |
                            MGC_M_DEVCTL_VBUS : 0;
    if (connected) {
        s->devctl |= s->port.dev->speed == USB_SPEED_LOW
            ? MGC_M_DEVCTL_LSDEV : MGC_M_DEVCTL_FSDEV;
    } else {
        s->power &= ~MGC_M_POWER_HSMODE;
    }

    if (connected != was_connected) {
        musb_intr_set(s, connected ? musb_irq_connect : musb_irq_disconnect, 1);
    }
}

/* Attach or detach a device on our only port.  */
static void musb_attach(USBPort *port)
{
    MUSBState *s = (MUSBState *) port->opaque;

    musb_session_update(s, true, false);
}

static void musb_detach(USBPort *port)
{
    MUSBState *s = (MUSBState *) port->opaque;

    musb_async_cancel_device(s, port->dev);

    musb_session_update(s, false, s->session);
}

static void musb_child_detach(USBPort *port, USBDevice *child)
{
    MUSBState *s = (MUSBState *) port->opaque;

    musb_async_cancel_device(s, child);
}

static void musb_cb_tick0(void *opaque)
{
    MUSBEndPoint *ep = (MUSBEndPoint *) opaque;

    ep->delayed_cb[0](&ep->packey[0].p, opaque);
}

static void musb_cb_tick1(void *opaque)
{
    MUSBEndPoint *ep = (MUSBEndPoint *) opaque;

    ep->delayed_cb[1](&ep->packey[1].p, opaque);
}

#define musb_cb_tick    (dir ? musb_cb_tick1 : musb_cb_tick0)

static void musb_schedule_cb(USBPort *port, USBPacket *packey)
{
    MUSBPacket *p = container_of(packey, MUSBPacket, p);
    MUSBEndPoint *ep = p->ep;
    int dir = p->dir;
    int timeout = 0;

    if (packey->status == USB_RET_REMOVE_FROM_QUEUE) {
        usb_cancel_packet(packey);
        return;
    }
    ep->status[dir] = packey->status == USB_RET_SUCCESS
        ? packey->actual_length : packey->status;
    if (ep->status[dir] == USB_RET_NAK)
        timeout = ep->timeout[dir];
    else if (ep->interrupt[dir])
        timeout = 8;
    else {
        musb_cb_tick(ep);
        return;
    }

    if (!ep->intv_timer[dir])
        ep->intv_timer[dir] = timer_new_ns(QEMU_CLOCK_VIRTUAL, musb_cb_tick, ep);

    timer_mod(ep->intv_timer[dir], qemu_clock_get_ns(QEMU_CLOCK_VIRTUAL) +
                   muldiv64(timeout, NANOSECONDS_PER_SECOND, 8000));
}

static unsigned musb_fifo_capacity(MUSBEndPoint *ep, int dir)
{
    unsigned offset = ep->fifoaddr[dir] * 8;
    unsigned size = 8u << (ep->fifo_size[dir] & 0xf);

    return MIN(sizeof(ep->musb->buf) - offset, size);
}

static uint8_t *musb_fifo(MUSBEndPoint *ep, int dir)
{
    return ep->musb->buf + ep->fifoaddr[dir] * 8;
}

static void musb_packet(MUSBState *s, MUSBEndPoint *ep,
                int epnum, int pid, int len, USBCallback cb, int dir)
{
    USBDevice *dev;
    USBEndpoint *uep;
    int idx = epnum && dir;
    int id;
    int ttype;
    USBPacket *packet = &ep->packey[dir].p;

    if (usb_packet_is_inflight(packet)) {
        return;
    }

    /* ep->type[0,1] contains:
     * in bits 7:6 the speed (0 - invalid, 1 - high, 2 - full, 3 - slow)
     * in bits 5:4 the transfer type (BULK / INT)
     * in bits 3:0 the EP num
     */
    ttype = epnum ? (ep->type[idx] >> 4) & 3 : 0;

    ep->timeout[dir] = MAX(1, ep->interval[idx]) * 8;
    ep->interrupt[dir] = ttype == USB_ENDPOINT_XFER_INT;
    ep->delayed_cb[dir] = cb;

    dev = usb_find_device(&s->port, ep->faddr[idx] & 0x7f);
    if (dev == NULL) {
        ep->status[dir] = USB_RET_NODEV;
        cb(packet, ep);
        return;
    }
    uep = usb_ep_get(dev, pid, epnum ? ep->type[idx] & 0xf : 0);
    id = pid | (dev->addr << 16) | (uep->nr << 8);
    usb_packet_setup(packet, pid, uep, 0, id, false, true);
    usb_packet_addbuf(packet, musb_fifo(ep, dir), len);
    ep->packey[dir].ep = ep;
    ep->packey[dir].dir = dir;

    usb_handle_packet(dev, packet);
    if (packet->status == USB_RET_ASYNC) {
        usb_device_flush_ep_queue(dev, uep);
    } else {
        musb_schedule_cb(&s->port, packet);
    }
}

static void musb_tx_packet_complete(USBPacket *packey, void *opaque)
{
    /* Unfortunately we can't use packey->devep because that's the remote
     * endpoint number and may be different than our local.  */
    MUSBEndPoint *ep = (MUSBEndPoint *) opaque;
    int epnum = ep->epnum;
    MUSBState *s = ep->musb;

    ep->fifolen[0] = 0;
        if (epnum)
            ep->csr[0] &= ~(MGC_M_TXCSR_FIFONOTEMPTY | MGC_M_TXCSR_TXPKTRDY);
        else
            ep->csr[0] &= ~MGC_M_CSR0_TXPKTRDY;

    /* Clear all of the error bits first */
    if (epnum)
        ep->csr[0] &= ~(MGC_M_TXCSR_H_ERROR | MGC_M_TXCSR_H_RXSTALL |
                        MGC_M_TXCSR_H_NAKTIMEOUT);
    else
        ep->csr[0] &= ~(MGC_M_CSR0_H_ERROR | MGC_M_CSR0_H_RXSTALL |
                        MGC_M_CSR0_H_NAKTIMEOUT | MGC_M_CSR0_H_NO_PING);

    if (ep->status[0] == USB_RET_STALL) {
        /* Command not supported by target! */
        ep->status[0] = 0;

        if (epnum)
            ep->csr[0] |= MGC_M_TXCSR_H_RXSTALL;
        else
            ep->csr[0] |= MGC_M_CSR0_H_RXSTALL;
    }

    if (ep->status[0] == USB_RET_NAK) {
        ep->status[0] = 0;

        /* NAK timeouts are only generated in Bulk transfers and
         * Data-errors in Isochronous.  */
        if (ep->interrupt[0]) {
            return;
        }

        if (epnum)
            ep->csr[0] |= MGC_M_TXCSR_H_NAKTIMEOUT;
        else
            ep->csr[0] |= MGC_M_CSR0_H_NAKTIMEOUT;
    }

    if (ep->status[0] < 0) {
        if (ep->status[0] == USB_RET_BABBLE)
            musb_intr_set(s, musb_irq_rst_babble, 1);

        /* Pretend we've tried three times already and failed (in
         * case of USB_TOKEN_SETUP).  */
        if (epnum)
            ep->csr[0] |= MGC_M_TXCSR_H_ERROR;
        else
            ep->csr[0] |= MGC_M_CSR0_H_ERROR;

        musb_tx_intr_set(s, epnum, 1);
        return;
    }
    /* TODO: check len for over/underruns of an OUT packet?  */


    /* In DMA mode: if no error, assert DMA request for this EP,
     * and skip the interrupt.  */
    musb_tx_intr_set(s, epnum, 1);
}

static void musb_rx_packet_complete(USBPacket *packey, void *opaque)
{
    /* Unfortunately we can't use packey->devep because that's the remote
     * endpoint number and may be different than our local.  */
    MUSBEndPoint *ep = (MUSBEndPoint *) opaque;
    int epnum = ep->epnum;
    MUSBState *s = ep->musb;

    ep->fifolen[1] = 0;

        ep->csr[1] &= ~MGC_M_RXCSR_H_REQPKT;
        if (!epnum)
            ep->csr[0] &= ~MGC_M_CSR0_H_REQPKT;

    /* Clear all of the imaginable error bits first */
    ep->csr[1] &= ~(MGC_M_RXCSR_H_ERROR | MGC_M_RXCSR_H_RXSTALL |
                    MGC_M_RXCSR_DATAERROR);
    if (!epnum)
        ep->csr[0] &= ~(MGC_M_CSR0_H_ERROR | MGC_M_CSR0_H_RXSTALL |
                        MGC_M_CSR0_H_NAKTIMEOUT | MGC_M_CSR0_H_NO_PING);

    if (ep->status[1] == USB_RET_STALL) {
        ep->status[1] = 0;

        ep->csr[1] |= MGC_M_RXCSR_H_RXSTALL;
        if (!epnum)
            ep->csr[0] |= MGC_M_CSR0_H_RXSTALL;
    }

    if (ep->status[1] == USB_RET_NAK) {
        ep->status[1] = 0;

        /* NAK timeouts are only generated in Bulk transfers and
         * Data-errors in Isochronous.  */
        if (ep->interrupt[1]) {
            musb_packet(s, ep, epnum, USB_TOKEN_IN,
                        packey->iov.size, musb_rx_packet_complete, 1);
            return;
        }

        ep->csr[1] |= MGC_M_RXCSR_DATAERROR;
        if (!epnum)
            ep->csr[0] |= MGC_M_CSR0_H_NAKTIMEOUT;
    }

    if (ep->status[1] < 0) {
        if (ep->status[1] == USB_RET_BABBLE) {
            musb_intr_set(s, musb_irq_rst_babble, 1);
            return;
        }

        /* Pretend we've tried three times already and failed (in
         * case of a control transfer).  */
        ep->csr[1] |= MGC_M_RXCSR_H_ERROR;
        if (!epnum)
            ep->csr[0] |= MGC_M_CSR0_H_ERROR;

        musb_rx_intr_set(s, epnum, 1);
        return;
    }
    /* TODO: check len for over/underruns of an OUT packet?  */
    /* TODO: perhaps make use of e->ext_size[1] here.  */

    if (!(ep->csr[1] & (MGC_M_RXCSR_H_RXSTALL | MGC_M_RXCSR_DATAERROR))) {
        ep->csr[1] |= MGC_M_RXCSR_FIFOFULL | MGC_M_RXCSR_RXPKTRDY;
        if (!epnum)
            ep->csr[0] |= MGC_M_CSR0_RXPKTRDY;

        ep->rxcount = ep->status[1]; /* XXX: MIN(packey->len, ep->maxp[1]); */
        /* In DMA mode: assert DMA request for this EP */
    }

    /* Only if DMA has not been asserted */
    musb_rx_intr_set(s, epnum, 1);
}

static void musb_async_cancel_device(MUSBState *s, USBDevice *dev)
{
    int ep, dir;

    for (ep = 0; ep < 16; ep++) {
        for (dir = 0; dir < 2; dir++) {
            if (!usb_packet_is_inflight(&s->ep[ep].packey[dir].p) ||
                s->ep[ep].packey[dir].p.ep->dev != dev) {
                continue;
            }
            usb_cancel_packet(&s->ep[ep].packey[dir].p);
            /* status updates needed here? */
        }
    }
}

static void musb_tx_rdy(MUSBState *s, int epnum)
{
    MUSBEndPoint *ep = &s->ep[epnum];
    int pid = USB_TOKEN_OUT;

    if (!epnum && (ep->csr[0] & MGC_M_CSR0_H_SETUPPKT)) {
        pid = USB_TOKEN_SETUP;
    }
    musb_packet(s, ep, epnum, pid, ep->fifolen[0],
                musb_tx_packet_complete, 0);
}

static void musb_rx_req(MUSBState *s, int epnum)
{
    MUSBEndPoint *ep = &s->ep[epnum];
    int len = MIN(ep->maxp[1] & 0x7ff, musb_fifo_capacity(ep, 1));

    if (!epnum && (ep->csr[0] & MGC_M_CSR0_H_STATUSPKT)) {
        len = 0;
    }
    musb_packet(s, ep, epnum, USB_TOKEN_IN, len,
                musb_rx_packet_complete, 1);
}

static uint8_t musb_read_fifo(MUSBEndPoint *ep)
{
    if (ep->fifolen[1] >= MIN(ep->rxcount, musb_fifo_capacity(ep, 1))) {
        return 0;
    }
    ep->csr[1] &= ~MGC_M_RXCSR_FIFOFULL;
    return musb_fifo(ep, 1)[ep->fifolen[1]++];
}

static void musb_write_fifo(MUSBEndPoint *ep, uint8_t value)
{
    if (ep->fifolen[0] >= musb_fifo_capacity(ep, 0)) {
        return;
    }
    musb_fifo(ep, 0)[ep->fifolen[0]++] = value;
    if (ep->epnum) {
        ep->csr[0] |= MGC_M_TXCSR_FIFONOTEMPTY;
    }
}

static void musb_ep_frame_cancel(MUSBEndPoint *ep, int dir)
{
    if (ep->intv_timer[dir])
        timer_del(ep->intv_timer[dir]);
}

/* Bus control */
static uint8_t musb_busctl_readb(void *opaque, int ep, int addr)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    /* For USB2.0 HS hubs only */
    case MUSB_HDRC_TXHUBADDR:
        return s->ep[ep].haddr[0];
    case MUSB_HDRC_TXHUBPORT:
        return s->ep[ep].hport[0];
    case MUSB_HDRC_RXHUBADDR:
        return s->ep[ep].haddr[1];
    case MUSB_HDRC_RXHUBPORT:
        return s->ep[ep].hport[1];

    default:
        TRACE("unknown register 0x%02x", addr);
        return 0x00;
    };
}

static void musb_busctl_writeb(void *opaque, int ep, int addr, uint8_t value)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXFUNCADDR:
        s->ep[ep].faddr[0] = value;
        break;
    case MUSB_HDRC_RXFUNCADDR:
        s->ep[ep].faddr[1] = value;
        break;
    case MUSB_HDRC_TXHUBADDR:
        s->ep[ep].haddr[0] = value;
        break;
    case MUSB_HDRC_TXHUBPORT:
        s->ep[ep].hport[0] = value;
        break;
    case MUSB_HDRC_RXHUBADDR:
        s->ep[ep].haddr[1] = value;
        break;
    case MUSB_HDRC_RXHUBPORT:
        s->ep[ep].hport[1] = value;
        break;

    default:
        TRACE("unknown register 0x%02x", addr);
        break;
    };
}

static uint16_t musb_busctl_readh(void *opaque, int ep, int addr)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXFUNCADDR:
        return s->ep[ep].faddr[0];
    case MUSB_HDRC_RXFUNCADDR:
        return s->ep[ep].faddr[1];

    default:
        return musb_busctl_readb(s, ep, addr) |
                (musb_busctl_readb(s, ep, addr | 1) << 8);
    };
}

static void musb_busctl_writeh(void *opaque, int ep, int addr, uint16_t value)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXFUNCADDR:
        s->ep[ep].faddr[0] = value;
        break;
    case MUSB_HDRC_RXFUNCADDR:
        s->ep[ep].faddr[1] = value;
        break;

    default:
        musb_busctl_writeb(s, ep, addr, value & 0xff);
        musb_busctl_writeb(s, ep, addr | 1, value >> 8);
    };
}

/* Endpoint control */
static uint8_t musb_ep_readb(void *opaque, int ep, int addr)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXTYPE:
        return s->ep[ep].type[0];
    case MUSB_HDRC_TXINTERVAL:
        return s->ep[ep].interval[0];
    case MUSB_HDRC_RXTYPE:
        return s->ep[ep].type[1];
    case MUSB_HDRC_RXINTERVAL:
        return s->ep[ep].interval[1];
    case (MUSB_HDRC_FIFOSIZE & ~1):
        return 0x00;
    case MUSB_HDRC_FIFOSIZE:
        return ep ? s->ep[ep].fifosize : s->ep[ep].config;
    case MUSB_HDRC_RXCOUNT:
        return s->ep[ep].rxcount;

    default:
        TRACE("unknown register 0x%02x", addr);
        return 0x00;
    };
}

static void musb_ep_writeb(void *opaque, int ep, int addr, uint8_t value)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXTYPE:
        s->ep[ep].type[0] = value;
        break;
    case MUSB_HDRC_TXINTERVAL:
        s->ep[ep].interval[0] = value;
        musb_ep_frame_cancel(&s->ep[ep], 0);
        break;
    case MUSB_HDRC_RXTYPE:
        s->ep[ep].type[1] = value;
        break;
    case MUSB_HDRC_RXINTERVAL:
        s->ep[ep].interval[1] = value;
        musb_ep_frame_cancel(&s->ep[ep], 1);
        break;
    case (MUSB_HDRC_FIFOSIZE & ~1):
        break;
    case MUSB_HDRC_FIFOSIZE:
        TRACE("somebody messes with fifosize (now %i bytes)", value);
        s->ep[ep].fifosize = value;
        break;
    default:
        TRACE("unknown register 0x%02x", addr);
        break;
    };
}

static uint16_t musb_ep_readh(void *opaque, int ep, int addr)
{
    MUSBState *s = (MUSBState *) opaque;
    uint16_t ret;

    switch (addr) {
    case MUSB_HDRC_TXMAXP:
        return s->ep[ep].maxp[0];
    case MUSB_HDRC_TXCSR:
        return s->ep[ep].csr[0];
    case MUSB_HDRC_RXMAXP:
        return s->ep[ep].maxp[1];
    case MUSB_HDRC_RXCSR:
        ret = s->ep[ep].csr[1];

        /* TODO: This and other bits probably depend on
         * ep->csr[1] & MGC_M_RXCSR_AUTOCLEAR.  */
        if (s->ep[ep].csr[1] & MGC_M_RXCSR_AUTOCLEAR)
            s->ep[ep].csr[1] &= ~MGC_M_RXCSR_RXPKTRDY;

        return ret;
    case MUSB_HDRC_RXCOUNT:
        return s->ep[ep].rxcount;

    default:
        return musb_ep_readb(s, ep, addr) |
                (musb_ep_readb(s, ep, addr | 1) << 8);
    };
}

static void musb_ep_writeh(void *opaque, int ep, int addr, uint16_t value)
{
    MUSBState *s = (MUSBState *) opaque;

    switch (addr) {
    case MUSB_HDRC_TXMAXP:
        s->ep[ep].maxp[0] = value;
        break;
    case MUSB_HDRC_TXCSR:
        if (ep) {
            s->ep[ep].csr[0] &= value & 0xa6;
            s->ep[ep].csr[0] |= value & 0xff59;
        } else {
            s->ep[ep].csr[0] &= value & 0x85;
            s->ep[ep].csr[0] |= value & 0xf7a;
        }

        musb_ep_frame_cancel(&s->ep[ep], 0);

        if ((ep && (value & MGC_M_TXCSR_FLUSHFIFO)) ||
                        (!ep && (value & MGC_M_CSR0_FLUSHFIFO))) {
            s->ep[ep].fifolen[0] = 0;
            if (ep)
                s->ep[ep].csr[0] &=
                        ~(MGC_M_TXCSR_FIFONOTEMPTY | MGC_M_TXCSR_TXPKTRDY);
            else
                s->ep[ep].csr[0] &=
                        ~(MGC_M_CSR0_TXPKTRDY | MGC_M_CSR0_RXPKTRDY);
        }
        if (
                        (ep &&
                         (value & MGC_M_TXCSR_TXPKTRDY)) ||
                        (!ep &&
                         (value & MGC_M_CSR0_TXPKTRDY)))
            musb_tx_rdy(s, ep);
        if (!ep &&
                        (value & MGC_M_CSR0_H_REQPKT) &&
                        !(value & MGC_M_CSR0_RXPKTRDY))
            musb_rx_req(s, ep);
        break;

    case MUSB_HDRC_RXMAXP:
        s->ep[ep].maxp[1] = value;
        break;
    case MUSB_HDRC_RXCSR:
        /* (DMA mode only) */
        if (
                (value & MGC_M_RXCSR_H_AUTOREQ) &&
                !(value & MGC_M_RXCSR_RXPKTRDY) &&
                (s->ep[ep].csr[1] & MGC_M_RXCSR_RXPKTRDY))
            value |= MGC_M_RXCSR_H_REQPKT;

        s->ep[ep].csr[1] &= 0x102 | (value & 0x4d);
        s->ep[ep].csr[1] |= value & 0xfeb0;

        musb_ep_frame_cancel(&s->ep[ep], 1);

        if (value & MGC_M_RXCSR_FLUSHFIFO) {
            s->ep[ep].fifolen[1] = 0;
            s->ep[ep].csr[1] &= ~(MGC_M_RXCSR_FIFOFULL | MGC_M_RXCSR_RXPKTRDY);
            /* If double buffering and we have two packets ready, flush
             * only the first one and set up the fifo at the second packet.  */
        }
        if (value & MGC_M_RXCSR_H_REQPKT)
            musb_rx_req(s, ep);
        break;
    case MUSB_HDRC_RXCOUNT:
        s->ep[ep].rxcount = value;
        break;

    default:
        musb_ep_writeb(s, ep, addr, value & 0xff);
        musb_ep_writeb(s, ep, addr | 1, value >> 8);
    };
}

/* Generic control */
static uint32_t musb_readb(void *opaque, hwaddr addr)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep, i;
    uint8_t ret;

    switch (addr) {
    case MUSB_HDRC_FADDR:
        return s->faddr;
    case MUSB_HDRC_POWER:
        return s->power;
    case MUSB_HDRC_INTRTX:
    case MUSB_HDRC_INTRTX + 1:
        i = (addr & 1) * 8;
        ret = s->tx_intr >> i;
        s->tx_intr &= ~(0xffu << i);
        musb_update_irq(s);
        return ret;
    case MUSB_HDRC_INTRRX:
    case MUSB_HDRC_INTRRX + 1:
        i = (addr & 1) * 8;
        ret = s->rx_intr >> i;
        s->rx_intr &= ~(0xffu << i);
        musb_update_irq(s);
        return ret;
    case MUSB_HDRC_INTRTXE:
    case MUSB_HDRC_INTRTXE + 1:
        return (s->tx_mask >> ((addr & 1) * 8)) & 0xff;
    case MUSB_HDRC_INTRRXE:
    case MUSB_HDRC_INTRRXE + 1:
        return (s->rx_mask >> ((addr & 1) * 8)) & 0xff;
    case MUSB_HDRC_INTRUSB:
        ret = s->intr;
        for (i = 0; i < sizeof(ret) * 8; i ++)
            if (ret & (1 << i))
                musb_intr_set(s, i, 0);
        return ret;
    case MUSB_HDRC_INTRUSBE:
        return s->mask;
    case MUSB_HDRC_INDEX:
        return s->idx;
    case MUSB_HDRC_TESTMODE:
        return 0x00;

    case MUSB_HDRC_EP_IDX ... (MUSB_HDRC_EP_IDX + 0xf):
        return musb_ep_readb(s, s->idx, addr & 0xf);

    case MUSB_HDRC_DEVCTL:
        return s->devctl;

    case MUSB_HDRC_TXFIFOSZ:
    case MUSB_HDRC_RXFIFOSZ:
        return s->ep[s->idx].fifo_size[addr - MUSB_HDRC_TXFIFOSZ];
    case MUSB_HDRC_TXFIFOADDR:
    case MUSB_HDRC_TXFIFOADDR + 1:
    case MUSB_HDRC_RXFIFOADDR:
    case MUSB_HDRC_RXFIFOADDR + 1:
        return (s->ep[s->idx].fifoaddr[(addr - MUSB_HDRC_TXFIFOADDR) / 2]
                >> ((addr & 1) * 8)) & 0xff;

    case MUSB_HDRC_HWVERS:
        return 0x90;

    case (MUSB_HDRC_HWVERS | 1):
        return 0x05;
    case (MUSB_HDRC_VCTRL | 1):
    case (MUSB_HDRC_DEVCTL | 1):
        return 0x00;

    case MUSB_HDRC_BUSCTL ... (MUSB_HDRC_BUSCTL + 0x7f):
        ep = (addr >> 3) & 0xf;
        return musb_busctl_readb(s, ep, addr & 0x7);

    case MUSB_HDRC_EP ... (MUSB_HDRC_EP + 0xff):
        ep = (addr >> 4) & 0xf;
        return musb_ep_readb(s, ep, addr & 0xf);

    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f):
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        return musb_read_fifo(s->ep + ep);

    default:
        TRACE("unknown register 0x%02x", (int) addr);
        return 0x00;
    };
}

static void musb_reset_port(MUSBState *s)
{
    USBDevice *dev = s->port.dev;
    int speed = dev->speed;
    unsigned speeds = s->port.speedmask;

    musb_async_cancel_device(s, dev);
    if (!(s->power & MGC_M_POWER_HSENAB)) {
        s->port.speedmask &= ~USB_SPEED_MASK_HIGH;
    }
    usb_pick_speed(&s->port);
    s->port.speedmask = speeds;
    if (dev->speed != speed) {
        usb_device_handle_attach(dev);
    }
    usb_device_reset(dev);
    s->power &= ~MGC_M_POWER_HSMODE;
    if ((s->power & MGC_M_POWER_HSENAB) && dev->speed == USB_SPEED_HIGH) {
        s->power |= MGC_M_POWER_HSMODE;
    }
}

static void musb_writeb(void *opaque, hwaddr addr, uint32_t value)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep;
    unsigned shift;

    switch (addr) {
    case MUSB_HDRC_FADDR:
        s->faddr = value & 0x7f;
        break;
    case MUSB_HDRC_POWER:
        s->power = (value & 0xef) | (s->power & 0x10);
        if ((value & MGC_M_POWER_RESET) && s->port.dev &&
            s->port.dev->attached) {
            musb_reset_port(s);
        }
        break;
    case MUSB_HDRC_INTRTXE:
    case MUSB_HDRC_INTRTXE + 1:
        shift = (addr & 1) * 8;
        s->tx_mask = (s->tx_mask & ~(0xffu << shift)) | (value << shift);
        musb_update_irq(s);
        break;
    case MUSB_HDRC_INTRRXE:
    case MUSB_HDRC_INTRRXE + 1:
        shift = (addr & 1) * 8;
        s->rx_mask = (s->rx_mask & ~(0xffu << shift)) | (value << shift);
        musb_update_irq(s);
        break;
    case MUSB_HDRC_INTRUSB:
        break;
    case MUSB_HDRC_INTRUSBE:
        s->mask = value & 0xff;
        musb_update_irq(s);
        break;
    case MUSB_HDRC_INDEX:
        s->idx = value & 0xf;
        break;
    case MUSB_HDRC_TESTMODE:
        break;

    case MUSB_HDRC_EP_IDX ... (MUSB_HDRC_EP_IDX + 0xf):
        musb_ep_writeb(s, s->idx, addr & 0xf, value);
        break;

    case MUSB_HDRC_DEVCTL: {
        bool attached = s->port.dev && s->port.dev->attached;
        bool was_connected = attached && s->session;
        s->session = (value & MGC_M_DEVCTL_SESSION) != 0;
        musb_session_update(s, attached, was_connected);
        break;
    }

    case MUSB_HDRC_TXFIFOSZ:
    case MUSB_HDRC_RXFIFOSZ:
        s->ep[s->idx].fifo_size[addr - MUSB_HDRC_TXFIFOSZ] = value & 0x1f;
        break;
    case MUSB_HDRC_TXFIFOADDR:
    case MUSB_HDRC_TXFIFOADDR + 1:
    case MUSB_HDRC_RXFIFOADDR:
    case MUSB_HDRC_RXFIFOADDR + 1: {
        uint16_t *offset = &s->ep[s->idx].fifoaddr[(addr - MUSB_HDRC_TXFIFOADDR) / 2];
        shift = (addr & 1) * 8;
        *offset = ((*offset & ~(0xffu << shift)) | (value << shift))
                  & (sizeof(s->buf) / 8 - 1);
        break;
    }

    case (MUSB_HDRC_VCTRL | 1):
    case (MUSB_HDRC_DEVCTL | 1):
        break;

    case MUSB_HDRC_BUSCTL ... (MUSB_HDRC_BUSCTL + 0x7f):
        ep = (addr >> 3) & 0xf;
        musb_busctl_writeb(s, ep, addr & 0x7, value);
        break;

    case MUSB_HDRC_EP ... (MUSB_HDRC_EP + 0xff):
        ep = (addr >> 4) & 0xf;
        musb_ep_writeb(s, ep, addr & 0xf, value);
        break;

    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f):
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        musb_write_fifo(s->ep + ep, value & 0xff);
        break;

    default:
        TRACE("unknown register 0x%02x", (int) addr);
        break;
    };
}

static uint32_t musb_readh(void *opaque, hwaddr addr)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep, i;
    uint16_t ret;

    switch (addr) {
    case MUSB_HDRC_INTRTX:
        ret = s->tx_intr;
        /* Auto clear */
        for (i = 0; i < sizeof(ret) * 8; i ++)
            if (ret & (1 << i))
                musb_tx_intr_set(s, i, 0);
        return ret;
    case MUSB_HDRC_INTRRX:
        ret = s->rx_intr;
        /* Auto clear */
        for (i = 0; i < sizeof(ret) * 8; i ++)
            if (ret & (1 << i))
                musb_rx_intr_set(s, i, 0);
        return ret;
    case MUSB_HDRC_INTRTXE:
        return s->tx_mask;
    case MUSB_HDRC_INTRRXE:
        return s->rx_mask;

    case MUSB_HDRC_FRAME:
        return qemu_clock_get_ms(QEMU_CLOCK_VIRTUAL) & 0x7ff;
    case MUSB_HDRC_TXFIFOADDR:
        return s->ep[s->idx].fifoaddr[0];
    case MUSB_HDRC_RXFIFOADDR:
        return s->ep[s->idx].fifoaddr[1];

    case MUSB_HDRC_EP_IDX ... (MUSB_HDRC_EP_IDX + 0xf):
        return musb_ep_readh(s, s->idx, addr & 0xf);

    case MUSB_HDRC_BUSCTL ... (MUSB_HDRC_BUSCTL + 0x7f):
        ep = (addr >> 3) & 0xf;
        return musb_busctl_readh(s, ep, addr & 0x7);

    case MUSB_HDRC_EP ... (MUSB_HDRC_EP + 0xff):
        ep = (addr >> 4) & 0xf;
        return musb_ep_readh(s, ep, addr & 0xf);

    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f):
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        ret = musb_read_fifo(s->ep + ep);
        return ret | (musb_read_fifo(s->ep + ep) << 8);

    default:
        ret = musb_readb(s, addr);
        return ret | (musb_readb(s, addr | 1) << 8);
    };
}

static void musb_writeh(void *opaque, hwaddr addr, uint32_t value)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep;

    switch (addr) {
    case MUSB_HDRC_FRAME:
        break;
    case MUSB_HDRC_EP_IDX ... (MUSB_HDRC_EP_IDX + 0xf):
        musb_ep_writeh(s, s->idx, addr & 0xf, value);
        break;

    case MUSB_HDRC_BUSCTL ... (MUSB_HDRC_BUSCTL + 0x7f):
        ep = (addr >> 3) & 0xf;
        musb_busctl_writeh(s, ep, addr & 0x7, value);
        break;

    case MUSB_HDRC_EP ... (MUSB_HDRC_EP + 0xff):
        ep = (addr >> 4) & 0xf;
        musb_ep_writeh(s, ep, addr & 0xf, value);
        break;

    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f):
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        musb_write_fifo(s->ep + ep, value & 0xff);
        musb_write_fifo(s->ep + ep, (value >> 8) & 0xff);
        break;

    default:
        musb_writeb(s, addr, value & 0xff);
        musb_writeb(s, addr | 1, value >> 8);
    };
}

static uint32_t musb_readw(void *opaque, hwaddr addr)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep;

    switch (addr) {
    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f): {
        uint32_t value = 0;
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        for (int i = 0; i < 4; i++) {
            value |= (uint32_t)musb_read_fifo(&s->ep[ep]) << (8 * i);
        }
        return value;
    }
    default:
        TRACE("unknown register 0x%02x", (int) addr);
        return 0x00000000;
    };
}

static void musb_writew(void *opaque, hwaddr addr, uint32_t value)
{
    MUSBState *s = (MUSBState *) opaque;
    int ep;

    switch (addr) {
    case MUSB_HDRC_FIFO ... (MUSB_HDRC_FIFO + 0x3f):
        ep = ((addr - MUSB_HDRC_FIFO) >> 2) & 0xf;
        musb_write_fifo(s->ep + ep, value & 0xff);
        musb_write_fifo(s->ep + ep, (value >> 8 ) & 0xff);
        musb_write_fifo(s->ep + ep, (value >> 16) & 0xff);
        musb_write_fifo(s->ep + ep, (value >> 24) & 0xff);
            break;
    default:
        TRACE("unknown register 0x%02x", (int) addr);
        break;
    };
}

static uint64_t ark_musb_read(void *opaque, hwaddr addr, unsigned size)
{
    switch (size) {
    case 1: return musb_readb(opaque, addr);
    case 2: return musb_readh(opaque, addr);
    case 4: return musb_readw(opaque, addr);
    default: return 0;
    }
}

static void ark_musb_write(void *opaque, hwaddr addr, uint64_t value,
                           unsigned size)
{
    switch (size) {
    case 1: musb_writeb(opaque, addr, value); break;
    case 2: musb_writeh(opaque, addr, value); break;
    case 4: musb_writew(opaque, addr, value); break;
    }
}

static const MemoryRegionOps ark_musb_ops = {
    .read = ark_musb_read,
    .write = ark_musb_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 1, .max_access_size = 4 },
    .impl = { .min_access_size = 1, .max_access_size = 4 },
};

static void ark_musb_realize(DeviceState *dev, Error **errp)
{
    MUSBState *s = (MUSBState *)dev;

    error_setg(&s->migration_blocker, "IPK MUSB migration is unavailable");
    if (migrate_add_blocker(&s->migration_blocker, errp) < 0) {
        return;
    }

    for (int i = 0; i < 16; i++) {
        MUSBEndPoint *ep = &s->ep[i];
        ep->musb = s;
        ep->epnum = i;
        usb_packet_init(&ep->packey[0].p);
        usb_packet_init(&ep->packey[1].p);
    }
    usb_bus_new(&s->bus, sizeof(s->bus), &musb_bus_ops, dev);
    usb_register_port(&s->bus, &s->port, s, 0, &musb_port_ops,
                      USB_SPEED_MASK_LOW | USB_SPEED_MASK_FULL |
                      USB_SPEED_MASK_HIGH);
}

static void ark_musb_init(Object *obj)
{
    MUSBState *s = (MUSBState *)obj;

    memory_region_init_io(&s->mmio, obj, &ark_musb_ops, s, "ark-musb", 0x1000);
    sysbus_init_mmio(SYS_BUS_DEVICE(obj), &s->mmio);
    sysbus_init_irq(SYS_BUS_DEVICE(obj), &s->irq);
}

static void ark_musb_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = ark_musb_realize;
    dc->user_creatable = false;
    device_class_set_legacy_reset(dc, musb_reset);
}

static const TypeInfo ark_musb_info = {
    .name = "ipk-musb",
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(MUSBState),
    .instance_init = ark_musb_init,
    .class_init = ark_musb_class_init,
};

static void ark_musb_register_types(void)
{
    type_register_static(&ark_musb_info);
}

type_init(ark_musb_register_types);
