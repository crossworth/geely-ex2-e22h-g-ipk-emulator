/*
 * ARK1668E Mali-400 MP2 control registers, address translation and jobs.
 * SPDX-License-Identifier: GPL-2.0-or-later
 */
#include "qemu/osdep.h"
#include "exec/address-spaces.h"
#include "hw/irq.h"
#include "hw/qdev-properties.h"
#include "hw/sysbus.h"
#include "qapi/error.h"
#include "qemu/atomic.h"
#include "qemu/bitmap.h"
#include "qemu/bitops.h"
#include "qemu/bswap.h"
#include "qemu/main-loop.h"
#include "qemu/module.h"
#include "qemu/thread.h"
#include "system/dma.h"
#include "ipk-mali-fragment.h"
#include "ipk-yuv.h"

#define TYPE_IPK_MALI "ipk-mali"
OBJECT_DECLARE_SIMPLE_TYPE(IpkMali, IPK_MALI)

enum {
    L2_BASE = 0x1000,
    PMU_BASE = 0x2000,
    MMU_BASE = 0x3000,
    MMU_STRIDE = 0x1000,
    PP_BASE = 0x8000,
    PP_STRIDE = 0x2000,
    MMIO_SIZE = 0x30000,
    PAGE_SIZE_GPU = 4096,
    MALI_CACHED_PAGES = 128,
    MALI_TRACKED_RAM_PAGES = (UINT32_MAX / PAGE_SIZE_GPU) + 1,
    MALI_PARALLEL_TILES = 4096,
    MALI_RENDER_THREADS = 4,
    MALI_TILES_PER_BATCH = 8,
};

enum {
    GP_COMMAND = 0x20,
    GP_RAW = 0x24,
    GP_CLEAR = 0x28,
    GP_MASK = 0x2c,
    GP_IRQ = 0x30,
    GP_STATUS = 0x68,
    GP_VERSION = 0x6c,
    GP_STOPPED = BIT(2),
    GP_RESET = BIT(5) | BIT(10),
    GP_STOP = BIT(9),
    GP_RESET_DONE = BIT(19),
    GP_VS_END = BIT(0),
    GP_PLBU_END = BIT(1),
    GP_BUS_ERROR = BIT(11),
    GP_INVALID_VS = BIT(13),
    GP_INVALID_PLBU = BIT(14),
};

enum {
    MMU_DIRECTORY = 0x00,
    MMU_STATUS = 0x04,
    MMU_COMMAND = 0x08,
    MMU_FAULT_ADDRESS = 0x0c,
    MMU_RAW = 0x14,
    MMU_CLEAR = 0x18,
    MMU_MASK = 0x1c,
    MMU_IRQ = 0x20,
    MMU_PAGING = BIT(0),
    MMU_FAULT = BIT(1),
    MMU_STALLED = BIT(2),
    MMU_IDLE = BIT(3) | BIT(4),
    MMU_FAULT_WRITE = BIT(5),
    MMU_NOT_STALLED = BIT(31),
    MMU_IRQ_FAULT = BIT(0),
    MMU_IRQ_BUS = BIT(1),
    PTE_PRESENT = BIT(0),
    PTE_READ = BIT(1),
    PTE_WRITE = BIT(2),
};

enum {
    PP_FRAME = 0x00,
    PP_CLEAR_COLOR = 0x18,
    PP_WIDTH = 0x28,
    PP_HEIGHT = 0x2c,
    PP_FRAME_END = 0x58,
    PP_WB0 = 0x100,
    PP_WB1 = 0x200,
    PP_WB2 = 0x300,
    PP_WB_ADDR = 0x04,
    PP_WB_FORMAT = 0x08,
    PP_WB_DOWNSAMPLE = 0x0c,
    PP_WB_LAYOUT = 0x10,
    PP_WB_PITCH = 0x14,
    PP_WB_FLAGS = 0x18,
    PP_WB_MRT = 0x1c,
    PP_WB_END = 0x2c,
    PP_VERSION = 0x1000,
    PP_CURRENT_LIST = 0x1004,
    PP_STATUS = 0x1008,
    PP_COMMAND = 0x100c,
    PP_RAW = 0x1020,
    PP_CLEAR = 0x1024,
    PP_MASK = 0x1028,
    PP_IRQ = 0x102c,
    PP_WRITE_BOUNDARY = 0x1044,
    PP_PERF_LAST = 0x10b4,
    PP_RUNNING = BIT(0),
    PP_STOPPED = BIT(4),
    PP_STOP = BIT(0),
    PP_FORCE_RESET = BIT(5),
    PP_START = BIT(6),
    PP_SOFT_RESET = BIT(7),
    PP_FRAME_DONE = BIT(0),
    PP_BUS_ERROR = BIT(4),
    PP_INVALID_LIST = BIT(9),
    PP_RESET_DONE = BIT(12),
    PP_COLOR_WRITEBACK = 2,
    PP_RGBA8888 = 3,
    PP_LINEAR = 0,
    PP_TILED = 2,
    PP_SWAP_RB = BIT(2),
    TILE_LIST_END = 0xbc000000,
};

