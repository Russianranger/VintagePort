#include "internal.h"
#include "terrain_draw.h"

#include <assert.h>
#include <dlfcn.h>
#include <limits.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { TRIANGLES = 4, UINT = 0x1405, EBO = 0x8895 };
typedef void (*Batch)(GLenum, const int*, GLenum, const void* const*, int);
static _GLFWwindow window;
static int bound = 42, direct, native, stock, missingDraw;
static int drawn;
static const void* start;
static const int* expectedCounts;
static const void* const* expectedOffsets;
static const char* advertised;
const char* nativeName;

GLFWwindow* glfwGetCurrentContext(void) { return (GLFWwindow*)&window; }
int glfwExtensionSupported(const char* name) { return advertised && !strcmp(name, advertised); }

static void query(GLenum name, GLint* value)
{
    assert(name == EBO);
    *value = bound;
}

static void draw(GLenum mode, int count, GLenum type, const void* offset)
{
    assert(mode == TRIANGLES && type == UINT && bound);
    drawn = count;
    start = offset;
    ++direct;
}

static void stockBatch(GLenum mode, const int* counts, GLenum type, const void* const* offsets, int groups)
{
    (void)mode; (void)type; (void)groups;
    assert(counts == expectedCounts && offsets == expectedOffsets);
    ++stock;
}

void nativeBatch(GLenum mode, const int* counts, GLenum type, const void* const* offsets, int groups)
{
    assert(mode == TRIANGLES && type == UINT && bound && groups == 3);
    assert(counts == expectedCounts && offsets == expectedOffsets);
    ++native;
}

static GLFWglproc resolve(const char* name)
{
    if (!strcmp(name, "glMultiDrawElements")) return (GLFWglproc)stockBatch;
    if (!strcmp(name, "glGetIntegerv")) return (GLFWglproc)query;
    if (!strcmp(name, "glDrawElements") && !missingDraw) return (GLFWglproc)draw;
    return NULL;
}

static Batch install(void)
{
    window.context.getProcAddress = resolve;
    vpInstallDrawHooks(&window);
    assert(window.context.getProcAddress("glGetIntegerv") == (GLFWglproc)query);
    assert(!window.context.getProcAddress("glDoesNotExist"));
    return (Batch)window.context.getProcAddress("glMultiDrawElements");
}

int main(void)
{
    int counts[] = {6, 0, 3};
    const void* offsets[] = {NULL, NULL, (void*)24};
    expectedCounts = counts;
    expectedOffsets = offsets;
    setenv("VINTAGEPORT_STOCK_DRAWS", "1", 1);
    assert(install() == stockBatch);
    unsetenv("VINTAGEPORT_STOCK_DRAWS");
    window.context.egl.handle = (EGLContext)1;
    Batch batch = install();
    assert(batch && batch != stockBatch);
    batch(TRIANGLES, counts, UINT, offsets, 3);
    assert(direct == 1 && drawn == 9 && start == NULL);
    offsets[0] = (void*)8;
    batch(TRIANGLES, counts, UINT, offsets, 1);
    assert(direct == 2 && drawn == 6 && start == (void*)8);
    _GLFWwindow other = {0};
    assert(vpTakeDrawLoad(&other).batches == 0);
    VpDrawLoad first = vpTakeDrawLoad(&window);
    assert(first.batches == 2 && first.indices == 15 && first.fallback == 0);
    assert(vpTakeDrawLoad(&window).indices == 0);
    offsets[2] = (void*)64;
    batch(TRIANGLES, counts, UINT, offsets, 3); // Gap and no native extension.
    assert(stock == 1);

    advertised = "GL_ANGLE_multi_draw";
    nativeName = "glMultiDrawElementsANGLE";
    install();
    batch(TRIANGLES, counts, UINT, offsets, 3); // Advertised but no ANGLE library.
    assert(stock == 2);
    void* library = dlopen("libEGL_angle.so", RTLD_NOW);
    assert(library);
    window.context.egl.handle = (EGLContext)2;
    install();
    batch(TRIANGLES, counts, UINT, offsets, 3); // Different EGL context.
    assert(stock == 3);
    window.context.egl.handle = (EGLContext)1;
    install();
    batch(TRIANGLES, counts, UINT, offsets, 3);
    assert(native == 1);
    advertised = "GL_EXT_multi_draw_arrays";
    install();
    batch(TRIANGLES, counts, UINT, offsets, 3); // Missing EXT entry point.
    assert(stock == 4);
    nativeName = "glMultiDrawElementsEXT";
    install();
    batch(TRIANGLES, counts, UINT, offsets, 3);
    assert(native == 2);

    batch(5, counts, UINT, offsets, 3); // Triangle strips must not be joined.
    batch(TRIANGLES, counts, 0x1403, offsets, 3);
    batch(TRIANGLES, counts, UINT, offsets, 0);
    bound = 0;
    batch(TRIANGLES, counts, UINT, offsets, 1); // Client memory.
    bound = 42;
    counts[0] = 4;
    batch(TRIANGLES, counts, UINT, offsets, 3); // Partial triangle.
    counts[0] = -3;
    batch(TRIANGLES, counts, UINT, offsets, 3);
    counts[0] = INT_MAX - 1;
    batch(TRIANGLES, counts, UINT, offsets, 3); // Sum exceeds GLsizei.
    counts[0] = 6;
    offsets[0] = (void*)2;
    batch(TRIANGLES, counts, UINT, offsets, 1);
    offsets[0] = (void*)(INTPTR_MAX - 3);
    batch(TRIANGLES, counts, UINT, offsets, 1); // Address overflow.
    offsets[0] = NULL;
    VpDrawLoad mixed = vpTakeDrawLoad(&window);
    assert(mixed.batches == 10 && mixed.fallback == 9 && mixed.indices == 9);
    missingDraw = 1;
    install();
    batch(TRIANGLES, counts, UINT, offsets, 1); // Previously cached OpenTK pointer.
    assert(stock == 14 && direct == 2 && native == 2);
    VpDrawLoad reloaded = vpTakeDrawLoad(&window);
    assert(reloaded.batches == 1 && reloaded.fallback == 1 && !reloaded.indices);
    missingDraw = 0;
    setenv("VINTAGEPORT_STOCK_DRAWS", "1", 1);
    assert(install() == stockBatch);
    batch(TRIANGLES, counts, UINT, offsets, 1); // Same address, stock context.
    assert(stock == 15 && direct == 2);
    dlclose(library);
    puts("Terrain draw dispatch passed (direct, ANGLE, EXT, stock fallback and opt-out).");
}
