// SGen hooks for the launcher archive built from 1951b2f6811085f8d7fa5977feb67feb4954c0ab.
// The wrapped allocation call sites, GC driver and governor are in separate archive objects.
#include "gc_trace.h"

#include <inttypes.h>
#include <stdatomic.h>
#include <stdio.h>
#include <string.h>
#include <sys/stat.h>
#include <switch.h>
#include <io_util.h>
#include <mono/metadata/object.h>
#include <mono/metadata/class.h>
#include <mono/metadata/mono-gc.h>

#define TRACE_MARKER "sdmc:/mono/gc_trace.txt"
// With the GC trace on, also take a heap census after serial major collections (diagnostic; each
// walk lengthens that pause by its own duration).
#define CENSUS_MARKER "sdmc:/mono/heap_census.txt"
#define MIN_STW_100NS 500000
#define SGEN_ALLOC_ALIGN 8u

enum { QUEUE_CAPACITY = 32, MAX_PHASES = 2, REASON_CAPACITY = 40 };
enum { CENSUS_SLOTS = 8192, CENSUS_TOP = 40, CENSUS_BIG = 12, CENSUS_MAX = 8, CENSUS_SPACING_S = 45 };
_Static_assert(ATOMIC_INT_LOCK_FREE == 2 && ATOMIC_BOOL_LOCK_FREE == 2,
    "GC trace producers cannot take locks");

extern MonoObject *__real_sgen_alloc_obj_pinned(MonoVTable *vtable, size_t size);
extern void *__real_sgen_los_alloc_large_inner(MonoVTable *vtable, size_t size);
extern void __real_sgen_client_stop_world(int generation, int32_t serial);
extern void __real_sgen_client_restart_world(int generation, int32_t serial, int64_t *stw_time);
extern void __real_sgen_memgov_major_collection_start(int32_t concurrent, const char *reason);
extern void __real_sgen_memgov_major_collection_end(int32_t forced, int32_t concurrent,
    const char *reason, int32_t overflow);
extern const char *sgen_client_vtable_get_namespace(MonoVTable *vtable);
extern const char *sgen_client_vtable_get_name(MonoVTable *vtable);

typedef enum { ALLOC_NONE, ALLOC_PINNED, ALLOC_LOS } AllocKind;
typedef enum { PHASE_SERIAL, PHASE_CONCURRENT_START, PHASE_CONCURRENT_FINISH } PhaseKind;

typedef struct {
    MonoVTable *vtable;
    size_t size;
    AllocKind kind;
} Allocation;

typedef struct {
    PhaseKind kind;
    int forced, overflow; // -1 when the governor did not supply the field
    char reason[REASON_CAPACITY];
    char origin_reason[REASON_CAPACITY];
} Phase;

typedef struct {
    uint64_t begin_tick, end_tick;
} Interval;

typedef struct {
    Interval ticks;
    int64_t stw_100ns;
    int stop_generation, restart_generation, serial_hint;
    unsigned phase_count;
    Phase phases[MAX_PHASES];
    AllocKind alloc_kind;
    size_t alloc_size;
    uintptr_t alloc_vtable;
    char alloc_namespace[64], alloc_class[96];
} Pause;

// One producer per queue (SGen's GC lock or the frame stats mutex serializes
// calls, even if successive records come from different threads). Publication
// is via release/acquire; no locks, retries or IO are needed on either producer.
typedef struct {
    atomic_uint write, read, dropped;
} Queue;

static Queue pause_queue, frame_queue;
static Pause pauses[QUEUE_CAPACITY];
static Interval frames[QUEUE_CAPACITY];
static atomic_bool enabled;
static uint64_t min_frame_ticks;
static _Thread_local Allocation allocation;
// Accessed only within the SGen GC lock, including across concurrent pauses.
static Pause active_pause;
static bool pause_open;
static char concurrent_reason[REASON_CAPACITY];

