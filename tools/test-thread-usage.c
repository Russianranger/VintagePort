#define _POSIX_C_SOURCE 200809L
#include "../app/src/main/cpp/vp_thread_usage.h"
#include <assert.h>

int main(void) {
    VpThread t;
    char line[] = "41 (dnb main thread) S 4 5 6 7 8 9 10 11 12 13 401 123 16 17 -8 19 20 21 34001 23";
    assert(vp_thread_parse(line, 41, &t));
    assert(t.start == 34001 && t.ticks == 524 && !strcmp(t.label, "game"));
    char odd[] = "10 (a ) secret (x)) R 4 5 6 7 8 9 10 11 12 13 0 1 2 3 4 5 6 7 8";
    assert(vp_thread_parse(odd, 10, &t));
    assert(t.ticks == 1 && t.start == 8 && !strcmp(t.label, "other"));
    char invalid[] = "41 (dnb main thread) S 4 5 6";
    assert(!vp_thread_parse(invalid, 41, &t));
    char truncated[] = "3 (x) ";
    assert(!vp_thread_parse(truncated, 3, &t));
    char malformed[] = "9 (x) R 4 5 6 7 8 9 10 11 12 13 -100 1 2 3 4 5 6 7 8";
    assert(!vp_thread_parse(malformed, 9, &t));

    VpThreadSnapshot a = {.count=10}, b = {.count=11};
    for (int i=0; i<10; ++i) {
        a.threads[i] = (VpThread){i + 1, 202, 30, "other"};
        b.threads[9-i] = (VpThread){i + 1, 202, 30 + i, "other"};
    }
    b.threads[0].start++; // Reused TID
    b.threads[1].ticks = 3; // Counter going backwards
    b.threads[10] = (VpThread){22, 991, 1000, "other"}; // No baseline
    VpThreadDelta top[VP_THREAD_TOP];
    assert(vp_threads_rank(&a, &b, top) == 6);
    for (unsigned i=0; i<6; ++i) assert(top[i].ticks == 7 - i && top[i].thread->tid == (int)(8 - i));
    assert(vp_threads_rank(&a, &a, top) == 0);
    a.count = 0;
    assert(vp_threads_rank(&a, &b, top) == 0);
    vp_threads_read(&a);
    assert(a.count > 0 && a.threads[0].start > 0);
    vp_threads_sample(100, 0);
    vp_threads_sample(10100, 10000);
    puts("PASS thread parser, privacy, reused TIDs, top-six deltas and live /proc sampling");
}
