#ifndef VP_TERRAIN_DRAW_H
#define VP_TERRAIN_DRAW_H

#include <stdint.h>

struct _GLFWwindow;

// Indexed triangle volume is known only on the two validated fast paths.
typedef struct {
    uint64_t batches, indices, fallback;
} VpDrawLoad;

VpDrawLoad vpTakeDrawLoad(struct _GLFWwindow* window);
void vpInstallDrawHooks(struct _GLFWwindow* window);

#endif
