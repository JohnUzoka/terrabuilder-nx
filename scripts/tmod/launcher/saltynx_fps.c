// FPS and resolution for SaltyNX-based console overlays (Status Monitor and its forks).
//
// Those overlays do not measure anything: they read a block that SaltyNX's NX-FPS plugin fills in
// by hooking the game's present call (nvnQueuePresentTexture, eglSwapBuffers or vkQueuePresentKHR).
// This port renders through Mesa's nouveau driver linked inside the NRO and talks to nvdrv
// directly, so none of the three symbols is imported from a module SaltyNX can patch and the block
// stays empty ("Game is not running or it's incompatible"). Here we write the block ourselves, in
// SaltyNX's format (struct NxFpsSharedBlock, 174 packed bytes, magic 0x465053): the overlay finds
// it by scanning the shared page 4 bytes at a time.
//
// Method and block layout come from the masseffect-nx port's switch_saltynx.cpp, which proved it
// on the same console: SaltySD hands out one shared page through IPC (command 7) and reserves
// slots in it (command 6). The overlay clears `plugin_active` and the resolution mark and waits
// 100 ms for the game to set them again, so the present path (saltynx_present) refreshes both on
// every regular frame; a once-per-second thread attaches the block, seeds it and reconnects.
//
// Nothing happens without SaltyNX: the SaltySD port does not exist and every attempt fails fast.
// References: masagrator/SaltyNX (saltysd_core), masagrator/Status-Monitor-Overlay (Utils.hpp).

#include <inttypes.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <switch.h>
#include <io_util.h>

#define NX_FPS_MAGIC UINT32_C(0x465053)  // "SPF"
#define SHARED_SIZE 0x1000               // SaltySD maps one page
#define API_GL 2                         // block's API field: 0 unknown, 1 NVN, 2 GL/EGL, 3 Vulkan

typedef struct __attribute__((packed)) {
    uint16_t width;
    uint16_t height;
    uint16_t calls;
} ResolutionCalls;

// SaltyNX's struct NxFpsSharedBlock. The overlay checks that it is 174 bytes.
typedef struct __attribute__((packed)) {
    uint32_t magic;
    uint8_t fps;
    float fps_average;
    bool plugin_active;
    uint8_t fps_blocked;
    uint8_t fps_mode;
    uint8_t zero_sync;
    uint8_t applied_patch;
    uint8_t api;
    uint32_t ticks[10];
    uint8_t buffers;
    uint8_t buffers_set;
    uint8_t buffers_active;
    uint8_t buffers_active_set;
    uint8_t display_sync;
    ResolutionCalls render[8];
    ResolutionCalls viewport[8];
    bool force_refresh_original;
    bool no_force_60_in_base;
    bool force_suspension;
    uint8_t refresh_current;
    float read_per_second;
    uint8_t fps_blocked_base;
    uint64_t frame_number;
    int8_t buffers_expected;
} BlockFps;

_Static_assert(sizeof(BlockFps) == 174, "the overlay expects 174 bytes");

static SharedMemory g_memory;
static bool g_mapped;
static uint8_t *g_base;
static size_t g_bytes;
static _Atomic(BlockFps *) g_fps;
static atomic_uint_fast64_t g_frames;  // regular presents since startup
static atomic_uint g_width, g_height;

// Thread-private state.
static uint8_t g_last_fps;
static float g_last_average;
static uint16_t g_last_width, g_last_height;
static uint64_t g_last_frames;
static int g_attempts;
static bool g_warned_connection, g_warned_published, g_warned_no_site, g_warned_no_memory;

// Present-path state (render thread only).
static uint64_t g_tick_previous;
static unsigned g_tick_pos;
static const BlockFps *g_last_seen;

static Thread g_thread;
static atomic_flag g_started = ATOMIC_FLAG_INIT;

static Result reserve_memory(Service *s, uint64_t size, uint64_t *displacement)
{
    return serviceDispatchInOut(s, 6, size, *displacement, .in_send_pid = true);
}

static Result request_handler(Service *s, Handle *output)
{
    return serviceDispatch(s, 7, .in_send_pid = true,
        .out_handle_attrs = { SfOutHandleAttr_HipcCopy }, .out_handles = output);
}

static Result finish(Service *s)
{
    const uint64_t zero = 0;
    return serviceDispatchIn(s, 0, zero, .in_send_pid = true);
}

