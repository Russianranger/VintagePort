#ifndef VINTAGEPORT_FRAME_TIMING_H
#define VINTAGEPORT_FRAME_TIMING_H

#include "terrain_draw.h"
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

typedef struct {
    int64_t deadline, waitNs;
    unsigned fastSwaps;
} VpFramePacer;

#define VP_FAST_SWAPS 6
#define VP_SWAP_RESERVE_NS INT64_C(2000000)

// A post-swap sleep stretches the NEXT swap interval by the slack in this
// frame. With variable game work, even a 19 ms frame can then exceed 25 ms.
// After 100 ms of fast swaps at 60 Hz, move the existing wait to just before
// submission. Only change phases when no post-swap sleep was carried over.
static inline int64_t vpSubmitTarget(const VpFramePacer *p)
{
    if (!p->deadline || p->waitNs || p->fastSwaps < VP_FAST_SWAPS) return 0;
    return p->deadline + VP_FRAME_NS - VP_SWAP_RESERVE_NS;
}

// Update once per swap. Keep advancing the same absolute deadline, including
// when the pre-swap target was already past. Never sleep on both sides of a
// swap. A slow swap or evidence of queued GPU work revokes the fast path.
static inline int64_t vpPostTarget(VpFramePacer *p, int64_t end, int64_t swapNs,
                                    bool visible, bool gpuBacklog, bool pacedBefore)
{
    p->deadline = vpNextDeadline(p->deadline, end, visible ? VP_FRAME_NS : VP_BACKGROUND_NS);
    if (!visible || gpuBacklog || swapNs > 1000000) p->fastSwaps = 0;
    else if (p->fastSwaps < VP_FAST_SWAPS) p->fastSwaps++;

    // Enter the new phase at a natural near-miss. The next pre-swap target
    // accounts for any unused reserve, so there is no catch-up burst.
    if (visible && (pacedBefore ||
        (p->fastSwaps == VP_FAST_SWAPS && p->deadline - end <= VP_SWAP_RESERVE_NS))) return 0;
    return p->deadline;
}

// Retry on subsequent render iterations. A new Surface callback immediately
// starts a fresh attempt, even if the previous window exhausted its budget.
static inline int64_t vpSurfaceRetryDelay(unsigned failures)
{
    return failures >= 1 && failures <= 5 ? INT64_C(100000000) << (failures - 1) : 0;
}

typedef struct {
    int64_t start, last, swapNs, waitNs, gpuTailNs;
    unsigned count, overBudget, under10ms, over25ms, rebinds, gpuSamples;
    int64_t workNs, fenceLowerNs, fenceUpperNs, submitWaitNs, cpuStart;
    long renderTid;
    unsigned submitWaits;
    unsigned over50ms, over100ms, swapOver8ms, swapHitches, workHitches, pacingHitches;
    unsigned fenceSamples, fencePendingReturn, fencePendingNext, fenceExpired, fenceErrors;
    unsigned fenceSlowSamples, fenceSlowPending;
    VpDrawLoad normalLoad, slowLoad;
    unsigned slowRun, longestSlowRun;
    int64_t peakSwapNs, peakSwapEndNs, slowWorkNs;
    int64_t intervals[VP_FRAME_SAMPLES], swaps[VP_FRAME_SAMPLES], work[VP_FRAME_SAMPLES];
} VpFrameStats;

// Ignore stale sample storage. Only indices below count will be read.
static inline void vpResetFrameStats(VpFrameStats *s, int64_t start)
{
    memset(s, 0, offsetof(VpFrameStats, intervals));
    s->last = s->start = start;
}

// Pair intercepted draw volume with the same frame's swap. The GPU may still
// be processing earlier frames, so this is correlation, not execution time.
static inline void vpRecordDrawLoad(VpFrameStats *s, VpDrawLoad load, int64_t swapNs)
{
    if (!s->last) return;
    VpDrawLoad *group = swapNs > 8000000 ? &s->slowLoad : &s->normalLoad;
    group->batches += load.batches;
    group->indices += load.indices;
    group->fallback += load.fallback;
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
    s->under10ms += interval < 10000000;
    if (swapNs > s->peakSwapNs) {
        s->peakSwapNs = swapNs;
        s->peakSwapEndNs = now;
    }
    if (swapNs > 8000000) {
        s->swapOver8ms++;
        s->slowWorkNs += work;
        if (++s->slowRun > s->longestSlowRun) s->longestSlowRun = s->slowRun;
    } else s->slowRun = 0;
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