// Heap census: per-class totals of the live heap, taken with the world stopped after a serial major
// collection (mono_gc_walk_heap's documented PRE_START_WORLD point) into static tables, so the walk
// itself never allocates or locks. Names are copied before the world restarts; the drain prints.
typedef struct { MonoClass *klass; uint64_t bytes; uint32_t count; } CensusSlot;
typedef struct { uint64_t bytes; uint32_t count; char ns[64], name[96]; } CensusLine;
typedef struct { MonoClass *klass; uint64_t bytes; } CensusObject;
static bool census_enabled;
static bool census_due;           // SGen GC lock
static unsigned census_taken;      // SGen GC lock
static uint64_t census_last_tick;  // SGen GC lock
static CensusSlot census_slots[CENSUS_SLOTS];
static CensusObject census_objects[CENSUS_BIG];
static uint64_t census_bytes, census_count, census_overflow_bytes;
static uint32_t census_classes;
// Referrers: a second walk, when the first found these classes, counts which classes hold references
// to their instances (direct referrers only).
enum { CENSUS_TARGETS = 2, CENSUS_REFERRERS = 12, REFERRER_SLOTS = 512 };
static const char *const census_target_names[CENSUS_TARGETS] = { "RuntimeMethodBody", "RuntimeMethodInfo" };
static MonoClass *census_targets[CENSUS_TARGETS];
static struct { MonoClass *klass; uint32_t count; } census_referrer_slots[CENSUS_TARGETS][REFERRER_SLOTS];
static struct {
    uint64_t tick, bytes, objects, walk_ticks, overflow_bytes;
    uint32_t classes;
    unsigned lines, bigs;
    CensusLine top[CENSUS_TOP];
    CensusLine big[CENSUS_BIG];
    unsigned referrers[CENSUS_TARGETS];
    CensusLine referrer[CENSUS_TARGETS][CENSUS_REFERRERS];
} census;
static atomic_bool census_ready;

static bool queue_reserve(Queue *queue, unsigned *write)
{
    *write = atomic_load_explicit(&queue->write, memory_order_relaxed);
    if (*write - atomic_load_explicit(&queue->read, memory_order_acquire) < QUEUE_CAPACITY)
        return true;
    unsigned dropped = atomic_load_explicit(&queue->dropped, memory_order_relaxed);
    atomic_store_explicit(&queue->dropped, dropped + 1, memory_order_relaxed);
    return false;
}

static void queue_publish(Queue *queue, unsigned write)
{
    atomic_store_explicit(&queue->write, write + 1, memory_order_release);
}

static bool trace_enabled(void)
{
    return atomic_load_explicit(&enabled, memory_order_acquire);
}

// Bounded snapshot. No pointers into unloadable Mono metadata survive here.
static void copy_field(char *dest, size_t capacity, const char *source)
{
    size_t i = 0;
    if (source) {
        for (; i + 1 < capacity; ++i) {
            unsigned char c = (unsigned char)source[i];
            if (!c)
                break;
            dest[i] = (c < ' ' || c == 127 || c == '"' || c == '\\') ? '?' : (char)c;
        }
    }
    dest[i] = '\0';
}

bool mono_nx_gc_trace_init(void)
{
    struct stat marker;
    if (stat(TRACE_MARKER, &marker) != 0 || !S_ISREG(marker.st_mode))
        return false;
    uint64_t tick_hz = armGetSystemTickFreq();
    min_frame_ticks = (tick_hz + 19) / 20; // ceil(50 ms in hardware ticks)
    io_debugf("NX_GC_TRACE enabled marker=%s tick_hz=%" PRIu64 " min_ms=50 queue_slots=%u",
        TRACE_MARKER, tick_hz, (unsigned)QUEUE_CAPACITY);
    atomic_store_explicit(&enabled, true, memory_order_release);
    if (stat(CENSUS_MARKER, &marker) == 0 && S_ISREG(marker.st_mode)) {
        census_enabled = true;
        io_debugf("NX_HEAP_CENSUS enabled marker=%s: after serial majors, at most %u, %u s apart",
            CENSUS_MARKER, (unsigned)CENSUS_MAX, (unsigned)CENSUS_SPACING_S);
    }
    return true;
}

