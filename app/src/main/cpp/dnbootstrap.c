#include <jni.h>
#include <android/log.h>
#include <linux/limits.h>
#include <dlfcn.h>
#include <hostfxr.h>
#include <unistd.h>
#include <stdio.h>
#include <pthread.h>
#include <stdbool.h>
#include <stdlib.h>
#include <string.h>
#include <fcntl.h>
#include <errno.h>
#include "libnethost.h"
#include <android/looper.h>
#include "vp_thread_usage.h"
#include "vp_gc_pause.h"

#define LOGI(...) __android_log_print(ANDROID_LOG_INFO, __FILE_NAME__, __VA_ARGS__)
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, __FILE_NAME__, __VA_ARGS__)

//
// Created by maks on 14.12.2025.
//

static void init_logger() {

    const char *profile_home = getenv("HOME");
    char log_path[PATH_MAX];
    if (profile_home == NULL || snprintf(log_path, sizeof(log_path), "%s/vintageport-runtime.log", profile_home) >= (int) sizeof(log_path)) return;
    int logfd = open(log_path, O_CREAT | O_WRONLY | O_TRUNC, 0600);
    if(logfd == -1) {
        LOGI("Failed to set up logger: %s", strerror(errno));
        return;
    }
    //pipe(pipefd);
    dup2(logfd, 1);
    dup2(logfd, 2);

    setvbuf(stdout, NULL, _IOLBF, 4096);
    setvbuf(stderr, NULL, _IONBF, 0);
}


// Match CLOCK_MONOTONIC used for the swap samples. CPU is process-wide,
// including the local server. One fully occupied core is 100 percent.
JNIEXPORT void JNICALL
Java_git_artdeell_dnbootstrap_PerformanceSampler_record(JNIEnv *env, jclass clazz,
            jlong uptime, jlong interval, jlong cpu, jint thermal) {
    VpGcSample gc = vp_gc_sample(uptime, interval);
    vp_threads_sample((long long)uptime, (long long)interval);
    if (interval <= 0 || cpu < 0) return;
    printf("VintagePort device uptimeMs=%lld intervalMs=%lld cpuMs=%lld cpuPct=%.1f thermalStatus=%d"
           " gcPauses=%lld gcPauseUs=%lld gcPauseMaxUs=%lld gcPauseMaxEndMs=%lld\n",
           (long long)uptime, (long long)interval, (long long)cpu, 100.0 * cpu / interval, thermal,
           gc.count, gc.total_us, gc.max_us, gc.max_end_ms);
}

static int dnb_find_hostfxr(const char* dotnet_root, char_t path_buf[PATH_MAX]) {
    struct get_hostfxr_parameters parameters = {
            .assembly_path = NULL,
            .dotnet_root = dotnet_root
    };
    parameters.size = sizeof(parameters);

    size_t path_size = sizeof(char_t[PATH_MAX]) / sizeof(char_t);

    int result = get_hostfxr_path(path_buf, &path_size, &parameters);

    return result;
}

static int dnb_run_v2(void* hostfxr_ptr, const char* dotnetRoot, bool use_touch) {
    hostfxr_main_startupinfo_fn main_startupinfo_fn = dlsym(hostfxr_ptr, "hostfxr_main_startupinfo");
    if(main_startupinfo_fn == NULL) {
        LOGE("Cannot find hostfxr_main_startupinfo: %s", dlerror());
        return -1;
    }
    //setenv("MONO_ENV_OPTIONS", "--trace=T:Vintagestory.Client.NoObf.ShaderProgramFinal", true);
    //setenv("MONO_ENV_OPTIONS", "--interpreter", true);
    // DotnetStarter selects EGL before entering the runtime. Retain ANGLE as the default.
    setenv("LIBGL_EGL", "libEGL_angle.so", 0);
    printf("VintagePort requested EGL driver: %s\n", getenv("LIBGL_EGL"));
    const char *stock = getenv("VINTAGEPORT_STOCK_PACING");
    printf("VintagePort performance mode=%s\n", stock && strcmp(stock, "0") == 0 ? "on" : "off");
    char hostPath[PATH_MAX];
    snprintf(hostPath, PATH_MAX, "%s/%s", dotnetRoot, "dotnet");
    char appPath[PATH_MAX];
    snprintf(appPath, PATH_MAX, "%s/%s", dotnetRoot, "dotnet.dll");

    const char* gameAssembly = use_touch
            ? "VintagePort.Mesh.dll"
            : "Vintagestory.dll";
    const char* argv[] = { hostPath, gameAssembly };
    const int argc = 2;

    LOGI("dotnetRoot: %s appPath: %s", dotnetRoot, appPath);
    pthread_setname_np(pthread_self(), "dnb main thread");
    if (use_touch && stock && strcmp(stock, "0") == 0) vp_gc_install(dotnetRoot);
    int rc = main_startupinfo_fn(argc, argv, hostPath, dotnetRoot, appPath);
    LOGI("hostfxr done: %x", rc);
    return rc;
}

__attribute((used)) void dnb_main(JavaVM *vm, jobject instance) {
    JNIEnv *env;
    (*vm)->AttachCurrentThread(vm, &env, NULL);
    jclass activityClass = (*env)->GetObjectClass(env, instance);
    jmethodID kickstartMthod = (*env)->GetMethodID(env, activityClass, "kickstart", "()V");
    (*env)->CallVoidMethod(env, instance, kickstartMthod);

}

JNIEXPORT jint JNICALL
Java_git_artdeell_dnbootstrap_MainActivity_runDotnet(JNIEnv *env, jobject thiz,
                                                     jstring dotnetRoot, jstring vsDir, jboolean useTouch) {

    init_logger();

    char_t path_buf[PATH_MAX];
    const char* dotnet_root = (*env)->GetStringUTFChars(env, dotnetRoot, NULL);
    uint32_t result = dnb_find_hostfxr(dotnet_root, path_buf);

    if(result != 0) {
        LOGE("Cannot find hostfxr: %x", result);
        (*env)->ReleaseStringUTFChars(env, dotnetRoot, dotnet_root);
        return -1;
    }

    void* hostfxr_ptr = dlopen(path_buf, RTLD_NOW);
    if(hostfxr_ptr == NULL) {
        LOGE("Cannot load hostfxr: %s", dlerror());
        (*env)->ReleaseStringUTFChars(env, dotnetRoot, dotnet_root);
        return -1;
    }

    const char* vs_dir = (*env)->GetStringUTFChars(env, vsDir, NULL);
    int changed_directory = chdir(vs_dir);
    (*env)->ReleaseStringUTFChars(env, vsDir, vs_dir);

    int status = changed_directory == 0 ? dnb_run_v2(hostfxr_ptr, dotnet_root, useTouch == JNI_TRUE) : -1;
    (*env)->ReleaseStringUTFChars(env, dotnetRoot, dotnet_root);
    return status;
}