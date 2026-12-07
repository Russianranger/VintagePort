//========================================================================
// GLFW 3.4 - www.glfw.org
//------------------------------------------------------------------------
// Copyright (c) 2016 Google Inc.
// Copyright (c) 2016-2019 Camilla Löwy <elmindreda@glfw.org>
//
// This software is provided 'as-is', without any express or implied
// warranty. In no event will the authors be held liable for any damages
// arising from the use of this software.
//
// Permission is granted to anyone to use this software for any purpose,
// including commercial applications, and to alter it and redistribute it
// freely, subject to the following restrictions:
//
// 1. The origin of this software must not be misrepresented; you must not
//    claim that you wrote the original software. If you use this software
//    in a product, an acknowledgment in the product documentation would
//    be appreciated but is not required.
//
// 2. Altered source versions must be plainly marked as such, and must not
//    be misrepresented as being the original software.
//
// 3. This notice may not be removed or altered from any source
//    distribution.
//
//========================================================================

#include "internal.h"
#include "android_egl_context_hook.h"
#include "vp_frame_timestamps.h"
#include "vp_frame_fence.h"
#include <sys/syscall.h>
#ifdef VP_TERRAIN_DRAW
#include "terrain_draw.h"
#endif

#include <time.h>
#include <errno.h>

#include <stdlib.h>

#include <poll.h>
#include <stdio.h>
#include <unistd.h>
#include <string.h>
#include <math.h>

#include <jni.h>
#include <android/input.h>
#include <android/log.h>
#include <android/native_window.h>
#include <android/native_window_jni.h>

#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, "android_window", __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, "android_window", __VA_ARGS__)

#define GLFW_ANDROID_WINDOW_MODE_UNDEFINED 0
#define GLFW_ANDROID_WINDOW_MODE_PBUFFER 1
#define GLFW_ANDROID_WINDOW_MODE_SURFACE 2

#define GLFW_ANDROID_EVENT_TYPE_EMPTY 0
#define GLFW_ANDROID_EVENT_TYPE_MOUSE_BUTTONS 2
#define GLFW_ANDROID_EVENT_TYPE_KEYBOARD_KEY 3
#define GLFW_ANDROID_EVENT_TYPE_UNICODE_CHARS 4
#define GLFW_ANDROID_EVENT_TYPE_SCROLL 5
#define GLFW_ANDROID_EVENT_TYPE_PAD_MOVE 6

#define VS_TOUCH_DOWN 0
#define VS_TOUCH_MOVE 1
#define VS_TOUCH_UP 2
#define VS_TOUCH_CANCEL 3
#define VS_TOUCH_QUEUE_CAPACITY 256

#define FLAG_MOUSE_POS (1 >> 0)
#define FLAG_APP_FOCUS (1 >> 1)

static _GLFWwindow *surfaceOwner = NULL;
static _Atomic GLFWbool surfaceDestroyed = true;
static _Atomic GLFWbool surfaceGeometryDirty = false;
// nwMutex protects the callback's reference and the separate reference held
// while EGL uses the window. ANativeWindow_fromSurface already acquires one.
static struct ANativeWindow* nativeWindow = NULL;
static struct ANativeWindow* boundWindow = NULL;
static _Atomic uint32_t update_flags;

static pthread_mutex_t nwMutex = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t nwCond = PTHREAD_COND_INITIALIZER;
static pthread_mutex_t touchMutex = PTHREAD_MUTEX_INITIALIZER;

static int event_pipe[2] = {-1, -1};
static _Atomic bool controllerOverlayHidden;
static pthread_mutex_t padMotionMutex = PTHREAD_MUTEX_INITIALIZER;
static double padDx, padDy;
static bool padMoveQueued;
static void vs_touch_cursor(double x, double y, bool relative);
static _Atomic bool touchMousePassthrough = true;
static _Atomic bool mouseGrabbed = false;
static _Atomic int mousePointerId = -1;
static _Atomic bool mousePointerDown = false;

typedef struct {
    int32_t type;
    int32_t pointerId;
    float x;
    float y;
    int32_t width;
    int32_t height;
} vs_touch_event_t;

static vs_touch_event_t touchQueue[VS_TOUCH_QUEUE_CAPACITY];
static uint32_t touchQueueHead = 0;
static uint32_t touchQueueCount = 0;

static struct {
    double x, y;
} cursor_unscaled;

static struct {
    JavaVM *vm;
    jclass glfw_class;
    jmethodID method_receiveGrabState;
    jmethodID method_receiveCursorPos;
    jmethodID method_loadCursor;
    jmethodID method_useCursor;
} jni;

static _Thread_local struct {
    JNIEnv *env;
    bool attached;
} jni_tl = {
        .attached = false
};

typedef struct {
    int32_t type;
    union {
        struct { int32_t glfw_code, code, state, mods; } k;
        struct { int32_t button, state, mods; } m;
        struct { int32_t length, mods; jchar *codepoints; } u;
        struct { double x, y; } s;
    };
} input_event_t;


static void ensure_comm_connected() {
    if(jni_tl.attached) return;
    JNIEnv *env;
    jint error = (*jni.vm)->GetEnv(jni.vm, (void**)&env, JNI_VERSION_1_6);
    if(error == JNI_EDETACHED) {
        error = (*jni.vm)->AttachCurrentThreadAsDaemon(jni.vm, &env, NULL);
    }
    if(error != JNI_OK) {
        LOGE("JNI connection failed: %i", error);
        abort();
    }
    jni_tl.env = env;
    jni_tl.attached = true;
}