static int census_object(MonoObject *obj, MonoClass *klass, uintptr_t size, uintptr_t num,
    MonoObject **refs, uintptr_t *offsets, void *data)
{
    (void)obj; (void)num; (void)refs; (void)offsets; (void)data;
    if (!size) // a later call for the same object (references are reported in chunks)
        return 0;
    census_bytes += size;
    census_count++;
    uintptr_t hash = ((uintptr_t)klass >> 4) * 2654435761u;
    CensusSlot *slot = NULL;
    for (unsigned probe = 0; probe < CENSUS_SLOTS && !slot; ++probe) {
        CensusSlot *s = &census_slots[(hash + probe) & (CENSUS_SLOTS - 1)];
        if (s->klass == klass || !s->klass)
            slot = s;
    }
    if (!slot) {
        census_overflow_bytes += size;
    } else {
        if (!slot->klass) {
            slot->klass = klass;
            census_classes++;
        }
        slot->bytes += size;
        slot->count++;
    }
    if (size > census_objects[CENSUS_BIG - 1].bytes) {
        unsigned i = CENSUS_BIG - 1;
        for (; i > 0 && census_objects[i - 1].bytes < size; --i)
            census_objects[i] = census_objects[i - 1];
        census_objects[i] = (CensusObject){ klass, size };
    }
    return 0;
}

static void census_name(CensusLine *line, MonoClass *klass)
{
    copy_field(line->ns, sizeof line->ns, klass ? mono_class_get_namespace(klass) : NULL);
    copy_field(line->name, sizeof line->name, klass ? mono_class_get_name(klass) : NULL);
}

// Second walk: direct referrers of the target classes' instances.
static int census_referrer(MonoObject *obj, MonoClass *klass, uintptr_t size, uintptr_t num,
    MonoObject **refs, uintptr_t *offsets, void *data)
{
    (void)obj; (void)size; (void)offsets; (void)data;
    for (uintptr_t r = 0; r < num; ++r) {
        if (!refs[r])
            continue;
        MonoClass *target = mono_object_get_class(refs[r]);
        for (unsigned t = 0; t < CENSUS_TARGETS; ++t) {
            if (!census_targets[t] || target != census_targets[t])
                continue;
            uintptr_t hash = ((uintptr_t)klass >> 4) * 2654435761u;
            for (unsigned probe = 0; probe < REFERRER_SLOTS; ++probe) {
                typeof(census_referrer_slots[0][0]) *s = &census_referrer_slots[t][(hash + probe) & (REFERRER_SLOTS - 1)];
                if (!s->klass || s->klass == klass) {
                    s->klass = klass;
                    s->count++;
                    break;
                }
            }
        }
    }
    return 0;
}

// World stopped, after the class census found the target classes.
static void take_referrers(void)
{
    bool any = false;
    for (unsigned t = 0; t < CENSUS_TARGETS; ++t) {
        census.referrers[t] = 0;
        any |= census_targets[t] != NULL;
    }
    if (!any)
        return;
    memset(census_referrer_slots, 0, sizeof census_referrer_slots);
    mono_gc_walk_heap(0, census_referrer, NULL);
    for (unsigned t = 0; t < CENSUS_TARGETS; ++t) {
        for (unsigned n = 0; n < CENSUS_REFERRERS; ++n) {
            unsigned best = REFERRER_SLOTS;
            for (unsigned i = 0; i < REFERRER_SLOTS; ++i)
                if (census_referrer_slots[t][i].klass && (best == REFERRER_SLOTS
                    || census_referrer_slots[t][i].count > census_referrer_slots[t][best].count))
                    best = i;
            if (best == REFERRER_SLOTS)
                break;
            CensusLine *line = &census.referrer[t][census.referrers[t]++];
            line->bytes = 0;
            line->count = census_referrer_slots[t][best].count;
            census_name(line, census_referrer_slots[t][best].klass);
            census_referrer_slots[t][best].klass = NULL;
        }
    }
}

