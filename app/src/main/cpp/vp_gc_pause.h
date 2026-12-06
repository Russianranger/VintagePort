#ifndef VP_GC_PAUSE_H
#define VP_GC_PAUSE_H

#include <dlfcn.h>
#include <limits.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <time.h>

// Mono profiler API v3, from the bundled 10.0.0 profiler-types.h and
// profiler-events.h. Time only the interval in which managed threads are
// stopped. Concurrent collection work and suspend/resume time are excluded.
enum { VP_GC_POST_STOP_WORLD = 7, VP_GC_PRE_START_WORLD = 8 };
typedef struct _MonoProfiler VpMonoProfiler;
typedef struct _MonoProfilerDesc *VpMonoHandle;
typedef void (*VpGcEvent)(VpMonoProfiler *, int, uint32_t, int32_t);

typedef struct { uint64_t end_ns, elapsed_ns; } VpGcStop;
typedef struct { long long count, total_us, max_us, max_end_ms; } VpGcSample;

// One producer under Mono's GC/suspend locks, one Android sampler. A fixed
// ring lets the sampler calculate peak and total from the same time window.
// The callback must never allocate, wait, log or re-enter managed code.
enum { VP_GC_CAPACITY = 2048 };
_Static_assert(ATOMIC_INT_LOCK_FREE == 2, "GC events require lock-free indices");
static struct {
    VpGcStop stops[VP_GC_CAPACITY];
    uint64_t start_ns;
    atomic_uint write, read, missed;
    int observed;
} vp_gc;

static void vp_gc_stamp(int event, uint64_t now) {
    if (event == VP_GC_POST_STOP_WORLD) {
        if (vp_gc.start_ns || !now) atomic_store(&vp_gc.missed, 1);
        vp_gc.start_ns = now;
        return;
    }
    uint64_t start = vp_gc.start_ns;
    vp_gc.start_ns = 0;
    unsigned i = atomic_load_explicit(&vp_gc.write, memory_order_relaxed);
    if (!start || now <= start ||
        i - atomic_load_explicit(&vp_gc.read, memory_order_acquire) >= VP_GC_CAPACITY) {
        atomic_store(&vp_gc.missed, 1);
        return;
    }
    vp_gc.stops[i % VP_GC_CAPACITY] = (VpGcStop){now, now - start};
    atomic_store_explicit(&vp_gc.write, i + 1, memory_order_release);
}

static void vp_gc_event(VpMonoProfiler *prof, int event, uint32_t generation, int32_t serial) {
    (void)prof; (void)generation; (void)serial;
    if (event != VP_GC_POST_STOP_WORLD && event != VP_GC_PRE_START_WORLD) return;
    struct timespec t;
    vp_gc_stamp(event, clock_gettime(CLOCK_MONOTONIC, &t) == 0
        ? (uint64_t)t.tv_sec * 1000000000u + t.tv_nsec : 0);
}

// Assign each complete stop to the interval in which it ended. A fresh
// foreground baseline discards background stops. Never report a partial
// window or an unverified callback as a measured zero.
static VpGcSample vp_gc_sample(int64_t uptime_ms, int64_t interval_ms) {
    unsigned pos = atomic_load_explicit(&vp_gc.read, memory_order_relaxed);
    unsigned end = atomic_load_explicit(&vp_gc.write, memory_order_acquire);
    uint64_t cutoff = (uint64_t)uptime_ms * 1000000u;
    uint64_t start = (uint64_t)(uptime_ms - interval_ms) * 1000000u;
    uint64_t total = 0, peak = 0, peak_end = 0;
    unsigned count = 0;
    while (pos != end) {
        VpGcStop stop = vp_gc.stops[pos % VP_GC_CAPACITY];
        if (stop.end_ns > cutoff) break;
        ++pos;
        vp_gc.observed = 1;
        if (stop.end_ns <= start) continue;
        ++count;
        total += stop.elapsed_ns;
        if (stop.elapsed_ns > peak) {
            peak = stop.elapsed_ns;
            peak_end = stop.end_ns;
        }
    }
    atomic_store_explicit(&vp_gc.read, pos, memory_order_release);
    if (atomic_exchange(&vp_gc.missed, 0) || !vp_gc.observed || interval_ms <= 0)
        return (VpGcSample){-1, -1, -1, -1};
    return (VpGcSample){count, total / 1000, peak / 1000, peak_end / 1000000};
}

// mono_profiler_create must run before any managed entry. Resolve only the
// same app-private runtime hostfxr will open. The attached module and native
// callback state live until the game process exits, including Mono shutdown.
static void vp_gc_install(const char *root) {
    static atomic_flag attempted = ATOMIC_FLAG_INIT;
    if (atomic_flag_test_and_set(&attempted)) return;
    char path[PATH_MAX];
    int n = snprintf(path, sizeof(path), "%s/shared/Microsoft.NETCore.App/10.0.0/libcoreclr.so", root);
    if (n < 0 || n >= (int)sizeof(path)) return;
    void *runtime = dlopen(path, RTLD_NOW | RTLD_NOLOAD);
    if (runtime) {
        dlclose(runtime); // Already loaded. Do not register after startup.
        return;
    }
    (void)dlerror(); // Consume the expected NOLOAD miss before hostfxr starts.
    runtime = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!runtime) {
        (void)dlerror();
        return;
    }
    VpMonoHandle (*create)(VpMonoProfiler *) = dlsym(runtime, "mono_profiler_create");
    void (*subscribe)(VpMonoHandle, VpGcEvent) = dlsym(runtime, "mono_profiler_set_gc_event_callback");
    if (!create || !subscribe) {
        (void)dlerror();
        dlclose(runtime);
        return;
    }
    VpMonoHandle handle = create(NULL);
    if (handle) subscribe(handle, vp_gc_event);
}
#endif
