// Host test: cc -std=c11 -Wall -Wextra -Werror tools/test-frame-timing.c -ldl -o /tmp/vp-frames && /tmp/vp-frames
#define _GNU_SOURCE
#include <assert.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#define APIENTRY
#define EGL_EXTENSIONS 0x3055
typedef int EGLint;
typedef unsigned EGLBoolean;
typedef void *EGLDisplay, *EGLSurface;
static const char *extension;
static int queries, reads, frameIds, errors;
static int64_t complete;
static const char *eglQueryString(EGLDisplay d, EGLint token)
{
    assert(!d && token == EGL_EXTENSIONS);
    queries++;
    return extension;
}
static int _glfwStringInExtensionString(const char *name, const char *list)
{
    return !strcmp(name, list);
}
static void (*eglGetProcAddress(const char *name))(void);
static int eglGetError(void) { return ++errors; }

#include "../app/src/main/cpp/vp_frame_timestamps.h"
#include "../app/src/main/cpp/vp_frame_fence.h"

static EGLBoolean enable(EGLDisplay d, EGLSurface s, EGLint attr, EGLint value)
{
    return !d && !s && attr == VP_EGL_TIMESTAMPS_ANDROID && value == 1;
}
static EGLBoolean supports(EGLDisplay d, EGLSurface s, EGLint name)
{
    return !d && !s && (name == VP_EGL_REQUESTED_PRESENT_TIME_ANDROID ||
                        name == VP_EGL_RENDERING_COMPLETE_TIME_ANDROID);
}
static EGLBoolean nextId(EGLDisplay d, EGLSurface s, uint64_t *id)
{
    *id = ++frameIds;
    return !d && !s;
}
static EGLBoolean readTimes(EGLDisplay d, EGLSurface s, uint64_t id, EGLint n,
                            const EGLint *keys, int64_t *times)
{
    assert(!d && !s && id == (uint64_t)frameIds && n == 2);
    assert(keys[0] == VP_EGL_REQUESTED_PRESENT_TIME_ANDROID && keys[1] == VP_EGL_RENDERING_COMPLETE_TIME_ANDROID);
    reads++;
    times[0] = 1000000000;
    times[1] = complete;
    return complete != 0;
}
static void (*eglGetProcAddress(const char *name))(void)
{
    if (!strcmp(name, "eglSurfaceAttrib")) return (void (*)(void))enable;
    if (!strcmp(name, "eglGetFrameTimestampSupportedANDROID")) return (void (*)(void))supports;
    if (!strcmp(name, "eglGetNextFrameIdANDROID")) return (void (*)(void))nextId;
    if (!strcmp(name, "eglGetFrameTimestampsANDROID")) return (void (*)(void))readTimes;
    return NULL;
}

static int mockContext, mockFence, creations, deletions, polls;
static unsigned answer;
static int64_t clockValue;
static int64_t mockClock(void) { return clockValue; }
static void *current(void) { return &mockContext; }
static void *create(unsigned condition, unsigned flags)
{
    assert(condition == VP_GL_SYNC_GPU_COMMANDS_COMPLETE && !flags);
    creations++;
    return &mockFence;
}
static unsigned check(void *sync, unsigned flags, uint64_t timeout)
{
    assert(sync == &mockFence && !flags && !timeout);
    polls++;
    return answer;
}
static void destroy(void *sync)
{
    assert(sync == &mockFence);
    deletions++;
}