// World stopped, GC lock held (entry of sgen_client_restart_world).
static void take_census(void)
{
    memset(census_slots, 0, sizeof census_slots);
    memset(census_objects, 0, sizeof census_objects);
    census_bytes = census_count = census_overflow_bytes = 0;
    census_classes = 0;
    uint64_t begin = armGetSystemTick();
    mono_gc_walk_heap(0, census_object, NULL);
    census.walk_ticks = armGetSystemTick() - begin;
    census.tick = begin;
    census.bytes = census_bytes;
    census.objects = census_count;
    census.overflow_bytes = census_overflow_bytes;
    census.classes = census_classes;
    census.lines = 0;
    for (unsigned t = 0; t < CENSUS_TARGETS; ++t) {
        census_targets[t] = NULL;
        for (unsigned i = 0; i < CENSUS_SLOTS && !census_targets[t]; ++i) {
            MonoClass *k = census_slots[i].klass;
            const char *ns = k ? mono_class_get_namespace(k) : NULL, *name = k ? mono_class_get_name(k) : NULL;
            if (ns && name && !strcmp(ns, "System.Reflection") && !strcmp(name, census_target_names[t]))
                census_targets[t] = k;
        }
    }
    // Largest classes first: repeated selection over the slot table (CENSUS_TOP passes).
    for (unsigned n = 0; n < CENSUS_TOP; ++n) {
        CensusSlot *best = NULL;
        for (unsigned i = 0; i < CENSUS_SLOTS; ++i)
            if (census_slots[i].klass && (!best || census_slots[i].bytes > best->bytes))
                best = &census_slots[i];
        if (!best)
            break;
        CensusLine *line = &census.top[census.lines++];
        line->bytes = best->bytes;
        line->count = best->count;
        census_name(line, best->klass);
        best->klass = NULL; // taken
    }
    census.bigs = 0;
    for (unsigned i = 0; i < CENSUS_BIG && census_objects[i].bytes; ++i) {
        CensusLine *line = &census.big[census.bigs++];
        line->bytes = census_objects[i].bytes;
        line->count = 1;
        census_name(line, census_objects[i].klass);
    }
    take_referrers();
    atomic_store_explicit(&census_ready, true, memory_order_release);
}

void mono_nx_gc_trace_disable(void)
{
    atomic_store_explicit(&enabled, false, memory_order_release);
}

MonoObject *__wrap_sgen_alloc_obj_pinned(MonoVTable *vtable, size_t size)
{
    if (!trace_enabled() || size > SIZE_MAX - (SGEN_ALLOC_ALIGN - 1))
        return __real_sgen_alloc_obj_pinned(vtable, size);
    Allocation saved = allocation;
    allocation = (Allocation){ vtable, (size + SGEN_ALLOC_ALIGN - 1) & ~(size_t)(SGEN_ALLOC_ALIGN - 1), ALLOC_PINNED };
    MonoObject *obj = __real_sgen_alloc_obj_pinned(vtable, size);
    allocation = saved;
    return obj;
}

void *__wrap_sgen_los_alloc_large_inner(MonoVTable *vtable, size_t size)
{
    if (!trace_enabled())
        return __real_sgen_los_alloc_large_inner(vtable, size);
    Allocation saved = allocation;
    // Pinned allocations that take the LOS path are reported as LOS, not twice.
    // The pinned sgen-alloc.c passes an already aligned object size here.
    allocation = (Allocation){ vtable, size, ALLOC_LOS };
    void *obj = __real_sgen_los_alloc_large_inner(vtable, size);
    allocation = saved;
    return obj;
}

void __wrap_sgen_client_stop_world(int generation, int32_t serial)
{
    if (trace_enabled()) {
        active_pause.stop_generation = generation;
        active_pause.serial_hint = serial != 0;
        active_pause.phase_count = 0;
        active_pause.alloc_kind = allocation.kind;
        active_pause.alloc_size = allocation.size;
        active_pause.alloc_vtable = (uintptr_t)allocation.vtable;
        // While the allocating thread is using this live vtable, the pinned
        // runtime's SGen accessors read the class's existing name fields: no
        // loader lookup, allocation, or lock. Read before real stop/collection.
        copy_field(active_pause.alloc_namespace, sizeof active_pause.alloc_namespace,
            allocation.vtable ? sgen_client_vtable_get_namespace(allocation.vtable) : NULL);
        copy_field(active_pause.alloc_class, sizeof active_pause.alloc_class,
            allocation.vtable ? sgen_client_vtable_get_name(allocation.vtable) : NULL);
        pause_open = true;
        active_pause.ticks.begin_tick = armGetSystemTick();
    }
    __real_sgen_client_stop_world(generation, serial);
}

static Phase *new_phase(PhaseKind kind, const char *reason)
{
    if (!pause_open || active_pause.phase_count == MAX_PHASES)
        return NULL;
    Phase *phase = &active_pause.phases[active_pause.phase_count++];
    phase->kind = kind;
    phase->forced = phase->overflow = -1;
    phase->origin_reason[0] = '\0';
    copy_field(phase->reason, sizeof phase->reason, reason);
    return phase;
}