static int translate_android_key(int32_t androidKeyCode) {
    switch (androidKeyCode) {
        case AKEYCODE_SPACE: return GLFW_KEY_SPACE;
        case AKEYCODE_APOSTROPHE: return GLFW_KEY_APOSTROPHE;
        case AKEYCODE_COMMA: return GLFW_KEY_COMMA;
        case AKEYCODE_MINUS: return GLFW_KEY_MINUS;
        case AKEYCODE_PERIOD: return GLFW_KEY_PERIOD;
        case AKEYCODE_SLASH: return GLFW_KEY_SLASH;
        case AKEYCODE_0: return GLFW_KEY_0;
        case AKEYCODE_1: return GLFW_KEY_1;
        case AKEYCODE_2: return GLFW_KEY_2;
        case AKEYCODE_3: return GLFW_KEY_3;
        case AKEYCODE_4: return GLFW_KEY_4;
        case AKEYCODE_5: return GLFW_KEY_5;
        case AKEYCODE_6: return GLFW_KEY_6;
        case AKEYCODE_7: return GLFW_KEY_7;
        case AKEYCODE_8: return GLFW_KEY_8;
        case AKEYCODE_9: return GLFW_KEY_9;
        case AKEYCODE_SEMICOLON: return GLFW_KEY_SEMICOLON;
        case AKEYCODE_EQUALS: return GLFW_KEY_EQUAL;
        case AKEYCODE_A: return GLFW_KEY_A;
        case AKEYCODE_B: return GLFW_KEY_B;
        case AKEYCODE_C: return GLFW_KEY_C;
        case AKEYCODE_D: return GLFW_KEY_D;
        case AKEYCODE_E: return GLFW_KEY_E;
        case AKEYCODE_F: return GLFW_KEY_F;
        case AKEYCODE_G: return GLFW_KEY_G;
        case AKEYCODE_H: return GLFW_KEY_H;
        case AKEYCODE_I: return GLFW_KEY_I;
        case AKEYCODE_J: return GLFW_KEY_J;
        case AKEYCODE_K: return GLFW_KEY_K;
        case AKEYCODE_L: return GLFW_KEY_L;
        case AKEYCODE_M: return GLFW_KEY_M;
        case AKEYCODE_N: return GLFW_KEY_N;
        case AKEYCODE_O: return GLFW_KEY_O;
        case AKEYCODE_P: return GLFW_KEY_P;
        case AKEYCODE_Q: return GLFW_KEY_Q;
        case AKEYCODE_R: return GLFW_KEY_R;
        case AKEYCODE_S: return GLFW_KEY_S;
        case AKEYCODE_T: return GLFW_KEY_T;
        case AKEYCODE_U: return GLFW_KEY_U;
        case AKEYCODE_V: return GLFW_KEY_V;
        case AKEYCODE_W: return GLFW_KEY_W;
        case AKEYCODE_X: return GLFW_KEY_X;
        case AKEYCODE_Y: return GLFW_KEY_Y;
        case AKEYCODE_Z: return GLFW_KEY_Z;
        case AKEYCODE_LEFT_BRACKET: return GLFW_KEY_LEFT_BRACKET;
        case AKEYCODE_BACKSLASH: return GLFW_KEY_BACKSLASH;
        case AKEYCODE_RIGHT_BRACKET: return GLFW_KEY_RIGHT_BRACKET;
        case AKEYCODE_GRAVE: return GLFW_KEY_GRAVE_ACCENT;
        case AKEYCODE_ESCAPE: return GLFW_KEY_ESCAPE;
        case AKEYCODE_ENTER: return GLFW_KEY_ENTER;
        case AKEYCODE_TAB: return GLFW_KEY_TAB;
        case AKEYCODE_DEL: return GLFW_KEY_BACKSPACE;
        case AKEYCODE_INSERT: return GLFW_KEY_INSERT;
        case AKEYCODE_FORWARD_DEL: return GLFW_KEY_DELETE;
        case AKEYCODE_DPAD_RIGHT: return GLFW_KEY_RIGHT;
        case AKEYCODE_DPAD_LEFT: return GLFW_KEY_LEFT;
        case AKEYCODE_DPAD_UP: return GLFW_KEY_UP;
        case AKEYCODE_DPAD_DOWN: return GLFW_KEY_DOWN;
        case AKEYCODE_PAGE_UP: return GLFW_KEY_PAGE_UP;
        case AKEYCODE_PAGE_DOWN: return GLFW_KEY_PAGE_DOWN;
        case AKEYCODE_MOVE_HOME: return GLFW_KEY_HOME;
        case AKEYCODE_MOVE_END: return GLFW_KEY_END;
        case AKEYCODE_CAPS_LOCK: return GLFW_KEY_CAPS_LOCK;
        case AKEYCODE_SCROLL_LOCK: return GLFW_KEY_SCROLL_LOCK;
        case AKEYCODE_NUM_LOCK: return GLFW_KEY_NUM_LOCK;
        case AKEYCODE_SYSRQ: return GLFW_KEY_PRINT_SCREEN;
        case AKEYCODE_BREAK: return GLFW_KEY_PAUSE;
        case AKEYCODE_F1: return GLFW_KEY_F1;
        case AKEYCODE_F2: return GLFW_KEY_F2;
        case AKEYCODE_F3: return GLFW_KEY_F3;
        case AKEYCODE_F4: return GLFW_KEY_F4;
        case AKEYCODE_F5: return GLFW_KEY_F5;
        case AKEYCODE_F6: return GLFW_KEY_F6;
        case AKEYCODE_F7: return GLFW_KEY_F7;
        case AKEYCODE_F8: return GLFW_KEY_F8;
        case AKEYCODE_F9: return GLFW_KEY_F9;
        case AKEYCODE_F10: return GLFW_KEY_F10;
        case AKEYCODE_F11: return GLFW_KEY_F11;
        case AKEYCODE_F12: return GLFW_KEY_F12;
        case AKEYCODE_NUMPAD_0: return GLFW_KEY_KP_0;
        case AKEYCODE_NUMPAD_1: return GLFW_KEY_KP_1;
        case AKEYCODE_NUMPAD_2: return GLFW_KEY_KP_2;
        case AKEYCODE_NUMPAD_3: return GLFW_KEY_KP_3;
        case AKEYCODE_NUMPAD_4: return GLFW_KEY_KP_4;
        case AKEYCODE_NUMPAD_5: return GLFW_KEY_KP_5;
        case AKEYCODE_NUMPAD_6: return GLFW_KEY_KP_6;
        case AKEYCODE_NUMPAD_7: return GLFW_KEY_KP_7;
        case AKEYCODE_NUMPAD_8: return GLFW_KEY_KP_8;
        case AKEYCODE_NUMPAD_9: return GLFW_KEY_KP_9;
        case AKEYCODE_NUMPAD_DOT: return GLFW_KEY_KP_DECIMAL;
        case AKEYCODE_NUMPAD_DIVIDE: return GLFW_KEY_KP_DIVIDE;
        case AKEYCODE_NUMPAD_SUBTRACT: return GLFW_KEY_KP_SUBTRACT;
        case AKEYCODE_NUMPAD_ADD: return GLFW_KEY_KP_ADD;
        case AKEYCODE_NUMPAD_ENTER: return GLFW_KEY_KP_ENTER;
        case AKEYCODE_NUMPAD_EQUALS: return GLFW_KEY_KP_EQUAL;
        case AKEYCODE_SHIFT_LEFT: return GLFW_KEY_LEFT_SHIFT;
        case AKEYCODE_CTRL_LEFT: return GLFW_KEY_LEFT_CONTROL;
        case AKEYCODE_ALT_LEFT: return GLFW_KEY_LEFT_ALT;
        case AKEYCODE_SHIFT_RIGHT: return GLFW_KEY_RIGHT_SHIFT;
        case AKEYCODE_CTRL_RIGHT: return GLFW_KEY_RIGHT_CONTROL;
        case AKEYCODE_ALT_RIGHT: return GLFW_KEY_RIGHT_ALT;
        default:
            return -1;
    }
}

static int translate_android_action_button(int32_t actionButton) {
    switch (actionButton) {
        case AMOTION_EVENT_BUTTON_PRIMARY: return GLFW_MOUSE_BUTTON_LEFT;
        case AMOTION_EVENT_BUTTON_SECONDARY: return GLFW_MOUSE_BUTTON_RIGHT;
        case AMOTION_EVENT_BUTTON_TERTIARY: return GLFW_MOUSE_BUTTON_MIDDLE;
        default:
            return -1;
    }
}

static void android_pump_event() {
    input_event_t event;
    read(event_pipe[0], &event, sizeof(event));
    if (event.type == GLFW_ANDROID_EVENT_TYPE_PAD_MOVE) {
        pthread_mutex_lock(&padMotionMutex);
        double dx = padDx, dy = padDy;
        padDx = padDy = 0;
        padMoveQueued = false;
        pthread_mutex_unlock(&padMotionMutex);
        if (surfaceOwner != NULL) {
            vs_touch_cursor(dx, dy, true);
            // Deliver pointer motion before any click queued behind it for a crafting slot.
            _glfw.android.xcursor = cursor_unscaled.x * surfaceOwner->android.width;
            _glfw.android.ycursor = cursor_unscaled.y * surfaceOwner->android.height;
            _glfwInputCursorPos(surfaceOwner, _glfw.android.xcursor, _glfw.android.ycursor);
        }
        return;
    }
    if(surfaceOwner == NULL) return;
    switch (event.type) {
        case GLFW_ANDROID_EVENT_TYPE_EMPTY:
            break;
        case GLFW_ANDROID_EVENT_TYPE_KEYBOARD_KEY:
            _glfwInputKey(surfaceOwner, event.k.glfw_code, event.k.code, event.k.state, event.k.mods);
            break;
        case GLFW_ANDROID_EVENT_TYPE_MOUSE_BUTTONS:
            _glfwInputMouseClick(surfaceOwner, event.m.button, event.m.state, event.m.mods);
            break;
        case GLFW_ANDROID_EVENT_TYPE_UNICODE_CHARS:
            for(int32_t i = 0; i < event.u.length; i++) {
                _glfwInputChar(surfaceOwner, event.u.codepoints[i], event.u.mods, true);
            }
            free(event.u.codepoints);
            break;
        case GLFW_ANDROID_EVENT_TYPE_SCROLL:
            _glfwInputScroll(surfaceOwner, event.s.x, event.s.y);
            break;
    }
}

static void android_pump_all_events(int timeout) {
    struct pollfd evpipe_poll = {
            .fd = event_pipe[0],
            .events = POLLIN
    };
    while (true){
        poll(&evpipe_poll, 1, timeout);
        if ((evpipe_poll.revents & POLLIN) == 0) return;
        android_pump_event();
        timeout = 0;
    }
}

static void android_send_event(input_event_t *ev) {
    write(event_pipe[1], ev, sizeof(input_event_t));
}

static void process_flag_bits() {
    if(update_flags == 0 || surfaceOwner == NULL) return;
    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_EMPTY
    };
    android_send_event(&event);
    if((update_flags & FLAG_MOUSE_POS) != 0) {
        int width = surfaceOwner->android.width;
        int height = surfaceOwner->android.height;
        _glfw.android.xcursor = cursor_unscaled.x * width;
        _glfw.android.ycursor = cursor_unscaled.y *  height;
        _glfwInputCursorPos(surfaceOwner, _glfw.android.xcursor, _glfw.android.ycursor);
    }
    update_flags = 0;
}

static void applySizeLimits(_GLFWwindow* window, int* width, int* height)
{
    if (window->numer != GLFW_DONT_CARE && window->denom != GLFW_DONT_CARE)
    {
        const float ratio = (float) window->numer / (float) window->denom;
        *height = (int) (*width / ratio);
    }

    if (window->minwidth != GLFW_DONT_CARE)
        *width = _glfw_max(*width, window->minwidth);
    else if (window->maxwidth != GLFW_DONT_CARE)
        *width = _glfw_min(*width, window->maxwidth);

    if (window->minheight != GLFW_DONT_CARE)
        *height = _glfw_min(*height, window->minheight);
    else if (window->maxheight != GLFW_DONT_CARE)
        *height = _glfw_max(*height, window->maxheight);
}

static void fitToMonitor(_GLFWwindow* window)
{
    GLFWvidmode mode;
    _glfwGetVideoModeAndroid(window->monitor, &mode);
    _glfwGetMonitorPosAndroid(window->monitor,
                           &window->android.xpos,
                           &window->android.ypos);
    window->android.width = mode.width;
    window->android.height = mode.height;
}