static void testFence(void)
{
    VpFrameStats stats = {0};
    VpFenceProbe p = { .initialized = true, .current = current, .create = create,
                       .check = check, .destroy = destroy, .context = &mockContext };
    // The first swap is a timing baseline, even if EGL takes over 8 ms.
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    vpPollFence(&p, &stats, 9000000, mockClock);
    assert(!vpRecordFrame(&stats, 1000000000, 9000000, 0));
    assert(!creations && !stats.swapOver8ms && !stats.fenceSlowSamples);
    // Only the exact native context may touch a probe.
    p.context = NULL;
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    assert(!creations);
    p.context = current();
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    assert(creations == 1 && p.sync);
    answer = VP_GL_ALREADY_SIGNALED;
    clockValue = 2000000;
    vpPollFence(&p, &stats, 9000000, mockClock);
    assert(!p.sync && stats.fenceSamples == 1 && !stats.fencePendingReturn);
    assert(stats.fenceUpperNs == 2000000 && !stats.fenceLowerNs);
    for (int i = 1; i < 12; i++) vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    assert(creations == 1 && polls == 1 && deletions == 1);
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    answer = VP_GL_TIMEOUT_EXPIRED;
    clockValue += 1000000;
    vpPollFence(&p, &stats, 9000000, mockClock); // At return.
    assert(!vpFenceBacklogged(&p)); // Still pending on return is normal.
    clockValue += 8000000;
    vpFenceBeforeSwap(&p, &stats, current(), mockClock); // At next swap.
    assert(vpFenceBacklogged(&p));
    answer = VP_GL_CONDITION_SATISFIED;
    clockValue += 3000000;
    vpPollFence(&p, &stats, 0, mockClock);
    assert(vpFenceBacklogged(&p));
    assert(stats.fenceSlowSamples == 2 && stats.fenceSlowPending == 1);
    assert(stats.fenceSamples == 2 && stats.fencePendingReturn == 1 && stats.fencePendingNext == 1);
    assert(stats.fenceLowerNs == 9000000 && stats.fenceUpperNs == 14000000);
    p.cooldown = 0;
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    answer = VP_GL_TIMEOUT_EXPIRED;
    for (int i = 0; i < 6; i++) vpPollFence(&p, &stats, 0, mockClock);
    assert(!p.sync && stats.fenceExpired == 1 && stats.fenceSamples == 2);
    p.cooldown = 0;
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    answer = 0x911D; // GL_WAIT_FAILED disables the probe for this surface.
    vpPollFence(&p, &stats, 0, mockClock);
    assert(!vpFenceBacklogged(&p));
    assert(!p.create && !p.sync && stats.fenceErrors == 1 && deletions == creations);
    p.create = create;
    p.cooldown = 0;
    vpFenceBeforeSwap(&p, &stats, current(), mockClock);
    vpResetFence(&p);
    assert(!p.sync && !p.initialized && deletions == creations);
}

// Deterministic equivalents of the renderer clock and sleep cutoff. Times are
// synthetic. This checks the deadline policy, not device FPS or presentation.
typedef struct {
    VpFramePacer pacer;
    int64_t end, now, jitter, minInterval, maxInterval;
    unsigned before, after, hitches;
} Trace;

static int64_t waitTime(int64_t target, int64_t now)
{
    return target - now > 250000 ? target - now : 0;
}

static void step(Trace *t, int64_t work, int64_t swap, bool backlog)
{
    int64_t target = vpSubmitTarget(&t->pacer);
    t->now += work;
    int64_t before = waitTime(target, t->now);
    t->now += before + swap;
    int64_t interval = t->now - t->end;
    if (!t->minInterval || interval < t->minInterval) t->minInterval = interval;
    if (interval > t->maxInterval) t->maxInterval = interval;
    t->jitter += llabs(interval - VP_FRAME_NS);
    t->hitches += interval > 25000000;
    t->end = t->now;
    int64_t post = vpPostTarget(&t->pacer, t->end, swap, true, backlog, target != 0);
    assert(!before || (!post && !t->pacer.waitNs));
    t->pacer.waitNs = waitTime(post, t->now);
    t->now += t->pacer.waitNs;
    t->before += before > 0;
    t->after += t->pacer.waitNs > 0;
}