typedef struct MaliPage {
    uint32_t address;
    uint64_t ram_address;
    MemoryRegionCache ram;
} MaliPage;

typedef struct MaliReadSet {
    unsigned long *pages;
    bool overflow;
} MaliReadSet;

struct MaliMmu {
    uint32_t reg[9];
    qemu_irq irq;
    MaliPage pages[MALI_CACHED_PAGES];
    MaliReadSet *reads;
};

typedef struct MaliPp {
    uint32_t reg[PP_PERF_LAST / 4 + 1];
    MaliMmu mmu;
    qemu_irq irq;
    QEMUBH *job;
    IpkMali *mali;
} MaliPp;

typedef struct MaliRasterTask MaliRasterTask;

typedef struct MaliRasterWorker {
    GThread *thread;
    QemuSemaphore ready, complete;
    MaliRasterTask *task;
} MaliRasterWorker;

struct IpkMali {
    SysBusDevice parent_obj;
    MemoryRegion io;
    bool enabled;
    uint32_t gp[0x98 / 4], l2[12], pmu[10];
    qemu_irq gp_irq;
    MaliMmu gp_mmu;
    MaliPp pp[2];
    uint8_t render_threads;
    unsigned worker_count;
    MaliRasterWorker workers[MALI_RENDER_THREADS - 1];
};

static uint32_t irq_value(const uint32_t *reg, unsigned raw, unsigned mask)
{
    return reg[raw / 4] & reg[mask / 4];
}

static void mali_mmu_release(MaliMmu *mmu)
{
    for (unsigned i = 0; i < ARRAY_SIZE(mmu->pages); i++) {
        address_space_cache_destroy(&mmu->pages[i].ram);
    }
}

static void mali_mmu_reset(MaliMmu *mmu)
{
    memset(mmu->reg, 0, sizeof(mmu->reg));
    mmu->reg[MMU_STATUS / 4] = MMU_IDLE | MMU_NOT_STALLED;
    qemu_irq_lower(mmu->irq);
}

static uint32_t mali_mmu_read(const MaliMmu *mmu, unsigned off)
{
    if (off == MMU_IRQ) {
        return irq_value(mmu->reg, MMU_RAW, MMU_MASK);
    }
    return mmu->reg[off / 4];
}

static void mali_mmu_write(MaliMmu *mmu, unsigned off, uint32_t val)
{
    uint32_t *r = mmu->reg;
    uint32_t *status = &r[MMU_STATUS / 4];

    switch (off) {
    case MMU_DIRECTORY:
        r[off / 4] = val & ~(PAGE_SIZE_GPU - 1);
        break;
    case MMU_COMMAND:
        switch (val) {
        case 0: *status |= MMU_PAGING; break;
        case 1: *status &= ~MMU_PAGING; break;
        case 2: *status = (*status & ~MMU_NOT_STALLED) | MMU_STALLED; break;
        case 3: *status = (*status & ~MMU_STALLED) | MMU_NOT_STALLED; break;
        case 5: *status &= ~(MMU_FAULT | MMU_FAULT_WRITE); break;
        case 6: mali_mmu_reset(mmu); break;
        }
        /* No mappings survive a GP or PP job. */
        break;
    case MMU_RAW:
        r[off / 4] |= val & (MMU_IRQ_FAULT | MMU_IRQ_BUS);
        break;
    case MMU_CLEAR:
        r[MMU_RAW / 4] &= ~val;
        break;
    case MMU_MASK:
        r[off / 4] = val & (MMU_IRQ_FAULT | MMU_IRQ_BUS);
        break;
    }
    qemu_set_irq(mmu->irq, !!irq_value(r, MMU_RAW, MMU_MASK));
}

static uint64_t mali_ram_address(const IpkRam *map)
{
    return memory_region_get_ram_addr(map->region) +
        (map->data - (uint8_t *)memory_region_get_ram_ptr(map->region));
}

static bool mali_record_ram(unsigned long *pages, uint64_t addr, unsigned length)
{
    unsigned first, last;

    if (addr > UINT32_MAX || length - 1 > UINT32_MAX - addr) {
        return false;
    }
    first = addr / PAGE_SIZE_GPU;
    last = (addr + length - 1) / PAGE_SIZE_GPU;
    pages[BIT_WORD(first)] |= BIT_MASK(first);
    pages[BIT_WORD(last)] |= BIT_MASK(last);
    return true;
}

static void mali_observe_read(MaliMmu *mmu, uint64_t addr, unsigned length)
{
    if (mmu->reads && !mali_record_ram(mmu->reads->pages, addr, length)) {
        mmu->reads->overflow = true;
    }
}

static bool mali_load_word(MaliMmu *mmu, hwaddr addr, uint32_t *value)
{
    IpkRam map;

    if (!ipk_ram_map(&map, addr, 4, false)) {
        return false;
    }
    if (mmu->reads) {
        mali_observe_read(mmu, mali_ram_address(&map), 4);
    }
    *value = ldl_le_p(map.data);
    ipk_ram_unmap(&map);
    return true;
}