static void acquireMonitor(_GLFWwindow* window)
{
    _glfwInputMonitorWindow(window->monitor, window);
}

static void releaseMonitor(_GLFWwindow* window)
{
    if (window->monitor->window != window)
        return;

    _glfwInputMonitorWindow(window->monitor, NULL);
}

static int createNativeWindow(_GLFWwindow* window,
                              const _GLFWwndconfig* wndconfig,
                              const _GLFWfbconfig* fbconfig)
{
    if(surfaceOwner == NULL) {
        _glfw.android.focusedWindow = surfaceOwner = window;
    }
    if (window->monitor)
        fitToMonitor(window);
    else
    {
        if (wndconfig->xpos == GLFW_ANY_POSITION && wndconfig->ypos == GLFW_ANY_POSITION)
        {
            window->android.xpos = 0;
            window->android.ypos = 0;
        }
        else
        {
            window->android.xpos = wndconfig->xpos;
            window->android.ypos = wndconfig->ypos;
        }

        window->android.width = wndconfig->width;
        window->android.height = wndconfig->height;
    }

    window->android.visible = wndconfig->visible;
    window->android.decorated = wndconfig->decorated;
    window->android.maximized = wndconfig->maximized;
    window->android.floating = wndconfig->floating;
    window->android.transparent = fbconfig->transparent;
    window->android.opacity = 1.f;

    return GLFW_TRUE;
}

GLFWbool android_init_window(void) {
    return pipe(event_pipe) == 0;
}

void android_destroy_window(void) {
    close(event_pipe[0]);
    close(event_pipe[1]);
    event_pipe[0] = event_pipe[1] = -1;
    // The surface callbacks can still arrive during activity shutdown.
    // Keep the process-global synchronization objects valid until process exit.
}

//////////////////////////////////////////////////////////////////////////
//////                       GLFW platform API                      //////
//////////////////////////////////////////////////////////////////////////

// Only the presentation window gets a limiter. Preserve GLFW's EGL function,
// including its current-context checks, Android surface switch and real swap.
static void (*swapEGL)(_GLFWwindow *);
static bool stockPacing;
static int64_t retrySurfaceAt;
static VpFramePacer pacer;
static unsigned failedBinds;
static VpFrameStats frameStats;
static VpTimestampProbe timestamps;
static VpFenceProbe fenceProbe;

static int64_t monotonicNs(void)
{
    struct timespec time;
    clock_gettime(CLOCK_MONOTONIC, &time);
    return (int64_t)time.tv_sec * 1000000000 + time.tv_nsec;
}

static int64_t threadCpuNs(void)
{
    struct timespec time;
    if (clock_gettime(CLOCK_THREAD_CPUTIME_ID, &time)) return -1;
    return (int64_t)time.tv_sec * 1000000000 + time.tv_nsec;
}

static void reportFrames(VpFrameStats *s)
{
    long tid = (long)syscall(SYS_gettid);
    int64_t cpu = threadCpuNs();
    qsort(s->intervals, s->count, sizeof(s->intervals[0]), vpCompareInterval);
    qsort(s->swaps, s->count, sizeof(s->swaps[0]), vpCompareInterval);
    qsort(s->work, s->count, sizeof(s->work[0]), vpCompareInterval);
    char tail[32] = "unavailable", lo[32] = "unavailable", hi[32] = "unavailable";
    char cpuMs[32] = "unavailable";
    if (s->renderTid == tid && s->cpuStart >= 0 && cpu >= s->cpuStart)
        snprintf(cpuMs, sizeof(cpuMs), "%.3f", (cpu - s->cpuStart) / 1e6);
    if (s->gpuSamples)
        snprintf(tail, sizeof(tail), "%.3f", s->gpuTailNs / 1e6 / s->gpuSamples);
    if (s->fenceSamples) {
        snprintf(lo, sizeof(lo), "%.3f", s->fenceLowerNs / 1e6 / s->fenceSamples);
        snprintf(hi, sizeof(hi), "%.3f", s->fenceUpperNs / 1e6 / s->fenceSamples);
    }
    printf("VintagePort frames mode=%s frames=%u seconds=%.3f fps=%.2f p95Ms=%.3f p99Ms=%.3f "
           "overBudget=%u over25ms=%u under10ms=%u swapMs=%.3f pacingMs=%.3f rebinds=%u gpuTailMs=%s gpuSamples=%u "
           "maxMs=%.3f over50ms=%u over100ms=%u swapP95Ms=%.3f swapP99Ms=%.3f swapMaxMs=%.3f "
           "swapOver8ms=%u workMs=%.3f workP95Ms=%.3f workP99Ms=%.3f workMaxMs=%.3f "
           "swapHitches=%u workHitches=%u pacingHitches=%u submitWaits=%u submitWaitMs=%.3f "
           "gpuProbe=%s gpuFenceSamples=%u gpuPendingAtReturn=%u gpuPendingNextSwap=%u "
           "gpuSlowSwapSamples=%u gpuPendingSlowSwap=%u "
           "gpuFenceLowerMs=%s gpuFenceUpperMs=%s gpuFenceExpired=%u gpuFenceErrors=%u "
           "renderTid=%ld renderCpuMs=%s uptimeMs=%" PRId64 "\n",
           stockPacing ? "stock" : "60", s->count, (s->last - s->start) / 1e9,
           s->count * 1e9 / (s->last - s->start), vpPercentileMs(s->intervals, s->count, 95),
           vpPercentileMs(s->intervals, s->count, 99), s->overBudget, s->over25ms, s->under10ms,
           s->swapNs / 1e6 / s->count, s->waitNs / 1e6 / s->count, s->rebinds, tail, s->gpuSamples,
           s->intervals[s->count - 1] / 1e6, s->over50ms, s->over100ms,
           vpPercentileMs(s->swaps, s->count, 95), vpPercentileMs(s->swaps, s->count, 99),
           s->swaps[s->count - 1] / 1e6, s->swapOver8ms, s->workNs / 1e6 / s->count,
           vpPercentileMs(s->work, s->count, 95), vpPercentileMs(s->work, s->count, 99),
           s->work[s->count - 1] / 1e6, s->swapHitches, s->workHitches, s->pacingHitches,
           s->submitWaits, s->submitWaitNs / 1e6 / s->count,
           timestamps.next ? "egl" : fenceProbe.create ? "fence" : "unavailable",
           s->fenceSamples, s->fencePendingReturn, s->fencePendingNext,
           s->fenceSlowSamples, s->fenceSlowPending, lo, hi,
           s->fenceExpired, s->fenceErrors, tid, cpuMs, s->last / 1000000);
    printf("VintagePort present uptimeMs=%" PRId64 " peakSwapEndMs=%" PRId64 " longestSlowRun=%u "
           "normalFrames=%u normalWorkUs=%" PRId64 " normalBatches=%" PRIu64 " normalIndices=%" PRIu64 " normalFallback=%" PRIu64 " "
           "slowFrames=%u slowWorkUs=%" PRId64 " slowBatches=%" PRIu64 " slowIndices=%" PRIu64 " slowFallback=%" PRIu64 "\n",
           s->last / 1000000, s->peakSwapEndNs / 1000000, s->longestSlowRun,
           s->count - s->swapOver8ms, (s->workNs - s->slowWorkNs) / 1000,
           s->normalLoad.batches, s->normalLoad.indices, s->normalLoad.fallback,
           s->swapOver8ms, s->slowWorkNs / 1000, s->slowLoad.batches, s->slowLoad.indices, s->slowLoad.fallback);
    vpResetFrameStats(s, s->last);
    s->renderTid = tid;
    s->cpuStart = cpu;
}

static int64_t sleepUntil(int64_t deadline)
{
    int64_t now = monotonicNs();
    if (deadline - now <= 250000) return 0;
    struct timespec target = { .tv_sec = deadline / 1000000000,
                               .tv_nsec = deadline % 1000000000 };
    while (clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, &target, NULL) == EINTR) {}
    return monotonicNs() - now;
}

static bool hasWindowSurface(_GLFWwindow *window)
{
    return window->android.mode == GLFW_ANDROID_WINDOW_MODE_SURFACE &&
           window->context.egl.surface != EGL_NO_SURFACE && !surfaceDestroyed;
}

