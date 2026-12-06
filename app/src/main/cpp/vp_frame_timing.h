#ifndef VINTAGEPORT_FRAME_TIMING_H
#define VINTAGEPORT_FRAME_TIMING_H

#include <stdint.h>
#include <stdlib.h>
#include <stdbool.h>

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

// Retry on subsequent render iterations. A new Surface callback immediately
// starts a fresh attempt, even if the previous window exhausted its budget.
static inline int64_t vpSurfaceRetryDelay(unsigned failures)
{
    return failures >= 1 && failures <= 5 ? INT64_C(100000000) << (failures - 1) : 0;
}

typedef struct {
    int64_t start, last, swapNs, waitNs, gpuTailNs;
    unsigned count, overBudget, over25ms, rebinds, gpuSamples;
    int64_t intervals[VP_FRAME_SAMPLES];
} VpFrameStats;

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
    s->intervals[s->count++] = interval;
    s->swapNs += swapNs;
    s->waitNs += waitNs;
    s->overBudget += interval > VP_FRAME_NS;
    s->over25ms += interval > 25000000;
    return now - s->start >= VP_REPORT_NS || s->count == VP_FRAME_SAMPLES;
}

static inline int vpCompareInterval(const void *a, const void *b)
{
    int64_t x = *(const int64_t *)a, y = *(const int64_t *)b;
    return (x > y) - (x < y);
}

// Nearest-rank percentile after sorting the bounded sample window once.
static inline double vpPercentileMs(const VpFrameStats *s, unsigned percent)
{
    return s->intervals[(s->count * percent + 99) / 100 - 1] / 1e6;
}

#endif