static bool mali_translate(MaliMmu *mmu, uint32_t addr, bool write, hwaddr *paddr)
{
    const uint32_t page_mask = ~(PAGE_SIZE_GPU - 1);
    uint32_t entry, pde;
    uint32_t *r = mmu->reg;
    uint32_t access = PTE_PRESENT | (write ? PTE_WRITE : PTE_READ);
    unsigned irq = MMU_IRQ_FAULT;

    if (!(r[MMU_STATUS / 4] & MMU_PAGING)) {
        *paddr = addr;
        return true;
    }
    if (r[MMU_STATUS / 4] & (MMU_FAULT | MMU_STALLED)) {
        return false;
    }
    if (!mali_load_word(mmu, r[MMU_DIRECTORY / 4] + 4 * (addr >> 22), &pde)) {
        irq = MMU_IRQ_BUS;
    } else if (pde & PTE_PRESENT) {
        if (!mali_load_word(mmu, (pde & page_mask) + 4 * extract32(addr, 12, 10),
                            &entry)) {
            irq = MMU_IRQ_BUS;
        } else if ((entry & access) == access) {
            *paddr = (entry & page_mask) | (addr & ~page_mask);
            return true;
        }
    }
    if (mmu->reads) {
        return false;
    }
    r[MMU_STATUS / 4] |= MMU_FAULT | (write ? MMU_FAULT_WRITE : 0);
    r[MMU_FAULT_ADDRESS / 4] = addr;
    mali_mmu_write(mmu, MMU_RAW, irq);
    return false;
}

bool mali_access(MaliMmu *mmu, hwaddr addr, void *bytes, unsigned size,
                 bool write)
{
    uint8_t *data = bytes;

    if (addr > UINT32_MAX || size - 1 > UINT32_MAX - addr) {
        return false;
    }
    while (size) {
        const unsigned offset = addr & (PAGE_SIZE_GPU - 1);
        uint32_t page = addr - offset;
        MaliPage *recent = &mmu->pages[(page / PAGE_SIZE_GPU) &
                                      (MALI_CACHED_PAGES - 1)];
        hwaddr paddr;
        IpkRam map;
        unsigned chunk = MIN(size, PAGE_SIZE_GPU - offset);

        if (!recent->ram.mrs.mr || recent->address != page ||
            write != recent->ram.is_write) {
            hwaddr physical_page;

            if (!mali_translate(mmu, addr, write, &paddr)) {
                return false;
            }
            address_space_cache_destroy(&recent->ram);
            physical_page = paddr - offset;
            if (physical_page) {
                int64_t length = address_space_cache_init(&recent->ram,
                    &address_space_memory, physical_page, PAGE_SIZE_GPU, write);

                if (length != PAGE_SIZE_GPU || !recent->ram.ptr ||
                    !memory_region_is_ram(recent->ram.mrs.mr) ||
                    (write && recent->ram.mrs.readonly)) {
                    address_space_cache_destroy(&recent->ram);
                } else if (mmu->reads) {
                    recent->ram_address = memory_region_get_ram_addr(recent->ram.mrs.mr) +
                        recent->ram.xlat;
                }
            }
            recent->address = page;
        }
        if (recent->ram.mrs.mr) {
            if (write) {
                dma_barrier(&address_space_memory, DMA_DIRECTION_FROM_DEVICE);
                address_space_write_cached(&recent->ram, offset, data, chunk);
                address_space_cache_invalidate(&recent->ram, offset, chunk);
            } else {
                mali_observe_read(mmu, recent->ram_address + offset, chunk);
                address_space_read_cached(&recent->ram, offset, data, chunk);
            }
        } else if (!ipk_ram_map(&map, paddr, chunk, write)) {
            return false;
        } else if (write) {
            ipk_ram_unmap(&map);
            if (dma_memory_write(&address_space_memory, paddr, data, chunk,
                                  MEMTXATTRS_UNSPECIFIED) != MEMTX_OK) {
                return false;
            }
        } else {
            if (mmu->reads) {
                mali_observe_read(mmu, mali_ram_address(&map), chunk);
            }
            memcpy(data, map.data, chunk);
            ipk_ram_unmap(&map);
        }
        addr += chunk;
        data += chunk;
        size -= chunk;
    }
    return true;
}

static uint32_t mali_writeback_pixel(uint32_t rgba, bool swap_rb)
{
    return swap_rb ? rgba :
        (rgba & 0xff00ff00) | ((rgba & 255) << 16) | ((rgba >> 16) & 255);
}

typedef struct MaliWriteback {
    hwaddr base;
    unsigned width, height, pitch;
    uint32_t clear;
    bool tiled, swap_rb;
    uint8_t clear_tile[MALI_TILE_SIDE * MALI_TILE_SIDE * 4];
} MaliWriteback;