static void *search_mark_in(uint8_t *base, size_t bytes, uint32_t mark)
{
    if (!base)
        return NULL;
    for (size_t offset = 0; offset + sizeof(uint32_t) <= bytes; offset += 4) {
        uint32_t read;
        memcpy(&read, base + offset, sizeof read);
        if (read == mark)
            return base + offset;
    }
    return NULL;
}

// The page is shared by several clients and not reset when we start, so a good pointer can go bad.
static bool valid_block(const BlockFps *block)
{
    return block && block->magic == NX_FPS_MAGIC;
}

// Everything the overlay needs to show FPS and RES, written as soon as the block exists.
static void seed_block(BlockFps *block)
{
    block->plugin_active = true;  // the overlay clears it to check that we are still alive
    block->api = API_GL;
    block->fps = g_last_fps;
    block->fps_average = g_last_average;
    block->frame_number = g_last_frames;
    if (g_last_width && g_last_height) {
        // `calls` cannot be 0xFFFF: that is the mark the overlay asks the resolution with.
        const uint16_t how_many = g_last_fps ? (uint16_t)g_last_fps : (uint16_t)1;
        const ResolutionCalls r = { g_last_width, g_last_height, how_many };
        block->render[0] = r;
        block->viewport[0] = r;
    }
    // The overlay averages from ticks[]; at zero it shows "inf". present() refines them.
    if (g_last_fps != 0 && block->ticks[0] == 0) {
        const uint32_t per_frame = (uint32_t)(armGetSystemTickFreq() / g_last_fps);
        for (unsigned i = 0; i < 10; ++i)
            block->ticks[i] = per_frame;
    }
}

static void warn_published(const BlockFps *block)
{
    if (g_warned_published)
        return;
    g_warned_published = true;
    io_debugf("NX_SALTYNX published: FPS=%u RES=%ux%u at offset 0x%X", (unsigned)g_last_fps,
        (unsigned)g_last_width, (unsigned)g_last_height,
        g_base ? (unsigned)((const uint8_t *)block - g_base) : 0u);
}

// Page already mapped: look for the block again. Cheap, no IPC.
static bool hook(void)
{
    BlockFps *block = search_mark_in(g_base, g_bytes, NX_FPS_MAGIC);
    if (block) {
        atomic_store_explicit(&g_fps, block, memory_order_release);
        seed_block(block);
        warn_published(block);
    }
    return block != NULL;
}

// If SaltyNX was injected into this process its page is already mapped here.
static bool search_own_shared_memory(void)
{
    uint64_t address = 0;
    for (int regions = 0; regions < 4096; ++regions) {
        MemoryInfo info;
        u32 pages = 0;
        memset(&info, 0, sizeof info);
        if (R_FAILED(svcQueryMemory(&info, &pages, address)) || info.size == 0)
            return false;
        if (info.type == MemType_SharedMem && (info.perm & Perm_R) && info.size >= SHARED_SIZE) {
            uint8_t *base = (uint8_t *)(uintptr_t)info.addr;
            const size_t bytes = info.size < 0x10000 ? (size_t)info.size : 0x10000;
            if (search_mark_in(base, bytes, NX_FPS_MAGIC)) {
                g_base = base;
                g_bytes = bytes;
                return true;
            }
        }
        const uint64_t next = info.addr + info.size;
        if (next <= address)
            return false;
        address = next;
    }
    return false;
}

// A forwarder/hbloader process may have a session cap of 1, used by libnx for "sm:". Raise the cap
// (needs no privilege, but the SVC may not be allowed: check the hint first), or release "sm:" for a
// moment. Returns true if a session fits; *sm_closed tells the caller to bring "sm:" back.
static bool has_site(Handle limit)
{
    s64 now = 0, cap = 0;
    if (R_FAILED(svcGetResourceLimitCurrentValue(&now, limit, LimitableResource_Sessions)) ||
        R_FAILED(svcGetResourceLimitLimitValue(&cap, limit, LimitableResource_Sessions)))
        return true;  // unreadable: try anyway
    return now < cap;
}

static Handle open_limit(void)
{
    u64 raw = 0;
    if (R_SUCCEEDED(svcGetInfo(&raw, InfoType_ResourceLimit, INVALID_HANDLE, 0)))
        return (Handle)raw;
    if (R_SUCCEEDED(svcGetInfo(&raw, InfoType_ResourceLimit, CUR_PROCESS_HANDLE, 0)))
        return (Handle)raw;
    return INVALID_HANDLE;
}