void __wrap_sgen_memgov_major_collection_start(int32_t concurrent, const char *reason)
{
    if (pause_open) {
        new_phase(concurrent ? PHASE_CONCURRENT_START : PHASE_SERIAL, reason);
        if (concurrent)
            copy_field(concurrent_reason, sizeof concurrent_reason, reason);
    }
    __real_sgen_memgov_major_collection_start(concurrent, reason);
}

void __wrap_sgen_memgov_major_collection_end(int32_t forced, int32_t concurrent,
    const char *reason, int32_t overflow)
{
    if (pause_open) {
        Phase *phase = active_pause.phase_count ? &active_pause.phases[active_pause.phase_count - 1] : NULL;
        if (concurrent) {
            // Finish may be in another pause, on another allocating thread.
            // The same pause may then start and finish a second, serial major.
            phase = new_phase(PHASE_CONCURRENT_FINISH, reason);
            if (phase)
                copy_field(phase->origin_reason, sizeof phase->origin_reason, concurrent_reason);
            concurrent_reason[0] = '\0';
        } else if (!phase || phase->kind != PHASE_SERIAL || phase->forced != -1) {
            phase = new_phase(PHASE_SERIAL, reason);
        } else {
            copy_field(phase->reason, sizeof phase->reason, reason);
        }
        if (phase) {
            phase->forced = forced != 0;
            phase->overflow = overflow != 0;
        }
    }
    if (census_enabled && !concurrent && census_taken < CENSUS_MAX
        && !atomic_load_explicit(&census_ready, memory_order_acquire)) {
        uint64_t now = armGetSystemTick();
        if (!census_taken || now - census_last_tick >= CENSUS_SPACING_S * armGetSystemTickFreq()) {
            census_due = true;
            census_taken++;
            census_last_tick = now;
        }
    }
    __real_sgen_memgov_major_collection_end(forced, concurrent, reason, overflow);
}

void __wrap_sgen_client_restart_world(int generation, int32_t serial, int64_t *stw_time)
{
    if (census_due) {
        census_due = false;
        take_census();
    }
    __real_sgen_client_restart_world(generation, serial, stw_time);
    if (!pause_open)
        return;
    pause_open = false;
    // The governor, not either generation arg, proves a major took place:
    // minor overflow can become major and concurrent start can end as minor.
    // Threshold on SGen's handshake-to-resume time; the raw outer ticks also
    // bracket its pre/post bookkeeping and are for frame correlation.
    if (!active_pause.phase_count || *stw_time < MIN_STW_100NS || !trace_enabled())
        return;
    active_pause.ticks.end_tick = armGetSystemTick();
    active_pause.restart_generation = generation;
    active_pause.stw_100ns = *stw_time;
    unsigned write;
    if (queue_reserve(&pause_queue, &write)) {
        pauses[write % QUEUE_CAPACITY] = active_pause;
        queue_publish(&pause_queue, write);
    }
}

void mono_nx_gc_trace_slow_frame(uint64_t begin_tick, uint64_t end_tick)
{
    if (!trace_enabled() || end_tick <= begin_tick || end_tick - begin_tick < min_frame_ticks)
        return;
    unsigned write;
    if (queue_reserve(&frame_queue, &write)) {
        frames[write % QUEUE_CAPACITY] = (Interval){ begin_tick, end_tick };
        queue_publish(&frame_queue, write);
    }
}

static const char *field(const char *value)
{
    return *value ? value : "-";
}

static void describe_phase(char *text, size_t capacity, const Phase *phase)
{
    static const char *const names[] = { "serial", "concurrent_start", "concurrent_finish" };
    snprintf(text, capacity, "%s(reason=\"%s\",forced=%d,overflow=%d,origin=\"%s\")",
        names[phase->kind], field(phase->reason), phase->forced, phase->overflow, field(phase->origin_reason));
}