static bool mali_writeback_config(MaliPp *pp, MaliWriteback *out)
{
    const uint32_t *r = pp->reg;
    const uint32_t *wb = r + PP_WB0 / 4;
    unsigned width = r[PP_WIDTH / 4] + 1, height = r[PP_HEIGHT / 4] + 1;
    bool tiled = wb[PP_WB_LAYOUT / 4] == PP_TILED;
    unsigned pitch = wb[PP_WB_PITCH / 4];
    uint32_t encoded_clear;

    /* The fbdev driver leaves the extent implicit for full-tile clears. */
    if (!r[PP_WIDTH / 4] && !r[PP_HEIGHT / 4]) {
        width = pitch * (tiled ? MALI_TILE_SIDE : 2);
        height = 4096;
    }
    if (!width || width > 4096 || !height || height > 4096 ||
        (r[PP_FRAME / 4] & 7) ||
        wb[0] != PP_COLOR_WRITEBACK || wb[PP_WB_FORMAT / 4] != PP_RGBA8888 ||
        wb[PP_WB_DOWNSAMPLE / 4] || wb[PP_WB_MRT / 4] > 1 ||
        r[PP_WB1 / 4] || r[PP_WB2 / 4] ||
        (!tiled && wb[PP_WB_LAYOUT / 4] != PP_LINEAR) ||
        pitch < (tiled ? DIV_ROUND_UP(width, MALI_TILE_SIDE) : DIV_ROUND_UP(width, 2)) ||
        pitch > 4096) {
        return false;
    }
    *out = (MaliWriteback) {
        .base = wb[PP_WB_ADDR / 4], .width = width, .height = height,
        .pitch = pitch, .clear = r[PP_CLEAR_COLOR / 4], .tiled = tiled,
        .swap_rb = wb[PP_WB_FLAGS / 4] & PP_SWAP_RB,
    };
    encoded_clear = mali_writeback_pixel(out->clear, out->swap_rb);
    for (unsigned i = 0; i < MALI_TILE_SIDE * MALI_TILE_SIDE; i++) {
        stl_le_p(out->clear_tile + 4 * i, encoded_clear);
    }
    return true;
}

static unsigned mali_pp_prepare_tile(MaliFragmentJob *job, const MaliWriteback *out,
                                     hwaddr list, MaliRasterTile *tile,
                                     GArray *triangles, unsigned *budget)
{
    uint8_t entry[16];
    uint32_t op, pointer;
    hwaddr block;
    unsigned x, y;
    MaliJobResult result;

    if (!mali_access(job->mmu, list, entry, sizeof(entry), false)) {
        return PP_BUS_ERROR;
    }
    op = ldl_le_p(entry + 4);
    if (op == TILE_LIST_END) {
        return PP_FRAME_DONE;
    }
    pointer = ldl_le_p(entry + 8);
    if ((op & 0xffff0000) != 0xb8000000 ||
        (pointer & 0xe0000003) != 0xe0000002) {
        return PP_INVALID_LIST;
    }
    block = (pointer & 0x1ffffffc) << 3;
    x = (op & 255) * MALI_TILE_SIDE;
    y = extract32(op, 8, 8) * MALI_TILE_SIDE;
    if (x >= out->width || y >= out->height) {
        return PP_INVALID_LIST;
    }
    tile->list = list;
    tile->x = x;
    tile->y = y;
    tile->cols = MIN(out->width - x, MALI_TILE_SIDE);
    tile->rows = MIN(out->height - y, MALI_TILE_SIDE);
    tile->first = triangles->len;
    result = mali_raster_prepare(job, block, triangles, budget);
    if (result != MALI_JOB_DONE) {
        return result == MALI_JOB_BUS_ERROR ? PP_BUS_ERROR : PP_INVALID_LIST;
    }
    tile->count = triangles->len - tile->first;
    return 0;
}

static hwaddr mali_tile_offset(const MaliWriteback *out, const MaliRasterTile *tile)
{
    if (out->tiled) {
        return (tile->y / MALI_TILE_SIDE * out->pitch + tile->x / MALI_TILE_SIDE) *
            sizeof(tile->pixels);
    }
    return tile->y * out->pitch * 8 + tile->x * 4;
}

static unsigned mali_pp_write_tile(MaliPp *pp, const MaliWriteback *out,
                                   const MaliRasterTile *tile)
{
    uint8_t encoded[sizeof(tile->pixels)];
    const uint8_t *data = tile->count ? encoded : out->clear_tile;
    hwaddr base = out->base + mali_tile_offset(out, tile);

    if (tile->count) {
        for (unsigned row = 0; row < tile->rows; row++) {
            for (unsigned col = 0; col < tile->cols; col++) {
                unsigned pixel = row * MALI_TILE_SIDE + col;
                unsigned index = out->tiled ? mali_tiled_index(col, row) : pixel;

                stl_le_p(encoded + 4 * index,
                         mali_writeback_pixel(tile->pixels[pixel], out->swap_rb));
            }
        }
    }
    if (out->tiled) {
        if (tile->cols != MALI_TILE_SIDE || tile->rows != MALI_TILE_SIDE) {
            return PP_INVALID_LIST;
        }
        return mali_access(&pp->mmu, base, (void *)data, sizeof(encoded), true) ?
            0 : PP_BUS_ERROR;
    }
    for (unsigned row = 0; row < tile->rows; row++) {
        const uint8_t *slice = tile->count ? data + 4 * MALI_TILE_SIDE * row : data;

        if (!mali_access(&pp->mmu, base + row * out->pitch * 8,
                         (void *)slice, tile->cols * 4, true)) {
            return PP_BUS_ERROR;
        }
    }
    return 0;
}