static bool make_site(bool *sm_closed, bool allow_drop_sm)
{
    *sm_closed = false;
    const Handle limit = open_limit();
    if (limit == INVALID_HANDLE)
        return true;
    bool site = has_site(limit);
    if (!site && envIsSyscallHinted(0x7E)) {  // svcSetResourceLimitLimitValue
        s64 cap = 0;
        svcGetResourceLimitLimitValue(&cap, limit, LimitableResource_Sessions);
        if (R_SUCCEEDED(svcSetResourceLimitLimitValue(limit, LimitableResource_Sessions, (u64)(cap + 4)))) {
            site = has_site(limit);
            io_debugf("NX_SALTYNX raised the process session cap %lld -> %lld", (long long)cap, (long long)(cap + 4));
        }
    }
    if (!site && allow_drop_sm) {
        smExit();  // reference-counted by libnx; if it really closes there is room
        if (has_site(limit)) {
            *sm_closed = true;
            site = true;
        } else {
            smInitialize();
        }
    }
    svcCloseHandle(limit);
    return site;
}

static void start(void)
{
    BlockFps *previous = atomic_load_explicit(&g_fps, memory_order_acquire);
    if (!valid_block(previous))
        atomic_store_explicit(&g_fps, NULL, memory_order_release);
    else
        return;

    if (g_mapped && hook())
        return;

    // "sm:" is only released from the third attempt on (startup has opened its services by then),
    // and after the first quarter-minute only once per minute.
    const bool drop_sm = g_attempts >= 3 && (g_attempts < 15 || (g_attempts % 60) == 0);
    bool sm_closed = false;
    const bool with_site = make_site(&sm_closed, drop_sm);
    const int laps = sm_closed ? 1 : (g_attempts == 0 ? 20 : 2);

    // "SaltySD" serves commands 6 and 7; "InjectServ" connects and then closes the session.
    static const char *const ports[2] = { "SaltySD", "InjectServ" };
    uint64_t displacement = 0;
    bool reserved = false, ready = false;
    Result rc_port = 0, rc_handler = 0;
    const char *name = NULL;

    for (int i = 0; i < laps && !ready && with_site; ++i) {
        for (int p = 0; p < 2; ++p) {
            Handle port = INVALID_HANDLE;
            rc_port = svcConnectToNamedPort(&port, ports[p]);
            if (R_FAILED(rc_port))
                continue;
            Service service;
            memset(&service, 0, sizeof service);
            service.session = port;

            bool have_page = g_mapped;
            if (!have_page) {
                Handle memory = INVALID_HANDLE;
                rc_handler = request_handler(&service, &memory);
                if (R_SUCCEEDED(rc_handler)) {
                    shmemLoadRemote(&g_memory, memory, SHARED_SIZE, Perm_Rw);
                    if (R_SUCCEEDED(shmemMap(&g_memory))) {
                        g_base = shmemGetAddr(&g_memory);
                        g_bytes = SHARED_SIZE;
                        g_mapped = true;
                        have_page = true;
                    }
                }
            }
            if (have_page) {
                ready = true;
                name = ports[p];
                // Reuse an existing block; allocating on every boot would eat the 4 KB page.
                if (!search_mark_in(g_base, g_bytes, NX_FPS_MAGIC))
                    reserved = R_SUCCEEDED(reserve_memory(&service, sizeof(BlockFps), &displacement));
            }
            finish(&service);
            // The port accepts a single session: our end must be released or the overlay can never connect.
            svcCloseHandle(port);
            if (ready)
                break;
        }
        if (!ready)
            svcSleepThread(10 * 1000 * 1000);
    }

    if (sm_closed)
        smInitialize();

    if (name && !g_warned_connection) {
        g_warned_connection = true;
        io_debugf("NX_SALTYNX connected through %s", name);
    }
    if (!g_mapped) {
        if (R_FAILED(rc_handler) && !g_warned_no_memory) {
            g_warned_no_memory = true;
            io_debugf("NX_SALTYNX a port connects but gives no shared memory: 0x%X", (unsigned)rc_handler);
        }
        if (!search_own_shared_memory()) {
            ++g_attempts;
            if (g_attempts == 5 || g_attempts == 30 || g_attempts % 600 == 0)
                io_debugf("NX_SALTYNX no SaltyNX yet (attempt %d, last port error 0x%X)", g_attempts, (unsigned)rc_port);
            return;
        }
        g_mapped = true;
        io_debugf("NX_SALTYNX no session on the ports, but their shared memory was already mapped here");
    }

    BlockFps *block = search_mark_in(g_base, g_bytes, NX_FPS_MAGIC);
    if (!block && reserved) {
        block = (BlockFps *)(g_base + displacement);
        memset(block, 0, sizeof *block);
        block->magic = NX_FPS_MAGIC;
        io_debugf("NX_SALTYNX FPS block created at offset 0x%X", (unsigned)displacement);
    } else if (!block && !g_warned_no_site) {
        g_warned_no_site = true;
        io_debugf("NX_SALTYNX no room for the FPS block; retrying once per second");
    }
    if (block) {
        atomic_store_explicit(&g_fps, block, memory_order_release);
        seed_block(block);
        warn_published(block);
        g_attempts = 0;
    } else {
        ++g_attempts;
    }
}