void mono_nx_gc_trace_drain(void)
{
    unsigned read = atomic_load_explicit(&pause_queue.read, memory_order_relaxed);
    unsigned write = atomic_load_explicit(&pause_queue.write, memory_order_acquire);
    while (read != write) {
        const Pause *pause = &pauses[read % QUEUE_CAPACITY];
        char phase1[2 * REASON_CAPACITY + 64], phase2[sizeof phase1] = "-";
        static const char *const kinds[] = { "none", "pinned", "los" };
        describe_phase(phase1, sizeof phase1, &pause->phases[0]);
        if (pause->phase_count == MAX_PHASES)
            describe_phase(phase2, sizeof phase2, &pause->phases[1]);
        io_debugf("NX_GC_TRACE pause begin_tick=%" PRIu64 " end_tick=%" PRIu64 " stw_100ns=%" PRId64
            " stop_gen=%d restart_gen=%d serial_hint=%d alloc=%s size=%zu vtable=0x%" PRIxPTR
            " phase1=%s phase2=%s",
            pause->ticks.begin_tick, pause->ticks.end_tick, pause->stw_100ns,
            pause->stop_generation, pause->restart_generation, pause->serial_hint,
            kinds[pause->alloc_kind], pause->alloc_size, pause->alloc_vtable, phase1, phase2);
        // io_debugf has a 512-byte line buffer. Keep bounded type text on a
        // companion line (same begin tick) so a split pause cannot truncate it.
        if (pause->alloc_kind != ALLOC_NONE)
            io_debugf("NX_GC_TRACE alloc_type begin_tick=%" PRIu64 " namespace=\"%s\" class=\"%s\"",
                pause->ticks.begin_tick, field(pause->alloc_namespace), field(pause->alloc_class));
        atomic_store_explicit(&pause_queue.read, ++read, memory_order_release);
    }

    read = atomic_load_explicit(&frame_queue.read, memory_order_relaxed);
    write = atomic_load_explicit(&frame_queue.write, memory_order_acquire);
    while (read != write) {
        const Interval *frame = &frames[read % QUEUE_CAPACITY];
        io_debugf("NX_GC_TRACE slow_frame begin_tick=%" PRIu64 " end_tick=%" PRIu64,
            frame->begin_tick, frame->end_tick);
        atomic_store_explicit(&frame_queue.read, ++read, memory_order_release);
    }

    if (atomic_load_explicit(&census_ready, memory_order_acquire)) {
        double tick_ms = 1000.0 / (double)armGetSystemTickFreq();
        io_debugf("NX_HEAP_CENSUS tick=%" PRIu64 " total_mb=%.1f objects=%" PRIu64 " classes=%u walk_ms=%.0f"
            " unhashed_mb=%.1f", census.tick, census.bytes / 1048576.0, census.objects, census.classes,
            census.walk_ticks * tick_ms, census.overflow_bytes / 1048576.0);
        for (unsigned i = 0; i < census.lines; ++i)
            io_debugf("NX_HEAP_CENSUS class mb=%.2f count=%u type=\"%s.%s\"", census.top[i].bytes / 1048576.0,
                census.top[i].count, field(census.top[i].ns), field(census.top[i].name));
        for (unsigned i = 0; i < census.bigs; ++i)
            io_debugf("NX_HEAP_CENSUS object mb=%.2f type=\"%s.%s\"", census.big[i].bytes / 1048576.0,
                field(census.big[i].ns), field(census.big[i].name));
        for (unsigned t = 0; t < CENSUS_TARGETS; ++t)
            for (unsigned i = 0; i < census.referrers[t]; ++i)
                io_debugf("NX_HEAP_CENSUS referrer target=%s count=%u type=\"%s.%s\"", census_target_names[t],
                    census.referrer[t][i].count, field(census.referrer[t][i].ns), field(census.referrer[t][i].name));
        atomic_store_explicit(&census_ready, false, memory_order_release);
    }

    static unsigned reported_pauses, reported_frames;
    unsigned dropped_pauses = atomic_load_explicit(&pause_queue.dropped, memory_order_relaxed);
    unsigned dropped_frames = atomic_load_explicit(&frame_queue.dropped, memory_order_relaxed);
    if (dropped_pauses != reported_pauses || dropped_frames != reported_frames) {
        io_debugf("NX_GC_TRACE dropped pauses=%u slow_frames=%u (cumulative)", dropped_pauses, dropped_frames);
        reported_pauses = dropped_pauses;
        reported_frames = dropped_frames;
    }
}