static void swapPresentation(_GLFWwindow *window)
{
    int64_t submitWait = 0, submitTarget = 0;
    if (hasWindowSurface(window) && !surfaceGeometryDirty) {
        if (!stockPacing) submitTarget = vpSubmitTarget(&pacer);
        if (submitTarget) submitWait = sleepUntil(submitTarget);
        if (hasWindowSurface(window) && !surfaceGeometryDirty) {
            vpProbeFrame(&timestamps, &frameStats, _glfw.egl.display, window->context.egl.surface);
            if (!timestamps.next)
                vpFenceBeforeSwap(&fenceProbe, &frameStats, window->context.egl.handle, monotonicNs);
        }
    }

#ifdef VP_TERRAIN_DRAW
    VpDrawLoad load = vpTakeDrawLoad(window);
#endif
    int64_t before = monotonicNs();
    swapEGL(window);
    int64_t end = monotonicNs();
    bool visible = hasWindowSurface(window);
    if (visible) {
        vpPollFence(&fenceProbe, &frameStats, end - before, monotonicNs);
        if (!frameStats.last) {
            frameStats.cpuStart = threadCpuNs();
            frameStats.renderTid = (long)syscall(SYS_gettid);
        } else if (submitWait) {
            frameStats.submitWaits++;
            frameStats.submitWaitNs += submitWait;
        }
#ifdef VP_TERRAIN_DRAW
        vpRecordDrawLoad(&frameStats, load, end - before);
#endif
        if (vpRecordFrame(&frameStats, end, end - before, pacer.waitNs + submitWait))
            reportFrames(&frameStats);
        if (stockPacing) return;
    } else if (window->android.mode == GLFW_ANDROID_WINDOW_MODE_SURFACE) {
        // The UI requested teardown during the swap. Let it finish promptly.
        return;
    }

    // EGL has already acknowledged any surface teardown. A pbuffer has no
    // display backpressure, so limit it to 20 Hz while letting the game tick.
    int64_t target = vpPostTarget(&pacer, end, end - before, visible,
                                  vpFenceBacklogged(&fenceProbe), submitTarget != 0);
    pacer.waitNs = target ? sleepUntil(target) : 0;
}

static void releaseBoundWindow(void)
{
    pthread_mutex_lock(&nwMutex);
    ANativeWindow *old = boundWindow;
    boundWindow = NULL;
    pthread_cond_broadcast(&nwCond);
    pthread_mutex_unlock(&nwMutex);
    if (old) ANativeWindow_release(old);
}

GLFWbool _glfwCreateWindowAndroid(_GLFWwindow* window,
                               const _GLFWwndconfig* wndconfig,
                               const _GLFWctxconfig* ctxconfig,
                               const _GLFWfbconfig* fbconfig)
{
    if (!createNativeWindow(window, wndconfig, fbconfig))
        return GLFW_FALSE;

    if (ctxconfig->client != GLFW_NO_API)
    {
        if (ctxconfig->source == GLFW_OSMESA_CONTEXT_API)
        {
            if (!_glfwInitOSMesa())
                return GLFW_FALSE;
            if (!_glfwCreateContextOSMesa(window, ctxconfig, fbconfig))
                return GLFW_FALSE;
        }
        else if (ctxconfig->source == GLFW_EGL_CONTEXT_API ||
                ctxconfig->source == GLFW_NATIVE_CONTEXT_API)
        {
            if (!_glfwInitEGL())
                return GLFW_FALSE;
            if (!_glfwCreateContextEGL(window, ctxconfig, fbconfig))
                return GLFW_FALSE;
#ifdef VP_TERRAIN_DRAW
            vpInstallDrawHooks(window);
#endif
            if (window == surfaceOwner) {
                const char *stock = getenv("VINTAGEPORT_STOCK_PACING");
                stockPacing = stock && !strcmp(stock, "1");
                retrySurfaceAt = failedBinds = 0;
                swapEGL = window->context.swapBuffers;
                window->context.swapBuffers = swapPresentation;
            }
        }

        if (!_glfwRefreshContextAttribs(window, ctxconfig))
            return GLFW_FALSE;
    }

    if (wndconfig->mousePassthrough)
        _glfwSetWindowMousePassthroughAndroid(window, GLFW_TRUE);

    if (window->monitor)
    {
        _glfwShowWindowAndroid(window);
        _glfwFocusWindowAndroid(window);
        acquireMonitor(window);

        if (wndconfig->centerCursor)
            _glfwCenterCursorInContentArea(window);
    }
    else
    {
        if (wndconfig->visible)
        {
            _glfwShowWindowAndroid(window);
            if (wndconfig->focused)
                _glfwFocusWindowAndroid(window);
        }
    }

    return GLFW_TRUE;
}

void _glfwDestroyWindowAndroid(_GLFWwindow* window)
{
    if (window->monitor)
        releaseMonitor(window);

    if (_glfw.android.focusedWindow == window)
        _glfw.android.focusedWindow = NULL;

    if (window == surfaceOwner) vpResetFence(&fenceProbe);
    if (window->context.destroy)
        window->context.destroy(window);
    if (window == surfaceOwner) {
        releaseBoundWindow();
        surfaceOwner = NULL;
    }
}

void _glfwSetWindowTitleAndroid(_GLFWwindow* window, const char* title)
{
}

void _glfwSetWindowIconAndroid(_GLFWwindow* window, int count, const GLFWimage* images)
{
}

void _glfwSetWindowMonitorAndroid(_GLFWwindow* window,
                               _GLFWmonitor* monitor,
                               int xpos, int ypos,
                               int width, int height,
                               int refreshRate)
{
    if (window->monitor == monitor)
    {
        if (!monitor)
        {
            _glfwSetWindowPosAndroid(window, xpos, ypos);
            _glfwSetWindowSizeAndroid(window, width, height);
        }

        return;
    }

    if (window->monitor)
        releaseMonitor(window);

    _glfwInputWindowMonitor(window, monitor);

    if (window->monitor)
    {
        window->android.visible = GLFW_TRUE;
        acquireMonitor(window);
        fitToMonitor(window);
    }
    else
    {
        _glfwSetWindowPosAndroid(window, xpos, ypos);
        _glfwSetWindowSizeAndroid(window, width, height);
    }
}

void _glfwGetWindowPosAndroid(_GLFWwindow* window, int* xpos, int* ypos)
{
    if (xpos)
        *xpos = window->android.xpos;
    if (ypos)
        *ypos = window->android.ypos;
}

void _glfwSetWindowPosAndroid(_GLFWwindow* window, int xpos, int ypos)
{
    if (window->monitor)
        return;

    if (window->android.xpos != xpos || window->android.ypos != ypos)
    {
        window->android.xpos = xpos;
        window->android.ypos = ypos;
        _glfwInputWindowPos(window, xpos, ypos);
    }
}

void _glfwGetWindowSizeAndroid(_GLFWwindow* window, int* width, int* height)
{
    if (width)
        *width = window->android.width;
    if (height)
        *height = window->android.height;
}

// Android owns the physical framebuffer size even for fullscreen windows.
// Callbacks run on the render thread, outside the native-window mutex.
static void notifyNativeSize(_GLFWwindow* window, int width, int height)
{
    if (window->android.width != width || window->android.height != height)
    {
        window->android.width = width;
        window->android.height = height;
        _glfwInputFramebufferSize(window, width, height);
        _glfwInputWindowDamage(window);
        _glfwInputWindowSize(window, width, height);
    }
}

void _glfwSetWindowSizeAndroid(_GLFWwindow* window, int width, int height)
{
    if (!window->monitor) notifyNativeSize(window, width, height);
}

void _glfwSetWindowSizeLimitsAndroid(_GLFWwindow* window,
                                  int minwidth, int minheight,
                                  int maxwidth, int maxheight)
{
    int width = window->android.width;
    int height = window->android.height;
    applySizeLimits(window, &width, &height);
    _glfwSetWindowSizeAndroid(window, width, height);
}

void _glfwSetWindowAspectRatioAndroid(_GLFWwindow* window, int n, int d)
{
    int width = window->android.width;
    int height = window->android.height;
    applySizeLimits(window, &width, &height);
    _glfwSetWindowSizeAndroid(window, width, height);
}

void _glfwGetFramebufferSizeAndroid(_GLFWwindow* window, int* width, int* height)
{
    if (width)
        *width = window->android.width;
    if (height)
        *height = window->android.height;
}

void _glfwGetWindowFrameSizeAndroid(_GLFWwindow* window,
                                 int* left, int* top,
                                 int* right, int* bottom)
{
    if (window->android.decorated && !window->monitor)
    {
        if (left)
            *left = 1;
        if (top)
            *top = 10;
        if (right)
            *right = 1;
        if (bottom)
            *bottom = 1;
    }
    else
    {
        if (left)
            *left = 0;
        if (top)
            *top = 0;
        if (right)
            *right = 0;
        if (bottom)
            *bottom = 0;
    }
}

void _glfwGetWindowContentScaleAndroid(_GLFWwindow* window, float* xscale, float* yscale)
{
    if (xscale)
        *xscale = 1.f;
    if (yscale)
        *yscale = 1.f;
}

void _glfwIconifyWindowAndroid(_GLFWwindow* window)
{
    if (_glfw.android.focusedWindow == window)
    {
        _glfw.android.focusedWindow = NULL;
        _glfwInputWindowFocus(window, GLFW_FALSE);
    }

    if (!window->android.iconified)
    {
        window->android.iconified = GLFW_TRUE;
        _glfwInputWindowIconify(window, GLFW_TRUE);

        if (window->monitor)
            releaseMonitor(window);
    }
}

