#ifndef VINTAGEPORT_FRAME_TIMING_H
#define VINTAGEPORT_FRAME_TIMING_H

#include <stdint.h>
#include <stdlib.h>
#include <stdbool.h>
#include <stddef.h>
#include <string.h>

#define VP_FRAME_NS INT64_C(16666667)
#define VP_BACKGROUND_NS INT64_C(50000000)
#define VP_REPORT_NS INT64_C(10000000000)
#define VP_FRAME_SAMPLES 2048

// Render-thread only. Use absolute deadlines so scheduler latency does not
// accumulate. Rebase after a slow frame instead of submitting a catch-up burst.
static inline int64_t vpNextDeadline(int64_t previous, int64_t now, int64_t period)
{
    int64_t next = previous + period;
    return !previous || now > next + 1000000 ? now : next;
}

// A fast frame immediately following a missed deadline can enter the queue
// almost on top of its predecessor. Move the existing wait in front of that
// submission only when EGL returned quickly and over half a frame is free.
// Reserve 2 ms for the swap. Never pre-wait on a paced or driver-bound frame.
static inline int64_t vpSubmitTarget(int64_t deadline, int64_t lastEnd, int64_t lastSwap,
                                     int64_t lastWait, int64_t now)
{
    int64_t next = deadline + VP_FRAME_NS;
    if (!deadline || !lastEnd || lastWait || lastSwap > 1000000 ||
        now < lastEnd || now - lastEnd >= VP_FRAME_NS / 2 || next - now < VP_FRAME_NS / 2)
        return 0;
    return next - 2000000;
}

// Retry on subsequent render iterations. A new Surface callback immediately
// starts a fresh attempt, even if the previous window exhausted its budget.
static inline int64_t vpSurfaceRetryDelay(unsigned failures)
{
    return failures >= 1 && failures <= 5 ? INT64_C(100000000) << (failures - 1) : 0;
}

typedef struct {
    int64_t start, last, swapNs, waitNs, gpuTailNs;
    unsigned count, overBudget, over25ms, rebinds, gpuSamples;
    int64_t workNs, fenceLowerNs, fenceUpperNs, submitWaitNs, cpuStart;
    long renderTid;
    unsigned submitWaits;
    unsigned over50ms, over100ms, swapOver8ms, swapHitches, workHitches, pacingHitches;
    unsigned fenceSamples, fencePendingReturn, fencePendingNext, fenceExpired, fenceErrors;
    unsigned fenceSlowSamples, fenceSlowPending;
    int64_t intervals[VP_FRAME_SAMPLES], swaps[VP_FRAME_SAMPLES], work[VP_FRAME_SAMPLES];
} VpFrameStats;

// Ignore stale sample storage. Only indices below count will be read.
static inline void vpResetFrameStats(VpFrameStats *s, int64_t start)
{
    memset(s, 0, offsetof(VpFrameStats, intervals));
    s->last = s->start = start;
}

// Sample actual swap-to-swap intervals. The pacing wait after the previous
// swap is already part of that interval, as is any game-side frame limiter.
static inline bool vpRecordFrame(VpFrameStats *s, int64_t now, int64_t swapNs, int64_t waitNs)
{
    if (!s->last) {
        s->start = s->last = now;
        return false;
    }
    int64_t interval = now - s->last;
    if (interval <= 0) return false;
    s->last = now;
    int64_t work = interval - swapNs - waitNs;
    if (work < 0) work = 0;
    s->swaps[s->count] = swapNs;
    s->work[s->count] = work;
    s->intervals[s->count++] = interval;
    s->workNs += work;
    s->swapNs += swapNs;
    s->waitNs += waitNs;
    s->overBudget += interval > VP_FRAME_NS;
    s->swapOver8ms += swapNs > 8000000;
    s->over50ms += interval > 50000000;
    s->over100ms += interval > 100000000;
    if (interval > 25000000) {
        s->over25ms++;
        // Classify by largest wall-time component, without attributing CPU/GPU cause.
        if (swapNs >= waitNs && swapNs >= work) s->swapHitches++;
        else if (waitNs >= work) s->pacingHitches++;
        else s->workHitches++;
    }
    return now - s->start >= VP_REPORT_NS || s->count == VP_FRAME_SAMPLES;
}

static inline int vpCompareInterval(const void *a, const void *b)
{
    int64_t x = *(const int64_t *)a, y = *(const int64_t *)b;
    return (x > y) - (x < y);
}

// Nearest-rank percentile after sorting the bounded sample window once.
static inline double vpPercentileMs(const int64_t *samples, unsigned count, unsigned percent)
{
    return samples[(count * percent + 99) / 100 - 1] / 1e6;
}

#endif
