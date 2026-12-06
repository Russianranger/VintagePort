// Minimal host stand-in for the ANGLE library already opened by LTW.
#include "internal.h"
#undef eglGetProcAddress
#include <string.h>

extern void nativeBatch(GLenum, const int*, GLenum, const void* const*, int);
extern const char* nativeName;

EGLContext eglGetCurrentContext(void)
{
    return (EGLContext)1;
}

GLFWglproc eglGetProcAddress(const char* name)
{
    return nativeName && !strcmp(name, nativeName) ? (GLFWglproc)nativeBatch : NULL;
}
