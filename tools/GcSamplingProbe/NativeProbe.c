#define _GNU_SOURCE
#include <assert.h>
#include <string.h>
#include "../../app/src/main/cpp/vp_gc_pause.h"

static void check(int64_t now, int64_t interval, long long count, long long total,
                  long long peak, long long end) {
    VpGcSample sample = vp_gc_sample(now, interval);
    assert(sample.count == count && sample.total_us == total);
    assert(sample.max_us == peak && sample.max_end_ms == end);
}

static void pair(uint64_t begin, uint64_t end) {
    vp_gc_stamp(7, begin);
    vp_gc_stamp(8, end);
}

int main(int argc, char **argv) {
    assert(argc == 3);
    const int already = !strcmp(argv[1], "loaded");
    if (!strcmp(argv[1], "missing")) {
        vp_gc_install("/nonexistent");
        assert(dlerror() == NULL);
        check(1000, 1000, -1, -1, -1, -1);
        return 0;
    }

    char path[PATH_MAX];
    snprintf(path, sizeof(path), "%s/shared/Microsoft.NETCore.App/10.0.0/libcoreclr.so", argv[2]);
    if (already) assert(dlopen(path, RTLD_LOCAL | RTLD_NOW));
    vp_gc_install(argv[2]);
    vp_gc_install(argv[2]);
    assert(dlerror() == NULL);
    if (!strcmp(argv[1], "unsupported")) {
        assert(!dlopen(path, RTLD_NOLOAD | RTLD_NOW));
        check(1000, 1000, -1, -1, -1, -1);
        return 0;
    }
    void *runtime = dlopen(path, RTLD_NOLOAD | RTLD_NOW);
    assert(runtime);
    int (*emit)(int) = dlsym(runtime, "emit");
    assert(emit);
    if (already) {
        assert(!emit(7)); // No registration into a running VM.
        return 0;
    }

    assert(emit(6) && emit(10) && emit(0) && emit(5) && emit(9) && emit(11));
    check(100, 100, -1, -1, -1, -1);
    pair(100000001, 103010901);
    pair(110000000, 111000000);
    pair(118000000, 122000000);
    check(120, 20, 2, 4010, 3010, 103);
    check(130, 10, 1, 4000, 4000, 122);
    check(140, 10, 0, 0, 0, 0);

    // Bad clock, unmatched stop and duplicate start all invalidate a sample.
    pair(150000000, 0);
    check(160, 20, -1, -1, -1, -1);
    vp_gc_stamp(8, 165000000);
    check(170, 10, -1, -1, -1, -1);
    vp_gc_stamp(7, 171000000);
    pair(173000000, 174000000);
    check(180, 10, -1, -1, -1, -1);
    pair(181000000, 182000000);
    check(190, 0, -1, -1, -1, -1); // Resume resets the baseline.
    check(200, 10, 0, 0, 0, 0);

    // Exercise index wrap, a full ring and recovery without partial totals.
    atomic_store(&vp_gc.write, UINT_MAX - 10u);
    atomic_store(&vp_gc.read, UINT_MAX - 10u);
    for (unsigned i = 0; i <= VP_GC_CAPACITY; ++i)
        pair(200000001 + i * 2000u, 200001001 + i * 2000u);
    check(220, 20, -1, -1, -1, -1);
    pair(221000000, 223000000);
    check(230, 10, 1, 2000, 2000, 223);

    // Exercise the actual registered function pointer, including its clock.
    assert(emit(7));
    struct timespec wait = {0, 1000000};
    nanosleep(&wait, NULL);
    assert(emit(8));
    struct timespec now;
    assert(!clock_gettime(CLOCK_MONOTONIC, &now));
    int64_t ms = (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000 + 1;
    VpGcSample live = vp_gc_sample(ms, ms);
    assert(live.count == 1 && live.total_us >= 1000 && live.max_us == live.total_us);
    puts("PASS  Native GC callback, startup guards, stop pairs, window boundaries, overflow and resume.");
}
