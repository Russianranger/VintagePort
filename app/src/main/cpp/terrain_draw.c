// Keep LTW's shader and state handling. Avoid its temporary index buffer when
// drawing complete GL_TRIANGLES ranges from an already bound index buffer.
#include "internal.h"
#include "terrain_draw.h"

#include <dlfcn.h>
#include <limits.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define GL_TRIANGLES 0x0004
#define GL_UNSIGNED_INT 0x1405
#define GL_ELEMENT_ARRAY_BUFFER_BINDING 0x8895

typedef void (*MultiDraw)(GLenum, const int*, GLenum, const void* const*, int);
typedef void (*Draw)(GLenum, int, GLenum, const void*);
typedef GLFWglproc (*Lookup)(const char*);

typedef struct {
    _GLFWwindow* window;
    unsigned generation;
    MultiDraw stock;
    MultiDraw native;
    Draw draw;
    PFNGLGETINTEGERVPROC getInteger;
    const char* extension;
    VpDrawLoad load;
} DrawApi;

// GLFW creates EGL windows on the main thread with the same backend resolver.
// OpenTK caches its function pointers, and a context can move between threads.
// Invalidate the thread's dispatch even if a recreated window reuses an address.
static Lookup eglLookup;
static unsigned generation;
static __thread DrawApi api;
static GLFWglproc resolveDraw(const char* name);

// LTW may return a generic stub for an unknown extension name. Only use
// the native entry point of the ANGLE instance that owns this exact context.
static MultiDraw nativeDraw(_GLFWwindow* window)
{
    const int angle = glfwExtensionSupported("GL_ANGLE_multi_draw");
    if (!angle && !glfwExtensionSupported("GL_EXT_multi_draw_arrays")) return NULL;
    void* library = dlopen("libEGL_angle.so", RTLD_NOW | RTLD_NOLOAD);
    if (!library) return NULL;
    EGLContext (*current)(void) = dlsym(library, "eglGetCurrentContext");
    Lookup lookup = dlsym(library, "eglGetProcAddress");
    MultiDraw native = NULL;
    if (current && lookup && window->context.egl.handle && current() == window->context.egl.handle) {
        native = (MultiDraw)lookup(angle ? "glMultiDrawElementsANGLE" : "glMultiDrawElementsEXT");
        api.extension = angle ? "ANGLE" : "EXT";
    }
    dlclose(library); // LTW owns the original handle.
    return native;
}

static void loadApi(_GLFWwindow* window, unsigned serial)
{
    api = (DrawApi){ .window = window, .generation = serial };
    // Cached bindings can also be called with an unhooked context current.
    Lookup lookup = window->context.getProcAddress;
    if (lookup != resolveDraw) {
        if (lookup) api.stock = (MultiDraw)lookup("glMultiDrawElements");
        return;
    }
    api.stock = (MultiDraw)eglLookup("glMultiDrawElements");
    api.draw = (Draw)eglLookup("glDrawElements");
    api.getInteger = (PFNGLGETINTEGERVPROC)eglLookup("glGetIntegerv");
    api.native = nativeDraw(window);
    if (api.native == api.stock) api.native = NULL;
}

enum Path { DIRECT, NATIVE, STOCK };

// Drain once at presentation. Context changes replace the thread-local API
// and its partial frame. This adds no GL queries or per-draw clock reads.
VpDrawLoad vpTakeDrawLoad(_GLFWwindow* window)
{
    if (api.window != window) return (VpDrawLoad){0};
    VpDrawLoad result = api.load;
    api.load = (VpDrawLoad){0};
    return result;
}

static void recordDraw(enum Path path, unsigned indices)
{
    ++api.load.batches;
    api.load.indices += indices;
    api.load.fallback += path == STOCK;
    static __thread unsigned long long calls[3];
    static __thread time_t nextReport;
    ++calls[path];
    // Sample the clock only once per 64 batches, including the first call.
    if (((calls[DIRECT] + calls[NATIVE] + calls[STOCK]) & 63) != 1) return;
    struct timespec now;
    if (clock_gettime(CLOCK_MONOTONIC, &now) || now.tv_sec < nextReport) return;
    nextReport = now.tv_sec + 10;
    printf("VintagePort draws cumulative batches direct=%llu native=%llu stock=%llu extension=%s\n",
           calls[DIRECT], calls[NATIVE], calls[STOCK], api.native ? api.extension : "none");
}

static void drawRanges(GLenum mode, const int* counts, GLenum type,
                       const void* const* offsets, int groups)
{
    _GLFWwindow* window = (_GLFWwindow*)glfwGetCurrentContext();
    if (!window) return; // Same no-context behavior as LTW.
    const unsigned serial = __atomic_load_n(&generation, __ATOMIC_RELAXED);
    if (api.window != window || api.generation != serial) loadApi(window, serial);

    if (!api.stock) return; // This context does not expose the function.
    if (mode != GL_TRIANGLES || type != GL_UNSIGNED_INT || groups <= 0 ||
        !counts || !offsets || !api.draw || !api.getInteger) goto fallback;

    int total = 0;
    uintptr_t first = 0, end = 0;
    int contiguous = 1;
    for (int i = 0; i < groups; ++i) {
        const int count = counts[i];
        if (count == 0) continue;
        const uintptr_t offset = (uintptr_t)offsets[i];
        // Joining partial triangles changes primitive boundaries. Also avoid
        // unaligned offsets or overflow of either GLsizei or the byte offset.
        if (count < 0 || count % 3 || count > INT_MAX - total || offset % 4 ||
            offset > INTPTR_MAX || (uintptr_t)count > (INTPTR_MAX - offset) / 4) goto fallback;
        if (!total) first = offset;
        else if (offset != end) contiguous = 0;
        total += count;
        end = offset + (uintptr_t)count * 4;
    }
    if (!total || (!contiguous && !api.native)) goto fallback;

    // An offset of zero is valid. Client-memory pointers must stay with LTW.
    GLint buffer = 0;
    api.getInteger(GL_ELEMENT_ARRAY_BUFFER_BINDING, &buffer);
    if (!buffer) goto fallback;

    if (contiguous) {
        api.draw(mode, total, type, (const void*)first);
        recordDraw(DIRECT, total);
    } else {
        api.native(mode, counts, type, offsets, groups);
        recordDraw(NATIVE, total);
    }
    return;

fallback:
    api.stock(mode, counts, type, offsets, groups);
    recordDraw(STOCK, 0);
}

static GLFWglproc resolveDraw(const char* name)
{
    GLFWglproc original = eglLookup(name);
    if (original && !strcmp(name, "glMultiDrawElements")) return (GLFWglproc)drawRanges;
    return original;
}

void vpInstallDrawHooks(_GLFWwindow* window)
{
    __atomic_add_fetch(&generation, 1, __ATOMIC_RELAXED);
    const char* stock = getenv("VINTAGEPORT_STOCK_DRAWS");
    if (stock && !strcmp(stock, "1")) {
        puts("VintagePort draws stock requested");
        return;
    }
    if (!eglLookup) eglLookup = window->context.getProcAddress;
    if (!eglLookup || eglLookup != window->context.getProcAddress) return;
    window->context.getProcAddress = resolveDraw;
}
