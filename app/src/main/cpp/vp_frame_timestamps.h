#ifndef VINTAGEPORT_FRAME_TIMESTAMPS_H
#define VINTAGEPORT_FRAME_TIMESTAMPS_H

#include "vp_frame_timing.h"

// GLFW supplies its own EGL types and dynamic dispatch. Resolve the optional
// extension on the same display as LTW, never against a different system EGL.
#define VP_EGL_TIMESTAMPS_ANDROID 0x3430
#define VP_EGL_REQUESTED_PRESENT_TIME_ANDROID 0x3434
#define VP_EGL_RENDERING_COMPLETE_TIME_ANDROID 0x3435
#define VP_EGL_TIMESTAMP_PENDING_ANDROID (-2)

typedef EGLBoolean (APIENTRY *VpSurfaceAttrib)(EGLDisplay, EGLSurface, EGLint, EGLint);
typedef EGLBoolean (APIENTRY *VpTimestampSupported)(EGLDisplay, EGLSurface, EGLint);
typedef EGLBoolean (APIENTRY *VpNextFrameId)(EGLDisplay, EGLSurface, uint64_t *);
typedef EGLBoolean (APIENTRY *VpFrameTimestamps)(EGLDisplay, EGLSurface, uint64_t, EGLint,
                                                 const EGLint *, int64_t *);

typedef struct {
    bool initialized;
    unsigned delay, retries, misses;
    uint64_t id;
    VpNextFrameId next;
    VpFrameTimestamps read;
} VpTimestampProbe;

static inline void vpInitTimestamps(VpTimestampProbe *probe, EGLDisplay display, EGLSurface surface)
{
    probe->initialized = true;
    const char *extensions = eglQueryString(display, EGL_EXTENSIONS);
    if (!extensions || !_glfwStringInExtensionString("EGL_ANDROID_get_frame_timestamps", extensions))
        return;

    VpSurfaceAttrib enable = (VpSurfaceAttrib)eglGetProcAddress("eglSurfaceAttrib");
    VpTimestampSupported supported = (VpTimestampSupported)eglGetProcAddress("eglGetFrameTimestampSupportedANDROID");
    VpNextFrameId next = (VpNextFrameId)eglGetProcAddress("eglGetNextFrameIdANDROID");
    VpFrameTimestamps read = (VpFrameTimestamps)eglGetProcAddress("eglGetFrameTimestampsANDROID");
    if (!enable || !supported || !next || !read ||
        !supported(display, surface, VP_EGL_REQUESTED_PRESENT_TIME_ANDROID) ||
        !supported(display, surface, VP_EGL_RENDERING_COMPLETE_TIME_ANDROID))
        return;
    if (!enable(display, surface, VP_EGL_TIMESTAMPS_ANDROID, 1)) {
        (void)eglGetError();
        return;
    }
    probe->next = next;
    probe->read = read;
}

// Sample one in six swaps. Poll an older frame once per call, never wait for
// the GPU. Without an explicit presentation request, EGL reports queue time.
// The remaining work after queueing is a latency measure, not GPU execution time.
static inline void vpProbeFrame(VpTimestampProbe *p, VpFrameStats *stats,
                                EGLDisplay display, EGLSurface surface)
{
    if (!p->initialized) vpInitTimestamps(p, display, surface);
    if (!p->next) return;
    if (p->delay && --p->delay) return;
    if (p->retries) {
        const EGLint names[] = {VP_EGL_REQUESTED_PRESENT_TIME_ANDROID,
                                VP_EGL_RENDERING_COMPLETE_TIME_ANDROID};
        int64_t times[2];
        if (!p->read(display, surface, p->id, 2, names, times)) goto unavailable;
        if (times[0] == VP_EGL_TIMESTAMP_PENDING_ANDROID || times[1] == VP_EGL_TIMESTAMP_PENDING_ANDROID) {
            if (--p->retries) return;
            p->misses++;
        } else if (times[0] > 0 && times[1] > 0) {
            if (times[1] > times[0]) stats->gpuTailNs += times[1] - times[0];
            stats->gpuSamples++;
            p->misses = 0;
        } else {
            p->misses++;
        }
        // An advertised extension can return only pending/invalid timestamps.
        // Stop polling after three unusable samples and try the fence backend.
        if (p->misses >= 3) {
            p->next = NULL;
            return;
        }
    }
    if (!p->next(display, surface, &p->id)) goto unavailable;
    p->delay = 6;
    p->retries = 3;
    return;
unavailable:
    (void)eglGetError();
    p->next = NULL; // Retry only on a fresh window surface.
}

#endif