static unsigned mali_pp_serial(MaliPp *pp, MaliFragmentJob *job,
                               const MaliWriteback *out)
{
    g_autoptr(GArray) triangles = g_array_new(false, false, sizeof(MaliRasterTriangle));
    hwaddr list = pp->reg[PP_FRAME / 4];
    unsigned budget = 128 * 1024;
    MaliRasterTile tile;

    for (unsigned i = 0; i <= 256 * 256; i++, list += 16) {
        unsigned result;

        pp->reg[PP_CURRENT_LIST / 4] = list;
        g_array_set_size(triangles, 0);
        result = mali_pp_prepare_tile(job, out, list, &tile, triangles, &budget);
        if (result) {
            return result;
        }
        mali_raster_draw((const MaliRasterTriangle *)triangles->data, &tile, out->clear);
        result = mali_pp_write_tile(pp, out, &tile);
        if (result) {
            return result;
        }
    }
    return PP_INVALID_LIST;
}

static bool mali_writeback_disjoint(MaliMmu *mmu, hwaddr base, hwaddr length)
{
    g_autofree unsigned long *writes = bitmap_new(MALI_TRACKED_RAM_PAGES);

    if (!length || base + length > (UINT64_C(1) << 32)) {
        return false;
    }
    while (length) {
        unsigned bytes = MIN(length, PAGE_SIZE_GPU - (base & (PAGE_SIZE_GPU - 1)));
        hwaddr phys;
        IpkRam map;
        bool recorded;

        if (!mali_translate(mmu, base, true, &phys) ||
            !ipk_ram_map(&map, phys, bytes, true)) {
            return false;
        }
        recorded = mali_record_ram(writes, mali_ram_address(&map), bytes);
        ipk_ram_unmap(&map);
        if (!recorded) {
            return false;
        }
        base += bytes;
        length -= bytes;
    }
    /* RAM offsets account for bus aliases. Reads include both page walks. */
    return !mmu->reads->overflow &&
        !bitmap_intersects(mmu->reads->pages, writes, MALI_TRACKED_RAM_PAGES);
}

struct MaliRasterTask {
    const MaliRasterTriangle *triangles;
    MaliRasterTile *tiles;
    unsigned next, count;
    uint32_t clear;
};

static void mali_raster_task(MaliRasterTask *task)
{
    unsigned first;

    while ((first = qatomic_fetch_add(&task->next, MALI_TILES_PER_BATCH)) < task->count) {
        unsigned end = MIN(first + MALI_TILES_PER_BATCH, task->count);

        for (unsigned i = first; i < end; i++) {
            mali_raster_draw(task->triangles, &task->tiles[i], task->clear);
        }
    }
}

static gpointer mali_raster_worker(gpointer data)
{
    MaliRasterWorker *worker = data;

    for (;;) {
        qemu_sem_wait(&worker->ready);
        if (!worker->task) {
            return NULL;
        }
        mali_raster_task(worker->task);
        qemu_sem_post(&worker->complete);
    }
}

static void mali_raster_parallel(IpkMali *s, GArray *triangles, GArray *tiles,
                                 uint32_t clear)
{
    MaliRasterTask task = {
        .triangles = (const MaliRasterTriangle *)triangles->data,
        .tiles = (MaliRasterTile *)tiles->data,
        .count = tiles->len,
        .clear = clear,
    };
    unsigned workers = s->worker_count;

    /* Both PP bottom halves share the main AioContext. Only the pixel
     * calculation runs on workers, and this job waits for all of them. */
    for (unsigned i = 0; i < workers; i++) {
        s->workers[i].task = &task;
        qemu_sem_post(&s->workers[i].ready);
    }
    mali_raster_task(&task);
    for (unsigned i = 0; i < workers; i++) {
        qemu_sem_wait(&s->workers[i].complete);
    }
}