// Once per second: measure, attach the block if it is missing, seed it.
static void thread_main(void *arg)
{
    (void)arg;
    const uint64_t freq = armGetSystemTickFreq();
    const uint64_t first = armGetSystemTick();
    uint64_t last = first, last_frames = 0;
    for (;;) {
        start();  // first pass happens at once, before any frame
        svcSleepThread(1000ULL * 1000 * 1000);
        const uint64_t now = armGetSystemTick();
        const uint64_t frames = atomic_load_explicit(&g_frames, memory_order_relaxed);
        const double window = (double)(now - last) / (double)freq;
        const double total = (double)(now - first) / (double)freq;
        const double fps = window > 0.0 ? (double)(frames - last_frames) / window : 0.0;
        g_last_fps = (uint8_t)((fps > 255.0 ? 255.0 : fps) + 0.5);
        g_last_average = total > 0.0 ? (float)((double)frames / total) : 0.0f;
        const unsigned w = atomic_load_explicit(&g_width, memory_order_relaxed);
        const unsigned h = atomic_load_explicit(&g_height, memory_order_relaxed);
        if (w && h) {
            g_last_width = (uint16_t)w;
            g_last_height = (uint16_t)h;
        }
        g_last_frames = frames;
        last = now;
        last_frames = frames;

        BlockFps *block = atomic_load_explicit(&g_fps, memory_order_acquire);
        if (!valid_block(block)) {
            start();
            block = atomic_load_explicit(&g_fps, memory_order_acquire);
        }
        if (block)
            seed_block(block);
    }
}

// Called on every regular present (not on the extra copies), from the render thread.
void mono_nx_saltynx_present(uint32_t width, uint32_t height)
{
    if (!atomic_flag_test_and_set(&g_started)) {
        if (R_SUCCEEDED(threadCreate(&g_thread, thread_main, NULL, NULL, 0x8000, 0x3B, -2)))
            threadStart(&g_thread);
        else
            io_debugf("NX_SALTYNX could not start its thread");
    }
    atomic_fetch_add_explicit(&g_frames, 1, memory_order_relaxed);
    atomic_store_explicit(&g_width, width, memory_order_relaxed);
    atomic_store_explicit(&g_height, height, memory_order_relaxed);

    BlockFps *block = atomic_load_explicit(&g_fps, memory_order_acquire);
    if (!valid_block(block)) {
        // The one-second thread recovers it; no IPC or scanning on the render thread.
        if (block)
            atomic_store_explicit(&g_fps, NULL, memory_order_release);
        return;
    }
    block->plugin_active = true;
    block->api = API_GL;

    // A different block (the overlay opened late): the previous tick is minutes old, drop it.
    if (g_last_seen != block) {
        g_last_seen = block;
        g_tick_previous = 0;
    }
    const uint64_t now = armGetSystemTick();
    if (g_tick_previous != 0) {
        const uint64_t jump = now - g_tick_previous;
        block->ticks[g_tick_pos] = jump > 0xFFFFFFFFull ? 0xFFFFFFFFu : (uint32_t)jump;
        g_tick_pos = (g_tick_pos + 1) % 10;
        block->frame_number = atomic_load_explicit(&g_frames, memory_order_relaxed);
    }
    g_tick_previous = now;
    if (width && height) {
        const uint16_t how_many = block->fps ? block->fps : (uint16_t)1;
        const ResolutionCalls r = { (uint16_t)width, (uint16_t)height, how_many };
        block->render[0] = r;
        block->viewport[0] = r;
    }
}