void _glfwRestoreWindowAndroid(_GLFWwindow* window)
{
    if (window->android.iconified)
    {
        window->android.iconified = GLFW_FALSE;
        _glfwInputWindowIconify(window, GLFW_FALSE);

        if (window->monitor)
            acquireMonitor(window);
    }
    else if (window->android.maximized)
    {
        window->android.maximized = GLFW_FALSE;
        _glfwInputWindowMaximize(window, GLFW_FALSE);
    }
}

void _glfwMaximizeWindowAndroid(_GLFWwindow* window)
{
    if (!window->android.maximized)
    {
        window->android.maximized = GLFW_TRUE;
        _glfwInputWindowMaximize(window, GLFW_TRUE);
    }
}

GLFWbool _glfwWindowMaximizedAndroid(_GLFWwindow* window)
{
    return GLFW_TRUE;
}

GLFWbool _glfwWindowHoveredAndroid(_GLFWwindow* window)
{
    return GLFW_TRUE;
}

GLFWbool _glfwFramebufferTransparentAndroid(_GLFWwindow* window)
{
    return window->android.transparent;
}

void _glfwSetWindowResizableAndroid(_GLFWwindow* window, GLFWbool enabled)
{
    window->android.resizable = enabled;
}

void _glfwSetWindowDecoratedAndroid(_GLFWwindow* window, GLFWbool enabled)
{
    window->android.decorated = enabled;
}

void _glfwSetWindowFloatingAndroid(_GLFWwindow* window, GLFWbool enabled)
{
    window->android.floating = enabled;
}

void _glfwSetWindowMousePassthroughAndroid(_GLFWwindow* window, GLFWbool enabled)
{
}

float _glfwGetWindowOpacityAndroid(_GLFWwindow* window)
{
    return window->android.opacity;
}

void _glfwSetWindowOpacityAndroid(_GLFWwindow* window, float opacity)
{
    window->android.opacity = opacity;
}

void _glfwSetRawMouseMotionAndroid(_GLFWwindow *window, GLFWbool enabled)
{
}

GLFWbool _glfwRawMouseMotionSupportedAndroid(void)
{
    return GLFW_TRUE;
}

void _glfwShowWindowAndroid(_GLFWwindow* window)
{
    window->android.visible = GLFW_TRUE;
}

void _glfwRequestWindowAttentionAndroid(_GLFWwindow* window)
{
}

void _glfwHideWindowAndroid(_GLFWwindow* window)
{
    if (_glfw.android.focusedWindow == window)
    {
        _glfw.android.focusedWindow = NULL;
        _glfwInputWindowFocus(window, GLFW_FALSE);
    }

    window->android.visible = GLFW_FALSE;
}

void _glfwFocusWindowAndroid(_GLFWwindow* window)
{
    _GLFWwindow* previous;

    if (_glfw.android.focusedWindow == window)
        return;

    if (!window->android.visible)
        return;

    previous = _glfw.android.focusedWindow;
    _glfw.android.focusedWindow = window;

    if (previous)
    {
        _glfwInputWindowFocus(previous, GLFW_FALSE);
        if (previous->monitor && previous->autoIconify)
            _glfwIconifyWindowAndroid(previous);
    }

    _glfwInputWindowFocus(window, GLFW_TRUE);
}

GLFWbool _glfwWindowFocusedAndroid(_GLFWwindow* window)
{
    return _glfw.android.focusedWindow == window;
}

GLFWbool _glfwWindowIconifiedAndroid(_GLFWwindow* window)
{
    return window->android.iconified;
}

GLFWbool _glfwWindowVisibleAndroid(_GLFWwindow* window)
{
    return window->android.visible;
}

void _glfwPollEventsAndroid(void)
{
    process_flag_bits();
    android_pump_all_events(0);
}

void _glfwWaitEventsAndroid(void)
{
    process_flag_bits();
    android_pump_event();
    android_pump_all_events(0);
}

void _glfwWaitEventsTimeoutAndroid(double timeout)
{
    process_flag_bits();
    android_pump_all_events((int) (timeout * 1000.0));
}

void _glfwPostEmptyEventAndroid(void)
{
    input_event_t event;
    event.type = GLFW_ANDROID_EVENT_TYPE_EMPTY;
    android_send_event(&event);
}

void _glfwGetCursorPosAndroid(_GLFWwindow* window, double* xpos, double* ypos)
{
    if (xpos)
        *xpos = _glfw.android.xcursor;
    if (ypos)
        *ypos = _glfw.android.ycursor;
}

void _glfwSetCursorPosAndroid(_GLFWwindow* window, double x, double y)
{
    ensure_comm_connected();
    double scaled_cursor_x = x / window->android.width;
    double scaled_cursor_y = y / window->android.height;
    (*jni_tl.env)->CallStaticVoidMethod(jni_tl.env, jni.glfw_class,
                                        jni.method_receiveCursorPos,
                                        scaled_cursor_x, scaled_cursor_y);

    cursor_unscaled.x = scaled_cursor_x;
    cursor_unscaled.y = scaled_cursor_y;
    update_flags |= FLAG_MOUSE_POS;
}

void _glfwSetCursorModeAndroid(_GLFWwindow* window, int mode)
{
    mouseGrabbed = mode == GLFW_CURSOR_DISABLED;
    ensure_comm_connected();
    (*jni_tl.env)->CallStaticVoidMethod(jni_tl.env, jni.glfw_class,
                                        jni.method_receiveGrabState,
                                        mode == GLFW_CURSOR_DISABLED);
}

GLFWbool _glfwCreateCursorAndroid(_GLFWcursor* cursor,
                               const GLFWimage* image,
                               int xhot, int yhot)
{
    cursor->android.cursorRef = NULL;
    ensure_comm_connected();
    jobject imageBuffer = (*jni_tl.env)->NewDirectByteBuffer(jni_tl.env, image->pixels, image->width * image->height * 4);
    if((*jni_tl.env)->ExceptionCheck(jni_tl.env)) {
        (*jni_tl.env)->ExceptionClear(jni_tl.env);
        return GLFW_FALSE;
    }
    jobject cursorRef = (*jni_tl.env)->CallStaticObjectMethod(jni_tl.env, jni.glfw_class, jni.method_loadCursor,
                                                            imageBuffer, image->width, image->height, xhot, yhot);
    if(cursorRef == NULL) return GLFW_FALSE;
    jobject globalRef = (*jni_tl.env)->NewGlobalRef(jni_tl.env, cursorRef);
    if(globalRef == NULL) {
        (*jni_tl.env)->ExceptionClear(jni_tl.env);
        return GLFW_FALSE;
    }
    cursor->android.cursorRef = globalRef;
    return GLFW_TRUE;
}

GLFWbool _glfwCreateStandardCursorAndroid(_GLFWcursor* cursor, int shape)
{
    cursor->android.cursorRef = NULL;
    return GLFW_TRUE;
}

void _glfwDestroyCursorAndroid(_GLFWcursor* cursor)
{
    ensure_comm_connected();
    jobject cursorRef = cursor->android.cursorRef;
    if(cursorRef != NULL) {
        (*jni_tl.env)->DeleteGlobalRef(jni_tl.env, cursorRef);
    }
}

void _glfwSetCursorAndroid(_GLFWwindow* window, _GLFWcursor* cursor)
{
    ensure_comm_connected();
    jobject cursorRef = cursor->android.cursorRef;
    (*jni_tl.env)->CallStaticVoidMethod(jni_tl.env, jni.glfw_class, jni.method_useCursor, cursorRef);
}

void _glfwSetClipboardStringAndroid(const char* string)
{
    char* copy = _glfw_strdup(string);
    _glfw_free(_glfw.android.clipboardString);
    _glfw.android.clipboardString = copy;
}

const char* _glfwGetClipboardStringAndroid(void)
{
    return _glfw.android.clipboardString;
}

EGLenum _glfwGetEGLPlatformAndroid(EGLint** attribs)
{
    return 0;
}

EGLNativeDisplayType _glfwGetEGLNativeDisplayAndroid(void)
{
    return 0;
}

EGLNativeWindowType _glfwGetEGLNativeWindowAndroid(_GLFWwindow* window)
{
    return 0;
}