static unsigned mali_pp_parallel(MaliPp *pp, MaliFragmentJob *job,
                                 const MaliWriteback *out)
{
    g_autoptr(GArray) triangles = g_array_new(false, false, sizeof(MaliRasterTriangle));
    g_autoptr(GArray) tiles = g_array_new(false, false, sizeof(MaliRasterTile));
    g_autofree unsigned long *pages = bitmap_new(MALI_TRACKED_RAM_PAGES);
    MaliReadSet reads = { .pages = pages };
    hwaddr list = pp->reg[PP_FRAME / 4];
    hwaddr span = 0;
    unsigned budget = 128 * 1024;
    unsigned result = 0;

    /* Read ahead without raising a fault. The serial path handles any alias
     * or fault at its original point in the tile stream. */
    job->mmu->reads = &reads;
    for (unsigned i = 0; i < MALI_PARALLEL_TILES; i++, list += 16) {
        MaliRasterTile tile = { 0 };
        hwaddr bytes;

        result = mali_pp_prepare_tile(job, out, list, &tile, triangles, &budget);
        if (result) {
            break;
        }
        if (out->tiled && (tile.cols != MALI_TILE_SIDE || tile.rows != MALI_TILE_SIDE)) {
            break;
        }
        bytes = out->tiled ? sizeof(tile.pixels) :
            (tile.rows - 1) * out->pitch * 8 + tile.cols * 4;
        span = MAX(span, mali_tile_offset(out, &tile) + bytes);
        g_array_append_val(tiles, tile);
    }
    bool ready = result == PP_FRAME_DONE && triangles->len >= 64 &&
        mali_writeback_disjoint(job->mmu, out->base, span);

    job->mmu->reads = NULL;
    if (!ready) {
        mali_fragment_job_clear(job);
        *job = (MaliFragmentJob) { .mmu = &pp->mmu };
        mali_mmu_release(&pp->mmu);
        return 0;
    }

    mali_raster_parallel(pp->mali, triangles, tiles, out->clear);
    for (unsigned i = 0; i < tiles->len; i++) {
        const MaliRasterTile *tile = &g_array_index(tiles, MaliRasterTile, i);

        pp->reg[PP_CURRENT_LIST / 4] = tile->list;
        result = mali_pp_write_tile(pp, out, tile);
        if (result) {
            return result;
        }
    }
    pp->reg[PP_CURRENT_LIST / 4] = list;
    return PP_FRAME_DONE;
}

static unsigned mali_pp_frame(MaliPp *pp, MaliFragmentJob *job)
{
    MaliWriteback out;
    unsigned result = 0;

    if (!mali_writeback_config(pp, &out)) {
        return PP_INVALID_LIST;
    }
    if (pp->mali->worker_count &&
        (size_t)out.width * out.height >= 64 * MALI_TILE_SIDE * MALI_TILE_SIDE) {
        result = mali_pp_parallel(pp, job, &out);
    }
    return result ? result : mali_pp_serial(pp, job, &out);
}

static void mali_pp_update(MaliPp *pp)
{
    qemu_set_irq(pp->irq, !!irq_value(pp->reg, PP_RAW, PP_MASK));
}

static void mali_pp_run(void *opaque)
{
    MaliPp *pp = opaque;
    MaliFragmentJob job = { .mmu = &pp->mmu };
    unsigned result = mali_pp_frame(pp, &job);

    mali_fragment_job_clear(&job);
    mali_mmu_release(&pp->mmu);

    pp->reg[PP_STATUS / 4] &= ~PP_RUNNING;
    if (!(pp->mmu.reg[MMU_STATUS / 4] & MMU_FAULT)) {
        pp->reg[PP_RAW / 4] |= result;
        mali_pp_update(pp);
    }
}

static void mali_pp_reset(MaliPp *pp, uint32_t raw)
{
    qemu_bh_cancel(pp->job);
    memset(pp->reg, 0, sizeof(pp->reg));
    pp->reg[PP_RAW / 4] = raw;
    mali_pp_update(pp);
}

static bool pp_storage(unsigned off)
{
    return off <= PP_FRAME_END ||
           (off >= PP_WB0 && off <= PP_WB2 + PP_WB_END && (off & 255) <= PP_WB_END) ||
           (off >= PP_WRITE_BOUNDARY && off <= PP_PERF_LAST);
}

static void mali_pp_write(MaliPp *pp, unsigned off, uint32_t val)
{
    uint32_t *r = pp->reg;

    switch (off) {
    case PP_COMMAND:
        if (val & (PP_FORCE_RESET | PP_SOFT_RESET)) {
            mali_pp_reset(pp, val & PP_SOFT_RESET ? PP_RESET_DONE : 0);
        } else if (val & PP_STOP) {
            qemu_bh_cancel(pp->job);
            r[PP_STATUS / 4] = PP_STOPPED;
        } else if ((val & PP_START) && !(r[PP_STATUS / 4] & PP_RUNNING)) {
            r[PP_STATUS / 4] = PP_RUNNING;
            qemu_bh_schedule(pp->job);
        }
        break;
    case PP_RAW:
        r[off / 4] |= val & 0x1fff;
        break;
    case PP_CLEAR:
        r[PP_RAW / 4] &= ~val;
        break;
    case PP_MASK:
        r[off / 4] = val & 0x1fff;
        break;
    default:
        if (pp_storage(off)) {
            r[off / 4] = val;
        }
        break;
    }
    mali_pp_update(pp);
}

