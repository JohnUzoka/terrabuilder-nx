#ifndef MONO_NX_GC_TRACE_H
#define MONO_NX_GC_TRACE_H

#include <stdbool.h>
#include <stdint.h>

// Called on the launcher thread before initializing Mono and before worker shutdown.
bool mono_nx_gc_trace_init(void);
void mono_nx_gc_trace_disable(void);

// Single consumer: the native GC stats worker, never a Mono/GC callback.
void mono_nx_gc_trace_drain(void);

// Called with the frame stats mutex held, using the swap-to-swap ARM tick interval.
void mono_nx_gc_trace_slow_frame(uint64_t begin_tick, uint64_t end_tick);

#endif