// Select a new EGLSurface
EGLSurface _glfwManageEglSurfaceAndroid(_GLFWwindow* window) {
    ANativeWindow *target = NULL, *retired = NULL;
    bool replace = false;
    if (window == surfaceOwner) {
        pthread_mutex_lock(&nwMutex);
        if (surfaceGeometryDirty) {
            retrySurfaceAt = failedBinds = 0;
        } else if (failedBinds && (!retrySurfaceAt || monotonicNs() < retrySurfaceAt)) {
            // Explicit MakeCurrent calls must respect the same backoff as swaps.
            pthread_mutex_unlock(&nwMutex);
            return window->context.egl.surface;
        }
        target = nativeWindow;
        if (target && target != boundWindow) {
            // Keep the old reference until its EGL surface has been destroyed.
            ANativeWindow_acquire(target);
            retired = boundWindow;
            boundWindow = target;
            replace = true;
        }
        if (replace || !target) surfaceGeometryDirty = false;
        pthread_mutex_unlock(&nwMutex);
    }
    int wantedMode = target ? GLFW_ANDROID_WINDOW_MODE_SURFACE : GLFW_ANDROID_WINDOW_MODE_PBUFFER;
    if (!replace && window->android.mode == wantedMode && window->context.egl.surface != EGL_NO_SURFACE)
        return window->context.egl.surface;

    int32_t width = target ? ANativeWindow_getWidth(target) : 0;
    int32_t height = target ? ANativeWindow_getHeight(target) : 0;
    if (width > 0 && height > 0) notifyNativeSize(window, width, height);
    EGLSurface oldSurface = window->context.egl.surface;
    bool keepPbuffer = target && window->android.mode == GLFW_ANDROID_WINDOW_MODE_PBUFFER &&
                       oldSurface != EGL_NO_SURFACE;
    if (window == surfaceOwner) vpResetFence(&fenceProbe);
    eglMakeCurrent(_glfw.egl.display, EGL_NO_SURFACE, EGL_NO_SURFACE, EGL_NO_CONTEXT);
    if (oldSurface != EGL_NO_SURFACE && !keepPbuffer)
        eglDestroySurface(_glfw.egl.display, oldSurface);
    if (retired) ANativeWindow_release(retired);
    if (window == surfaceOwner) {
        if (!target) releaseBoundWindow();
        timestamps = (VpTimestampProbe){0};
        if (!keepPbuffer) pacer = (VpFramePacer){0};
    }

    EGLDisplay  display = _glfw.egl.display;
    EGLConfig  config = window->context.egl.config;
    EGLSurface newSurface = EGL_NO_SURFACE;
    if (target) {
        EGLint visualId = WINDOW_FORMAT_RGBX_8888;
        eglGetConfigAttrib(display, config, EGL_NATIVE_VISUAL_ID, &visualId);
        if (width > 0 && height > 0) {
            ANativeWindow_setBuffersGeometry(target, width, height, visualId);
            newSurface = eglCreateWindowSurface(display, config, target, NULL);
        }
        if (newSurface != EGL_NO_SURFACE) {
            if (keepPbuffer) eglDestroySurface(display, oldSurface);
            if (window->android.mode != GLFW_ANDROID_WINDOW_MODE_SURFACE) {
                vpResetFrameStats(&frameStats, 0);
                pacer = (VpFramePacer){0};
            }
            frameStats.rebinds++;
            retrySurfaceAt = failedBinds = 0;
        } else {
            EGLint error = width > 0 && height > 0 ? eglGetError() : EGL_BAD_NATIVE_WINDOW;
            releaseBoundWindow();
            int64_t delay = vpSurfaceRetryDelay(++failedBinds);
            retrySurfaceAt = delay ? monotonicNs() + delay : 0;
            printf("VintagePort window surface failed error=0x%x attempt=%u retryMs=%" PRId64 "\n",
                   error, failedBinds, delay / 1000000);
            wantedMode = GLFW_ANDROID_WINDOW_MODE_PBUFFER;
        }
    }
    if (wantedMode == GLFW_ANDROID_WINDOW_MODE_PBUFFER) {
        const EGLint attribs[] = {
            EGL_WIDTH, window->android.width,
            EGL_HEIGHT, window->android.height,
            EGL_NONE
        };
        newSurface = keepPbuffer ? oldSurface : eglCreatePbufferSurface(display, config, attribs);
        if (window == surfaceOwner) vpResetFrameStats(&frameStats, 0);
    }

    window->android.mode = newSurface == EGL_NO_SURFACE ? GLFW_ANDROID_WINDOW_MODE_UNDEFINED : wantedMode;
    window->context.egl.surface = newSurface;
    return newSurface;
}

// Check if the surface has been changed before attempting to swap buffers
GLFWbool _glfwSwapBuffersAttentionEglAndroid(_GLFWwindow* window) {
    if (window != surfaceOwner)
        return window->android.mode != GLFW_ANDROID_WINDOW_MODE_PBUFFER;
    if (!surfaceGeometryDirty) {
        if (failedBinds) return retrySurfaceAt && monotonicNs() >= retrySurfaceAt;
        return window->android.mode == GLFW_ANDROID_WINDOW_MODE_UNDEFINED;
    }

    // A size callback for the existing surface does not require eglMakeCurrent.
    // Consume it under the same lock as the producer so we cannot drop a resize.
    pthread_mutex_lock(&nwMutex);
    bool resize = window->android.mode == GLFW_ANDROID_WINDOW_MODE_SURFACE &&
                  nativeWindow && nativeWindow == boundWindow;
    int width = 0, height = 0;
    if (resize) {
        surfaceGeometryDirty = false;
        width = ANativeWindow_getWidth(nativeWindow);
        height = ANativeWindow_getHeight(nativeWindow);
    }
    pthread_mutex_unlock(&nwMutex);
    if (resize && width > 0 && height > 0)
        notifyNativeSize(window, width, height);
    return !resize;
}

const char* _glfwGetScancodeNameAndroid(int scancode)
{
    if (scancode > AKEYCODE_MACRO_4)
    {
        _glfwInputError(GLFW_INVALID_VALUE, "Invalid scancode %i", scancode);
        return NULL;
    }

    // TODO: query KeyCharacterMap for the keycode display labels

    return NULL;
}

