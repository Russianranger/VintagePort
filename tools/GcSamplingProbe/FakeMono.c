// Host substitute for the two profiler exports in the bundled Mono API v3.
// Deliberately define the ABI here independently of the consumer.
#include <assert.h>
#include <stdint.h>

typedef struct _MonoProfiler MonoProfiler;
typedef struct _MonoProfilerDesc { int initialized; } *MonoProfilerHandle;
typedef void (*MonoProfilerGCEvent2Callback)(MonoProfiler *, int, uint32_t, int32_t);

static struct _MonoProfilerDesc handle;
static MonoProfilerGCEvent2Callback callback;

MonoProfilerHandle mono_profiler_create(MonoProfiler *prof) {
    assert(!prof && !handle.initialized);
    handle.initialized = 1;
    return &handle;
}

void mono_profiler_set_gc_event_callback(MonoProfilerHandle profiler, MonoProfilerGCEvent2Callback cb) {
    assert(profiler == &handle && handle.initialized && !callback && cb);
    callback = cb;
}

int emit(int event) {
    if (callback) callback(0, event, 1, 0);
    return callback != 0;
}