static void mali_gp_write(IpkMali *s, unsigned off, uint32_t val)
{
    uint32_t *r = s->gp;

    switch (off) {
    case GP_COMMAND: {
        uint32_t completion = 0;

        if (val & GP_RESET) {
            memset(r, 0, sizeof(s->gp));
            r[GP_RAW / 4] = GP_RESET_DONE;
        } else if (val & GP_STOP) {
            r[GP_STATUS / 4] = GP_STOPPED;
            r[GP_RAW / 4] |= BIT(12);
        } else {
            if (val & BIT(0)) {
                MaliJobResult result = mali_vertex_list(&s->gp_mmu, r[0], r[1]);

                if (result != MALI_JOB_DONE) {
                    if (!(s->gp_mmu.reg[MMU_STATUS / 4] & MMU_FAULT)) {
                        r[GP_RAW / 4] |= result == MALI_JOB_BUS_ERROR ?
                            GP_BUS_ERROR : GP_INVALID_VS;
                    }
                    goto command_done;
                }
                completion |= GP_VS_END;
            }
            if (val & BIT(1)) {
                MaliJobResult result = mali_primitive_list(&s->gp_mmu, r[2], r[3],
                                                             r[4], r[5]);

                if (result != MALI_JOB_DONE) {
                    if (!(s->gp_mmu.reg[MMU_STATUS / 4] & MMU_FAULT)) {
                        r[GP_RAW / 4] |= result == MALI_JOB_BUS_ERROR ?
                            GP_BUS_ERROR : GP_INVALID_PLBU;
                    }
                    completion = 0;
                    goto command_done;
                }
                completion |= GP_PLBU_END;
            }
        }
command_done:
        mali_mmu_release(&s->gp_mmu);
        r[GP_RAW / 4] |= completion;
        break;
    }
    case GP_RAW:
        r[off / 4] |= val;
        break;
    case GP_CLEAR:
        r[GP_RAW / 4] &= ~val;
        break;
    default:
        if (off <= 0x14 || off == GP_MASK || (off >= 0x34 && off < GP_STATUS)) {
            r[off / 4] = val;
        }
        break;
    }
    qemu_set_irq(s->gp_irq, !!irq_value(r, GP_RAW, GP_MASK));
}

static MaliMmu *mali_mmu_at(IpkMali *s, unsigned index)
{
    return index ? &s->pp[index - 1].mmu : &s->gp_mmu;
}

static uint64_t mali_read(void *opaque, hwaddr off, unsigned size)
{
    IpkMali *s = opaque;

    if (off < sizeof(s->gp)) {
        if (off == GP_VERSION) {
            return 0x0b070100;
        }
        return off == GP_IRQ ? irq_value(s->gp, GP_RAW, GP_MASK) : s->gp[off / 4];
    }
    if (off >= L2_BASE && off < L2_BASE + sizeof(s->l2)) {
        return s->l2[(off - L2_BASE) / 4];
    }
    if (off >= PMU_BASE && off < PMU_BASE + sizeof(s->pmu)) {
        return s->pmu[(off - PMU_BASE) / 4];
    }
    if (off >= MMU_BASE && off < MMU_BASE + 3 * MMU_STRIDE) {
        MaliMmu *mmu = mali_mmu_at(s, (off - MMU_BASE) / MMU_STRIDE);

        off %= MMU_STRIDE;
        return off < sizeof(mmu->reg) ? mali_mmu_read(mmu, off) : 0;
    }
    if (off >= PP_BASE && off < PP_BASE + ARRAY_SIZE(s->pp) * PP_STRIDE) {
        MaliPp *pp = &s->pp[(off - PP_BASE) / PP_STRIDE];

        off %= PP_STRIDE;
        if (off == PP_VERSION) {
            return 0xcd070100;
        }
        if (off == PP_IRQ) {
            return irq_value(pp->reg, PP_RAW, PP_MASK);
        }
        return off < sizeof(pp->reg) ? pp->reg[off / 4] : 0;
    }
    return 0;
}

static void mali_write(void *opaque, hwaddr off, uint64_t value, unsigned size)
{
    IpkMali *s = opaque;

    if (off < sizeof(s->gp)) {
        mali_gp_write(s, off, value);
    } else if (off >= L2_BASE + 0x18 && off < L2_BASE + sizeof(s->l2)) {
        s->l2[(off - L2_BASE) / 4] = value;
    } else if (off >= PMU_BASE && off < PMU_BASE + sizeof(s->pmu)) {
        unsigned index = (off - PMU_BASE) / 4;

        switch (index) {
        case 0: s->pmu[2] &= ~value; s->pmu[4] |= BIT(0); break;
        case 1: s->pmu[2] |= value; s->pmu[4] |= BIT(0); break;
        case 6: s->pmu[4] &= ~value; break;
        case 3:
        case 9: s->pmu[index] = value; break;
        }
    } else if (off >= MMU_BASE && off < MMU_BASE + 3 * MMU_STRIDE) {
        MaliMmu *mmu = mali_mmu_at(s, (off - MMU_BASE) / MMU_STRIDE);

        off %= MMU_STRIDE;
        if (off < sizeof(mmu->reg)) {
            mali_mmu_write(mmu, off, value);
        }
    } else if (off >= PP_BASE && off < PP_BASE + ARRAY_SIZE(s->pp) * PP_STRIDE) {
        MaliPp *pp = &s->pp[(off - PP_BASE) / PP_STRIDE];

        off %= PP_STRIDE;
        if (off < sizeof(pp->reg)) {
            mali_pp_write(pp, off, value);
        }
    }
}