static void testPacer(void)
{
    const int64_t start = 1000000000, quick = 500000;
    Trace t = { .pacer.deadline = start, .now = start, .end = start };
    assert(!vpSubmitTarget(&(VpFramePacer){0}));
    // Alternate light and heavy work with 0.5 ms swaps as in quiet windows.
    // Post-wait-only pacing carries 6.17 ms over to the 19 ms frame, producing
    // 25.17 ms intervals on every other swap. Check both sides of the target.
    for (int i = 0; i < 600; i++) {
        if (i < VP_FAST_SWAPS) assert(!vpSubmitTarget(&t.pacer));
        step(&t, i % 2 ? 18500000 : 10000000, quick, false);
    }
    assert(t.before == 297 && t.after == 3 && t.hitches == 3);
    assert(t.minInterval >= 10000000 && t.maxInterval < 26000000);
    assert(t.jitter / 600 < 2500000);
    assert(llabs(t.end - start - 600 * VP_FRAME_NS) < VP_FRAME_NS);

    // The first blocking swap disengages pre-wait. A sampled backlog does
    // the same even when the driver hands frames straight back to us.
    step(&t, 14000000, 8200000, false);
    assert(!vpSubmitTarget(&t.pacer) && !t.pacer.fastSwaps);
    unsigned before = t.before, after = t.after;
    for (int i = 0; i < 120; i++) step(&t, 13900000, 8200000, false);
    assert(t.before == before && t.after == after); // EGL already exceeds 16.67 ms.
    for (int i = 0; i < 120; i++) step(&t, 12000000, quick, true);
    assert(t.before == before && !t.pacer.fastSwaps);
    for (int i = 0; i < VP_FAST_SWAPS; i++) step(&t, 12000000, quick, false);
    assert(t.pacer.waitNs && !vpSubmitTarget(&t.pacer)); // No double sleep on transition.
    step(&t, 15000000, quick, false);
    assert(vpSubmitTarget(&t.pacer) == t.pacer.deadline + VP_FRAME_NS - VP_SWAP_RESERVE_NS);
    step(&t, 12000000, quick, true);
    assert(!vpSubmitTarget(&t.pacer) && !t.pacer.fastSwaps);

    // A long menu event rebases the clock. A very short follow-up cannot
    // produce a burst, nor can it cause accumulated drift at 60 Hz.
    for (int i = 0; i < VP_FAST_SWAPS; i++) step(&t, 15000000, quick, false);
    step(&t, 1600000000, quick, false);
    int64_t anchor = t.end;
    assert(t.pacer.deadline == anchor);
    for (int i = 0; i < 600; i++) {
        step(&t, i % 2 ? 13000000 : 500000, quick, false);
        assert(t.end == anchor + (i + 1) * VP_FRAME_NS - VP_SWAP_RESERVE_NS + quick);
    }
    int64_t deadline = t.pacer.deadline;
    assert(vpPostTarget(&t.pacer, t.end + 100000, 100000, false, false, false)
           == deadline + VP_BACKGROUND_NS);
    assert(!vpSubmitTarget(&t.pacer) && !t.pacer.fastSwaps);
}

