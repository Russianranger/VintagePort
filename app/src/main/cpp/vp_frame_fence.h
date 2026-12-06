#ifndef VINTAGEPORT_FRAME_FENCE_H
#define VINTAGEPORT_FRAME_FENCE_H

#include "vp_frame_timing.h"
#include <dlfcn.h>
#include <string.h>

// Private ES3 fences do not occupy a TIME_ELAPSED query target or reset the
// global GPU_DISJOINT state. The normal swap submits the commands. Never flush,
// spin or wait for a fence, even if an implementation stops signalling it.
#define VP_GL_SYNC_GPU_COMMANDS_COMPLETE 0x9117
#define VP_GL_ALREADY_SIGNALED 0x911A
#define VP_GL_TIMEOUT_EXPIRED 0x911B
#define VP_GL_CONDITION_SATISFIED 0x911C

typedef void *(*VpCurrentContext)(void);
typedef void *(*VpNewFence)(unsigned, unsigned);
typedef unsigned (*VpCheckFence)(void *, unsigned, uint64_t);
typedef void (*VpDeleteFence)(void *);
typedef const unsigned char *(*VpGetString)(unsigned);
typedef void (*VpGenericProc)(void);
typedef VpGenericProc (*VpNativeLookup)(const char *);

typedef struct {
    bool initialized;
    VpCurrentContext current;
    VpNewFence create;
    VpCheckFence check;
    VpDeleteFence destroy;
    void *context, *sync;
    unsigned cooldown, pending;
    int64_t issued, lower;
} VpFenceProbe;

static inline void vpInitFence(VpFenceProbe *p, void *context)
{
    p->initialized = true;
    // LTW may return non-null stubs for unsupported function names. Only use
    // the selected, already loaded backend if it owns this exact EGL context.
    const char *driver = getenv("LIBGL_EGL");
    const char *name = driver && !strcmp(driver, "libEGL.so") ? "libEGL.so" : "libEGL_angle.so";
    void *library = dlopen(name, RTLD_NOW | RTLD_NOLOAD);
    if (!library) return;
    VpCurrentContext current = (VpCurrentContext)dlsym(library, "eglGetCurrentContext");
    VpNativeLookup lookup = (VpNativeLookup)dlsym(library, "eglGetProcAddress");
    if (current && lookup && context && current() == context) {
        VpGetString get = (VpGetString)lookup("glGetString");
        const char *version = get ? (const char *)get(0x1F02 /* GL_VERSION */) : NULL;
        if (version && !strncmp(version, "OpenGL ES 3.", 12)) {
            p->context = context;
            p->current = current;
            p->check = (VpCheckFence)lookup("glClientWaitSync");
            p->destroy = (VpDeleteFence)lookup("glDeleteSync");
            if (p->check && p->destroy) p->create = (VpNewFence)lookup("glFenceSync");
        }
    }
    dlclose(library); // The active EGL backend retains the original reference.
}

static inline void vpResetFence(VpFenceProbe *p)
{
    if (p->sync && p->current() == p->context) p->destroy(p->sync);
    *p = (VpFenceProbe){0};
}

// Pending observations give a lower bound, and the first signalled observation
// gives an upper bound on submission-to-completion latency. Neither is the
// GPU's execution duration. The first two checks are just after the sampled
// swap and just before the following swap.
static inline void vpPollFence(VpFenceProbe *p, VpFrameStats *s, int64_t swapNs,
                               int64_t (*clockNs)(void))
{
    if (!p->sync || p->current() != p->context) return;
    int64_t before = clockNs();
    unsigned status = p->check(p->sync, 0, 0);
    // Associate a long swap with its own first poll, even if the fence
    // resolves in another reporting interval or expires later.
    if (!p->pending && swapNs > 8000000 &&
        (status == VP_GL_TIMEOUT_EXPIRED || status == VP_GL_ALREADY_SIGNALED ||
         status == VP_GL_CONDITION_SATISFIED)) {
        s->fenceSlowSamples++;
        s->fenceSlowPending += status == VP_GL_TIMEOUT_EXPIRED;
    }
    if (status == VP_GL_TIMEOUT_EXPIRED) {
        p->lower = before - p->issued;
        if (++p->pending < 6) return;
        s->fenceExpired++;
    } else if (status == VP_GL_ALREADY_SIGNALED || status == VP_GL_CONDITION_SATISFIED) {
        s->fenceLowerNs += p->lower;
        s->fenceUpperNs += clockNs() - p->issued;
        s->fencePendingReturn += p->pending >= 1;
        s->fencePendingNext += p->pending >= 2;
        s->fenceSamples++;
    } else {
        p->create = NULL;
        s->fenceErrors++;
    }
    p->destroy(p->sync);
    p->sync = NULL;
}

// Two timeouts mean this sample was still queued at the following swap.
// The count survives completion until the next sample starts. A disabled
// probe must not hold the limiter in its fallback path.
static inline bool vpFenceBacklogged(const VpFenceProbe *p)
{
    return p->create && p->pending >= 2;
}

static inline void vpFenceBeforeSwap(VpFenceProbe *p, VpFrameStats *s, void *context,
                                     int64_t (*clockNs)(void))
{
    // The first swap only establishes the time base in vpRecordFrame.
    // Sample from the first counted interval so slow-swap totals agree.
    if (!s->last) return;
    if (!p->initialized) vpInitFence(p, context);
    if (!p->create) return;
    vpPollFence(p, s, 0, clockNs);
    if (p->cooldown && --p->cooldown) return;
    if (p->sync || !p->create || p->current() != p->context) return;
    p->cooldown = 12;
    p->pending = 0;
    p->lower = 0;
    p->issued = clockNs();
    p->sync = p->create(VP_GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
    if (!p->sync) {
        p->create = NULL;
        s->fenceErrors++;
    }
}
#endif