int _glfwGetKeyScancodeAndroid(int key)
{
    switch (key) {
        case GLFW_KEY_SPACE: return AKEYCODE_SPACE;
        case GLFW_KEY_APOSTROPHE: return AKEYCODE_APOSTROPHE;
        case GLFW_KEY_COMMA: return AKEYCODE_COMMA;
        case GLFW_KEY_MINUS: return AKEYCODE_MINUS;
        case GLFW_KEY_PERIOD: return AKEYCODE_PERIOD;
        case GLFW_KEY_SLASH: return AKEYCODE_SLASH;
        case GLFW_KEY_0: return AKEYCODE_0;
        case GLFW_KEY_1: return AKEYCODE_1;
        case GLFW_KEY_2: return AKEYCODE_2;
        case GLFW_KEY_3: return AKEYCODE_3;
        case GLFW_KEY_4: return AKEYCODE_4;
        case GLFW_KEY_5: return AKEYCODE_5;
        case GLFW_KEY_6: return AKEYCODE_6;
        case GLFW_KEY_7: return AKEYCODE_7;
        case GLFW_KEY_8: return AKEYCODE_8;
        case GLFW_KEY_9: return AKEYCODE_9;
        case GLFW_KEY_SEMICOLON: return AKEYCODE_SEMICOLON;
        case GLFW_KEY_EQUAL: return AKEYCODE_EQUALS;
        case GLFW_KEY_A: return AKEYCODE_A;
        case GLFW_KEY_B: return AKEYCODE_B;
        case GLFW_KEY_C: return AKEYCODE_C;
        case GLFW_KEY_D: return AKEYCODE_D;
        case GLFW_KEY_E: return AKEYCODE_E;
        case GLFW_KEY_F: return AKEYCODE_F;
        case GLFW_KEY_G: return AKEYCODE_G;
        case GLFW_KEY_H: return AKEYCODE_H;
        case GLFW_KEY_I: return AKEYCODE_I;
        case GLFW_KEY_J: return AKEYCODE_J;
        case GLFW_KEY_K: return AKEYCODE_K;
        case GLFW_KEY_L: return AKEYCODE_L;
        case GLFW_KEY_M: return AKEYCODE_M;
        case GLFW_KEY_N: return AKEYCODE_N;
        case GLFW_KEY_O: return AKEYCODE_O;
        case GLFW_KEY_P: return AKEYCODE_P;
        case GLFW_KEY_Q: return AKEYCODE_Q;
        case GLFW_KEY_R: return AKEYCODE_R;
        case GLFW_KEY_S: return AKEYCODE_S;
        case GLFW_KEY_T: return AKEYCODE_T;
        case GLFW_KEY_U: return AKEYCODE_U;
        case GLFW_KEY_V: return AKEYCODE_V;
        case GLFW_KEY_W: return AKEYCODE_W;
        case GLFW_KEY_X: return AKEYCODE_X;
        case GLFW_KEY_Y: return AKEYCODE_Y;
        case GLFW_KEY_Z: return AKEYCODE_Z;
        case GLFW_KEY_LEFT_BRACKET: return AKEYCODE_LEFT_BRACKET;
        case GLFW_KEY_BACKSLASH: return AKEYCODE_BACKSLASH;
        case GLFW_KEY_RIGHT_BRACKET: return AKEYCODE_RIGHT_BRACKET;
        case GLFW_KEY_GRAVE_ACCENT: return AKEYCODE_GRAVE;
        case GLFW_KEY_ESCAPE: return AKEYCODE_ESCAPE;
        case GLFW_KEY_ENTER: return AKEYCODE_ENTER;
        case GLFW_KEY_TAB: return AKEYCODE_TAB;
        case GLFW_KEY_BACKSPACE: return AKEYCODE_DEL;
        case GLFW_KEY_INSERT: return AKEYCODE_INSERT;
        case GLFW_KEY_DELETE: return AKEYCODE_FORWARD_DEL;
        case GLFW_KEY_RIGHT: return AKEYCODE_DPAD_RIGHT;
        case GLFW_KEY_LEFT: return AKEYCODE_DPAD_LEFT;
        case GLFW_KEY_UP: return AKEYCODE_DPAD_UP;
        case GLFW_KEY_DOWN: return AKEYCODE_DPAD_DOWN;
        case GLFW_KEY_PAGE_UP: return AKEYCODE_PAGE_UP;
        case GLFW_KEY_PAGE_DOWN: return AKEYCODE_PAGE_DOWN;
        case GLFW_KEY_HOME: return AKEYCODE_MOVE_HOME;
        case GLFW_KEY_END: return AKEYCODE_MOVE_END;
        case GLFW_KEY_CAPS_LOCK: return AKEYCODE_CAPS_LOCK;
        case GLFW_KEY_SCROLL_LOCK: return AKEYCODE_SCROLL_LOCK;
        case GLFW_KEY_NUM_LOCK: return AKEYCODE_NUM_LOCK;
        case GLFW_KEY_PRINT_SCREEN: return AKEYCODE_SYSRQ;
        case GLFW_KEY_PAUSE: return AKEYCODE_BREAK;
        case GLFW_KEY_F1: return AKEYCODE_F1;
        case GLFW_KEY_F2: return AKEYCODE_F2;
        case GLFW_KEY_F3: return AKEYCODE_F3;
        case GLFW_KEY_F4: return AKEYCODE_F4;
        case GLFW_KEY_F5: return AKEYCODE_F5;
        case GLFW_KEY_F6: return AKEYCODE_F6;
        case GLFW_KEY_F7: return AKEYCODE_F7;
        case GLFW_KEY_F8: return AKEYCODE_F8;
        case GLFW_KEY_F9: return AKEYCODE_F9;
        case GLFW_KEY_F10: return AKEYCODE_F10;
        case GLFW_KEY_F11: return AKEYCODE_F11;
        case GLFW_KEY_F12: return AKEYCODE_F12;
        case GLFW_KEY_KP_0: return AKEYCODE_NUMPAD_0;
        case GLFW_KEY_KP_1: return AKEYCODE_NUMPAD_1;
        case GLFW_KEY_KP_2: return AKEYCODE_NUMPAD_2;
        case GLFW_KEY_KP_3: return AKEYCODE_NUMPAD_3;
        case GLFW_KEY_KP_4: return AKEYCODE_NUMPAD_4;
        case GLFW_KEY_KP_5: return AKEYCODE_NUMPAD_5;
        case GLFW_KEY_KP_6: return AKEYCODE_NUMPAD_6;
        case GLFW_KEY_KP_7: return AKEYCODE_NUMPAD_7;
        case GLFW_KEY_KP_8: return AKEYCODE_NUMPAD_8;
        case GLFW_KEY_KP_9: return AKEYCODE_NUMPAD_9;
        case GLFW_KEY_KP_DECIMAL: return AKEYCODE_NUMPAD_DOT;
        case GLFW_KEY_KP_DIVIDE: return AKEYCODE_NUMPAD_DIVIDE;
        case GLFW_KEY_KP_SUBTRACT: return AKEYCODE_NUMPAD_SUBTRACT;
        case GLFW_KEY_KP_ADD: return AKEYCODE_NUMPAD_ADD;
        case GLFW_KEY_KP_ENTER: return AKEYCODE_NUMPAD_ENTER;
        case GLFW_KEY_KP_EQUAL: return AKEYCODE_NUMPAD_EQUALS;
        case GLFW_KEY_LEFT_SHIFT: return AKEYCODE_SHIFT_LEFT;
        case GLFW_KEY_LEFT_CONTROL: return AKEYCODE_CTRL_LEFT;
        case GLFW_KEY_LEFT_ALT: return AKEYCODE_ALT_LEFT;
        case GLFW_KEY_RIGHT_SHIFT: return AKEYCODE_SHIFT_RIGHT;
        case GLFW_KEY_RIGHT_CONTROL: return AKEYCODE_CTRL_RIGHT;
        case GLFW_KEY_RIGHT_ALT: return AKEYCODE_ALT_RIGHT;
        default:
            _glfwInputError(GLFW_INVALID_VALUE, "Invalid or unknown keycode %i", key);
            return -1;
    }
}

void _glfwGetRequiredInstanceExtensionsAndroid(char** extensions)
{
    if (!_glfw.vk.KHR_surface || !_glfw.vk.KHR_android_surface)
        return;
    extensions[0] = "VK_KHR_surface";
    extensions[1] = "VK_KHR_android_surface";
}

GLFWbool _glfwGetPhysicalDevicePresentationSupportAndroid(VkInstance instance,
                                                       VkPhysicalDevice device,
                                                       uint32_t queuefamily)
{
    return GLFW_FALSE;
}

VkResult _glfwCreateWindowSurfaceAndroid(VkInstance instance,
                                      _GLFWwindow* window,
                                      const VkAllocationCallbacks* allocator,
                                      VkSurfaceKHR* surface)
{
    VkResult err;
    VkAndroidSurfaceCreateInfoKHR sci;
    PFN_vkCreateAndroidSurfaceKHR vkCreateAndroidSurfaceKHR;

    vkCreateAndroidSurfaceKHR = (PFN_vkCreateAndroidSurfaceKHR)
            vkGetInstanceProcAddr(instance, "vkCreateAndroidSurfaceKHR");
    if (!vkCreateAndroidSurfaceKHR)
    {
        _glfwInputError(GLFW_API_UNAVAILABLE,
                        "Android: Vulkan instance missing VK_KHR_android_surface extension");
        return VK_ERROR_EXTENSION_NOT_PRESENT;
    }

    memset(&sci, 0, sizeof(sci));
    sci.sType = VK_STRUCTURE_TYPE_ANDROID_SURFACE_CREATE_INFO_KHR;

    //TODO vulkan native window
    sci.window = nativeWindow;

    err = vkCreateAndroidSurfaceKHR(instance, &sci, allocator, surface);
    if (err)
    {
        _glfwInputError(GLFW_PLATFORM_ERROR,
                        "Android: Failed to create Vulkan surface: %s",
                        _glfwGetVulkanResultString(err));
    }

    return err;
}