int main(void)
{
    int64_t now = 1000000000;
    assert(vpSurfaceRetryDelay(0) == 0 && vpSurfaceRetryDelay(1) == 100000000);
    assert(vpSurfaceRetryDelay(2) == 200000000 && vpSurfaceRetryDelay(5) == 1600000000);
    assert(vpSurfaceRetryDelay(6) == 0 && vpSurfaceRetryDelay(100) == 0);
    assert(vpNextDeadline(0, now, VP_FRAME_NS) == now);
    assert(vpNextDeadline(now, now + 6000000, VP_FRAME_NS) == now + VP_FRAME_NS);
    assert(vpNextDeadline(now, now + 40000000, VP_FRAME_NS) == now + 40000000);
    assert(vpNextDeadline(now, now + 40000000, VP_BACKGROUND_NS) == now + 50000000);
    // A blocking swap leaves no second wait. An oversleep does not shift the next deadline.
    int64_t target = vpNextDeadline(now, now + VP_FRAME_NS + 500000, VP_FRAME_NS);
    assert(target == now + VP_FRAME_NS);
    assert(vpNextDeadline(target, target + 1000000, VP_FRAME_NS) == now + 2 * VP_FRAME_NS);

    testPacer();
    VpFrameStats stats = {0};
    assert(!vpRecordFrame(&stats, now, 0, 0));
    for (int i = 1; i <= 600; i++) {
        now += VP_FRAME_NS;
        assert(vpRecordFrame(&stats, now, 2000000, 3000000) == (i == 600));
    }
    assert(stats.overBudget == 0 && stats.count == 600 && stats.swapNs == 1200000000 && stats.waitNs == 1800000000);
    assert(stats.workNs == 600 * (VP_FRAME_NS - 5000000) && !stats.swapHitches && !stats.workHitches);
    vpResetFrameStats(&stats, now);
    vpRecordDrawLoad(&stats, (VpDrawLoad){2, 15, 0}, 42000000);
    vpRecordFrame(&stats, now += 54000000, 42000000, 1000000);
    assert(stats.peakSwapEndNs == now);
    vpRecordDrawLoad(&stats, (VpDrawLoad){1, 6, 0}, 10000000);
    vpRecordFrame(&stats, now += 111000000, 10000000, 2000000);
    vpRecordDrawLoad(&stats, (VpDrawLoad){2, 9, 1}, 8000000); // 8 ms is normal
    vpRecordFrame(&stats, now += 30000000, 3000000, 19000000);
    assert(stats.slowLoad.batches == 3 && stats.slowLoad.indices == 21 && !stats.slowLoad.fallback);
    assert(stats.normalLoad.batches == 2 && stats.normalLoad.indices == 9 && stats.normalLoad.fallback == 1);
    assert(stats.longestSlowRun == 2 && stats.slowRun == 0 && stats.slowWorkNs == 110000000);
    assert(stats.peakSwapNs == 42000000 && stats.peakSwapEndNs == now - 141000000);
    assert(stats.swapHitches == 1 && stats.workHitches == 1 && stats.pacingHitches == 1);
    assert(stats.over25ms == 3 && stats.over50ms == 2 && stats.over100ms == 1 && stats.swapOver8ms == 2);
    vpResetFrameStats(&stats, 0);
    vpRecordDrawLoad(&stats, (VpDrawLoad){1, 9, 0}, 18000000); // Baseline
    assert(!stats.count && !stats.workNs && !stats.over50ms);
    assert(!stats.slowLoad.batches && !stats.normalLoad.indices && !stats.longestSlowRun && !stats.peakSwapEndNs);
    vpRecordFrame(&stats, now, 0, 0);
    for (int i = 100; i > 0; i--) vpRecordFrame(&stats, now += i * 1000000, 0, 0);
    qsort(stats.intervals, stats.count, sizeof(stats.intervals[0]), vpCompareInterval);
    assert(stats.overBudget == 84 && stats.over25ms == 75 && stats.under10ms == 9);
    assert(vpPercentileMs(stats.intervals, stats.count, 95) == 95 && vpPercentileMs(stats.intervals, stats.count, 99) == 99);

    VpTimestampProbe probe = {0};
    for (int i = 0; i < 20; i++) vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(queries == 1 && !frameIds && !reads); // Missing extension is checked once.
    probe = (VpTimestampProbe){0};
    extension = "EGL_ANDROID_get_frame_timestamps";
    complete = VP_EGL_TIMESTAMP_PENDING_ANDROID;
    for (int i = 0; i < 7; i++) vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(reads == 1 && frameIds == 1 && !stats.gpuSamples);
    complete = 1004000000;
    vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(reads == 2 && stats.gpuTailNs == 4000000 && stats.gpuSamples == 1);
    complete = 0;
    for (int i = 0; i < 60; i++) vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(errors == 1 && reads == 3 && stats.gpuSamples == 1);
    probe = (VpTimestampProbe){0};
    complete = VP_EGL_TIMESTAMP_PENDING_ANDROID;
    for (int i = 0; i < 60; i++) vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(!probe.next && probe.misses == 3 && errors == 1);
    probe = (VpTimestampProbe){0};
    complete = -1; // EGL_TIMESTAMP_INVALID_ANDROID.
    for (int i = 0; i < 60; i++) vpProbeFrame(&probe, &stats, NULL, NULL);
    assert(!probe.next && probe.misses == 3 && errors == 1);
    testFence();
    puts("Frame pacing, hitch accounting, timestamp fallback and zero-timeout GPU fences passed");
}
