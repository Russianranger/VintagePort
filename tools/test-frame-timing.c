// Host test: cc -std=c11 -Wall -Wextra -Werror tools/test-frame-timing.c -o /tmp/vp-frames && /tmp/vp-frames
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

    VpFrameStats stats = {0};
    assert(!vpRecordFrame(&stats, now, 0, 0));
    for (int i = 1; i <= 600; i++) {
        now += VP_FRAME_NS;
        assert(vpRecordFrame(&stats, now, 2000000, 3000000) == (i == 600));
    }
    assert(stats.overBudget == 0 && stats.count == 600 && stats.swapNs == 1200000000 && stats.waitNs == 1800000000);
    stats = (VpFrameStats){0};
    vpRecordFrame(&stats, now, 0, 0);
    for (int i = 100; i > 0; i--) vpRecordFrame(&stats, now += i * 1000000, 0, 0);
    qsort(stats.intervals, stats.count, sizeof(stats.intervals[0]), vpCompareInterval);
    assert(stats.overBudget == 84 && stats.over25ms == 75);
    assert(vpPercentileMs(&stats, 95) == 95 && vpPercentileMs(&stats, 99) == 99);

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
    puts("VintagePort frame pacing, percentiles and optional EGL timestamps passed");
}