static const MemoryRegionOps mali_ops = {
    .read = mali_read,
    .write = mali_write,
    .endianness = DEVICE_LITTLE_ENDIAN,
    .valid = { .min_access_size = 4, .max_access_size = 4 },
    .impl = { .min_access_size = 4, .max_access_size = 4 },
};

static void mali_reset(DeviceState *dev)
{
    IpkMali *s = IPK_MALI(dev);

    memset(s->gp, 0, sizeof(s->gp));
    memset(s->l2, 0, sizeof(s->l2));
    memset(s->pmu, 0, sizeof(s->pmu));
    qemu_irq_lower(s->gp_irq);
    mali_mmu_reset(&s->gp_mmu);
    for (unsigned i = 0; i < ARRAY_SIZE(s->pp); i++) {
        mali_pp_reset(&s->pp[i], 0);
        mali_mmu_reset(&s->pp[i].mmu);
    }
}

static void mali_init(Object *obj)
{
    IpkMali *s = IPK_MALI(obj);
    SysBusDevice *bus = SYS_BUS_DEVICE(obj);

    memory_region_init_io(&s->io, obj, &mali_ops, s, TYPE_IPK_MALI, MMIO_SIZE);
    sysbus_init_mmio(bus, &s->io);
    sysbus_init_irq(bus, &s->gp_irq);
    sysbus_init_irq(bus, &s->gp_mmu.irq);
    for (unsigned i = 0; i < ARRAY_SIZE(s->pp); i++) {
        s->pp[i].mali = s;
        s->pp[i].job = qemu_bh_new(mali_pp_run, &s->pp[i]);
        sysbus_init_irq(bus, &s->pp[i].irq);
        sysbus_init_irq(bus, &s->pp[i].mmu.irq);
    }
}

static void mali_realize(DeviceState *dev, Error **errp)
{
    IpkMali *s = IPK_MALI(dev);

    if (!s->render_threads || s->render_threads > MALI_RENDER_THREADS) {
        error_setg(errp, "render-threads must be between 1 and %u",
                   MALI_RENDER_THREADS);
        return;
    }
    if (!s->enabled) {
        return;
    }
    for (unsigned i = 0; i + 1 < s->render_threads; i++) {
        MaliRasterWorker *worker = &s->workers[i];

        qemu_sem_init(&worker->ready, 0);
        qemu_sem_init(&worker->complete, 0);
        worker->thread = g_thread_try_new("ipk-mali-pp", mali_raster_worker,
                                         worker, NULL);
        if (!worker->thread) {
            qemu_sem_destroy(&worker->complete);
            qemu_sem_destroy(&worker->ready);
            break;
        }
        s->worker_count++;
    }
}

static void mali_stop_workers(IpkMali *s)
{
    for (unsigned i = 0; i < s->worker_count; i++) {
        MaliRasterWorker *worker = &s->workers[i];

        worker->task = NULL;
        qemu_sem_post(&worker->ready);
        g_thread_join(worker->thread);
        qemu_sem_destroy(&worker->complete);
        qemu_sem_destroy(&worker->ready);
    }
    s->worker_count = 0;
}

static void mali_unrealize(DeviceState *dev)
{
    IpkMali *s = IPK_MALI(dev);

    for (unsigned i = 0; i < ARRAY_SIZE(s->pp); i++) {
        qemu_bh_cancel(s->pp[i].job);
    }
    mali_stop_workers(s);
}

static void mali_finalize(Object *obj)
{
    IpkMali *s = IPK_MALI(obj);

    for (unsigned i = 0; i < ARRAY_SIZE(s->pp); i++) {
        qemu_bh_delete(s->pp[i].job);
    }
    mali_stop_workers(s);
}

static const Property mali_properties[] = {
    DEFINE_PROP_BOOL("enabled", IpkMali, enabled, false),
    DEFINE_PROP_UINT8("render-threads", IpkMali, render_threads, MALI_RENDER_THREADS),
};

static void mali_class_init(ObjectClass *klass, void *data)
{
    DeviceClass *dc = DEVICE_CLASS(klass);

    dc->realize = mali_realize;
    dc->unrealize = mali_unrealize;
    device_class_set_props(dc, mali_properties);
    device_class_set_legacy_reset(dc, mali_reset);
}

static const TypeInfo mali_type = {
    .name = TYPE_IPK_MALI,
    .parent = TYPE_SYS_BUS_DEVICE,
    .instance_size = sizeof(IpkMali),
    .instance_init = mali_init,
    .instance_finalize = mali_finalize,
    .class_init = mali_class_init,
};

static void mali_register(void)
{
    type_register_static(&mali_type);
}

type_init(mali_register)
