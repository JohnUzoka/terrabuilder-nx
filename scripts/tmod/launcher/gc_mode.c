// Play-time SGen soft heap limit (tModLoader builds).
//
// Above SGen's soft limit every major collection is forced and serial (about 490 ms on a Switch
// Lite at stock clocks), and the next one is allowed after only four nurseries of growth. In-world
// the Fargo's Souls set keeps about 813 MB of SGen heap (670 MB live plus block fragmentation)
// against a 712 MB soft limit, so a major ran every ~100 s of play. The low limit exists for world
// loading and saves: with a 904 MB limit, a world load's allocation burst reached the 968 MB cap
// and ran out of memory (run 46).
//
// The patched game calls Main._NXGcPlay(true) while a world is being played and false on the menu,
// during world loading and while a world or player save runs (GcModePatch.cs). In play the soft
// limit is the heap cap minus NX_GC_PLAY_HEADROOM_MB, so the next major waits for that much more
// growth; otherwise it is the configured limit. SGen reads the limit under its GC lock; a word store
// from another thread takes effect at the next allocation check. soft_heap_limit and max_heap_size
// are static in sgen-memory-governor.c: build_tmod_modset_nro.py links a copy of the runtime
// archive with both made global.
#include <stdatomic.h>
#include <stddef.h>
#include <io_util.h>
#include <mono/metadata/loader.h>
#include <mono/metadata/object.h>

#define NX_GC_PLAY_HEADROOM_MB 96

extern size_t soft_heap_limit;
extern size_t max_heap_size;

static size_t safe_limit, play_limit;
static atomic_int mode = -1; // -1 unset, 0 safe, 1 play

static void gc_play(MonoBoolean playing)
{
    if (!play_limit)
        return;
    int want = playing ? 1 : 0;
    if (atomic_exchange_explicit(&mode, want, memory_order_relaxed) == want)
        return;
    size_t limit = want ? play_limit : safe_limit;
    __atomic_store_n(&soft_heap_limit, limit, __ATOMIC_RELAXED);
    io_debugf("NX_GC_MODE %s soft_heap_limit=%zu MB", want ? "play" : "safe", limit >> 20);
}

// After mono_jit_init (which parsed MONO_GC_PARAMS), before managed code runs.
void mono_nx_gc_mode_register(void)
{
    // Registered in every build: the patched game calls it unconditionally.
    mono_add_internal_call("Terraria.Main::_NXGcPlay", (const void *)gc_play);
    size_t soft = soft_heap_limit, cap = max_heap_size, headroom = (size_t)NX_GC_PLAY_HEADROOM_MB << 20;
    if (soft == (size_t)-1 || cap == (size_t)-1 || cap < headroom || cap - headroom <= soft) {
        io_debugf("NX_GC_MODE off: needs max-heap-size and a soft-heap-limit more than %d MB below it",
            NX_GC_PLAY_HEADROOM_MB);
        return;
    }
    safe_limit = soft;
    play_limit = cap - headroom;
    io_debugf("NX_GC_MODE ready: soft_heap_limit %zu MB in play, %zu MB on menus, loading and saving (cap %zu MB)",
        play_limit >> 20, safe_limit >> 20, cap >> 20);
}