static void updateNativeWindow(JNIEnv *env, jobject surface) {
    ANativeWindow* window = ANativeWindow_fromSurface(env, surface);
    if(window == NULL) return;
    pthread_mutex_lock(&nwMutex);
    ANativeWindow *old = nativeWindow;
    nativeWindow = window;
    surfaceGeometryDirty = true;
    surfaceDestroyed = false;
    pthread_mutex_unlock(&nwMutex);
    if (old) ANativeWindow_release(old);
    LOGI("Updated native window: %p", window);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_NativeSurfaceListener_nativeSurfaceCreated(JNIEnv *env, jclass clazz,
                                                                         jobject surface) {
    updateNativeWindow(env, surface);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_NativeSurfaceListener_nativeSurfaceChanged(JNIEnv *env, jclass clazz,
                                                                         jobject surface) {
    updateNativeWindow(env, surface);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_NativeSurfaceListener_nativeSurfaceDestroyed(JNIEnv *env,
                                                                           jclass clazz) {
    pthread_mutex_lock(&nwMutex);
    ANativeWindow *old = nativeWindow;
    nativeWindow = NULL;
    surfaceDestroyed = true;
    surfaceGeometryDirty = true;
    // Destruction can arrive before the first frame or after GLFW shutdown.
    while (boundWindow) pthread_cond_wait(&nwCond, &nwMutex);
    pthread_mutex_unlock(&nwMutex);
    if (old) ANativeWindow_release(old);
}


JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_sendMousePosition0__DD(JNIEnv *env, jclass clazz,
                                                          jdouble v1, jdouble v2) {
    cursor_unscaled.x = v1;
    cursor_unscaled.y = v2;
    update_flags |= FLAG_MOUSE_POS;
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_initialize(JNIEnv *env, jclass clazz) {
    (*env)->GetJavaVM(env, &jni.vm);
    jni.glfw_class = (*env)->NewGlobalRef(env, clazz);
    jni.method_receiveGrabState = (*env)->GetStaticMethodID(env, clazz, "receiveGrabState", "(Z)V");
    jni.method_receiveCursorPos = (*env)->GetStaticMethodID(env, clazz, "receiveCursorPos", "(DD)V");
    jni.method_loadCursor = (*env)->GetStaticMethodID(env, clazz, "loadCursor","(Ljava/nio/ByteBuffer;IIII)Lgit/artdeell/dnbootstrap/glfw/GLFWCursor;");
    jni.method_useCursor = (*env)->GetStaticMethodID(env, clazz, "useCursor","(Lgit/artdeell/dnbootstrap/glfw/GLFWCursor;)V");
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_sendKeyEvent(JNIEnv *env, jclass clazz, jint glfw_code,
                                                     jint state, jint mods) {
    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_KEYBOARD_KEY,
            .k.glfw_code = glfw_code,
            .k.code = _glfwGetKeyScancodeAndroid(glfw_code),
            .k.state = state,
            .k.mods = mods
    };
    android_send_event(&event);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_sendRawKeyEvent(JNIEnv *env, jclass clazz,
                                                        jint android_code, jint state, jint mods) {
    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_KEYBOARD_KEY,
            .k.glfw_code = translate_android_key(android_code),
            .k.code = android_code,
            .k.state = state,
            .k.mods = mods
    };
    android_send_event(&event);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_sendMouseEvent(JNIEnv *env, jclass clazz,
                                                       jint glfw_mouse_key, jint state, jint mods) {
    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_MOUSE_BUTTONS,
            .m.button = glfw_mouse_key,
            .m.state = state,
            .m.mods = mods
    };
    android_send_event(&event);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_glfw_GLFW_sendBulkUnicodeEvent(JNIEnv *env, jclass clazz,
                                                             jstring input, jint mods) {
    jsize length = (*env)->GetStringLength(env, input);
    jchar* codepoints = malloc(length * sizeof(codepoints));
    (*env)->GetStringRegion(env, input, 0, length, codepoints);

    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_UNICODE_CHARS,
            .u.length = length,
            .u.mods = mods,
            .u.codepoints = codepoints
    };
    android_send_event(&event);
}

// TouchController bridge. The Android layer only transports raw pointers; the
// Vintage Story core mod owns every widget, action and contextual visibility rule.
static void vs_touch_queue_event(int32_t type, int32_t pointerId, float x, float y,
                                 int32_t width, int32_t height) {
    pthread_mutex_lock(&touchMutex);
    if(touchQueueCount == VS_TOUCH_QUEUE_CAPACITY) {
        touchQueueHead = (touchQueueHead + 1) % VS_TOUCH_QUEUE_CAPACITY;
        touchQueueCount--;
    }
    uint32_t index = (touchQueueHead + touchQueueCount) % VS_TOUCH_QUEUE_CAPACITY;
    touchQueue[index] = (vs_touch_event_t) {
            .type = type,
            .pointerId = pointerId,
            .x = x,
            .y = y,
            .width = width,
            .height = height
    };
    touchQueueCount++;
    pthread_mutex_unlock(&touchMutex);
}

static void vs_touch_cursor(double x, double y, bool relative) {
    if(relative) {
        cursor_unscaled.x += x;
        cursor_unscaled.y += y;
    }else {
        cursor_unscaled.x = x;
        cursor_unscaled.y = y;
    }
    if(!mouseGrabbed) {
        if(cursor_unscaled.x < 0) cursor_unscaled.x = 0;
        else if(cursor_unscaled.x > 1) cursor_unscaled.x = 1;
        if(cursor_unscaled.y < 0) cursor_unscaled.y = 0;
        else if(cursor_unscaled.y > 1) cursor_unscaled.y = 1;
    }
    update_flags |= FLAG_MOUSE_POS;
    ensure_comm_connected();
    (*jni_tl.env)->CallStaticVoidMethod(jni_tl.env, jni.glfw_class,
                                        jni.method_receiveCursorPos,
                                        cursor_unscaled.x, cursor_unscaled.y);
}

static void vs_touch_mouse_button(int button, int state) {
    ensure_comm_connected();
    Java_git_artdeell_dnbootstrap_glfw_GLFW_sendMouseEvent(
            jni_tl.env, jni.glfw_class, button, state, 0);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_input_TouchInputBridge_nativeTouchEvent(
        JNIEnv *env, jclass clazz, jint type, jint pointerId, jfloat x, jfloat y,
        jint width, jint height) {
    if(width <= 0 || height <= 0) return;
    vs_touch_queue_event(type, pointerId, x, y, width, height);
    if(!touchMousePassthrough) return;

    double normalizedX = x / width;
    double normalizedY = y / height;
    if(type == VS_TOUCH_DOWN && mousePointerId == -1) {
        mousePointerId = pointerId;
        mousePointerDown = true;
        vs_touch_cursor(normalizedX, normalizedY, false);
        vs_touch_mouse_button(GLFW_MOUSE_BUTTON_LEFT, GLFW_PRESS);
    }else if(pointerId == mousePointerId) {
        vs_touch_cursor(normalizedX, normalizedY, false);
        if(type == VS_TOUCH_UP || type == VS_TOUCH_CANCEL) {
            if(mousePointerDown) vs_touch_mouse_button(GLFW_MOUSE_BUTTON_LEFT, GLFW_RELEASE);
            mousePointerDown = false;
            mousePointerId = -1;
        }
    }
}

__attribute((used, visibility("default")))
int vsTouchPoll(vs_touch_event_t *out) {
    if(out == NULL) return 0;
    pthread_mutex_lock(&touchMutex);
    if(touchQueueCount == 0) {
        pthread_mutex_unlock(&touchMutex);
        return 0;
    }
    *out = touchQueue[touchQueueHead];
    touchQueueHead = (touchQueueHead + 1) % VS_TOUCH_QUEUE_CAPACITY;
    touchQueueCount--;
    pthread_mutex_unlock(&touchMutex);
    return 1;
}

__attribute((used, visibility("default")))
void vsTouchClear(void) {
    pthread_mutex_lock(&touchMutex);
    touchQueueHead = 0;
    touchQueueCount = 0;
    pthread_mutex_unlock(&touchMutex);
}

__attribute((used, visibility("default")))
void vsTouchSetMousePassthrough(int enabled) {
    touchMousePassthrough = enabled != 0;
    if(!touchMousePassthrough && mousePointerDown) {
        vs_touch_mouse_button(GLFW_MOUSE_BUTTON_LEFT, GLFW_RELEASE);
        mousePointerDown = false;
        mousePointerId = -1;
    }
}

__attribute((used, visibility("default")))
void vsTouchMousePosition(double x, double y, int relative) {
    vs_touch_cursor(x, y, relative != 0);
}

__attribute((used, visibility("default")))
void vsTouchMouseButton(int button, int state) {
    vs_touch_mouse_button(button, state);
}

__attribute((used, visibility("default")))
void vsTouchKey(int key, int state) {
    ensure_comm_connected();
    Java_git_artdeell_dnbootstrap_glfw_GLFW_sendKeyEvent(
            jni_tl.env, jni.glfw_class, key, state, 0);
}

__attribute((used, visibility("default")))
void vsTouchScroll(double x, double y) {
    input_event_t event = {
            .type = GLFW_ANDROID_EVENT_TYPE_SCROLL,
            .s.x = x,
            .s.y = y
    };
    android_send_event(&event);
}

__attribute((used, visibility("default")))
void vsTouchShowKeyboard(void) {
    ensure_comm_connected();
    jclass bridgeClass = (*jni_tl.env)->FindClass(
            jni_tl.env, "git/artdeell/dnbootstrap/input/TouchInputBridge");
    if(bridgeClass == NULL) {
        (*jni_tl.env)->ExceptionClear(jni_tl.env);
        return;
    }
    jmethodID method = (*jni_tl.env)->GetStaticMethodID(
            jni_tl.env, bridgeClass, "showKeyboard", "()V");
    if(method != NULL) {
        (*jni_tl.env)->CallStaticVoidMethod(jni_tl.env, bridgeClass, method);
    }
    if((*jni_tl.env)->ExceptionCheck(jni_tl.env)) {
        (*jni_tl.env)->ExceptionClear(jni_tl.env);
    }
    (*jni_tl.env)->DeleteLocalRef(jni_tl.env, bridgeClass);
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_input_GamepadInput_nativeSetControllerOverlay(
        JNIEnv *env, jclass clazz, jboolean hidden) {
    controllerOverlayHidden = hidden == JNI_TRUE;
}

__attribute((used, visibility("default")))
int vsControllerOverlayHidden(void) {
    return controllerOverlayHidden ? 1 : 0;
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_input_GamepadInput_nativeMove(
        JNIEnv *env, jclass clazz, jdouble dx, jdouble dy) {
    if (event_pipe[1] < 0) return;
    pthread_mutex_lock(&padMotionMutex);
    // Coalesce stick motion if the game is busy, without flooding the pipe from the UI.
    padDx = fmax(-0.15, fmin(0.15, padDx + dx));
    padDy = fmax(-0.15, fmin(0.15, padDy + dy));
    bool enqueue = !padMoveQueued;
    padMoveQueued = true;
    pthread_mutex_unlock(&padMotionMutex);
    if (enqueue) {
        input_event_t event = { .type = GLFW_ANDROID_EVENT_TYPE_PAD_MOVE };
        android_send_event(&event);
    }
}

JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_input_GamepadInput_nativeScroll(
        JNIEnv *env, jclass clazz, jint amount) {
    vsTouchScroll(0, amount);
}
