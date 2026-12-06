#ifndef VP_THREAD_USAGE_H
#define VP_THREAD_USAGE_H

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <strings.h>
#include <unistd.h>

// The app's single background sampler owns these snapshots. Keep the work
// bounded even if a mod creates a large number of short-lived threads.
enum { VP_THREAD_LIMIT = 384, VP_THREAD_TOP = 6 };
typedef struct {
    int tid;
    uint64_t start, ticks;
    const char *label;
} VpThread;
typedef struct {
    VpThread threads[VP_THREAD_LIMIT];
    unsigned count;
} VpThreadSnapshot;
typedef struct {
    const VpThread *thread;
    uint64_t ticks;
} VpThreadDelta;

// A mod can put arbitrary strings in a thread name. Never log the raw name.
static const char *vp_thread_label(const char *comm) {
    static const struct { const char *prefix, *label; } names[] = {
        {"dnb main thread","game"}, {"RenderThread","android-render"},
        {"tesselat","tessellation"}, {"chunkculling","culling"}, {"chunkvis","visibility"},
        {"blockticking","block-tick"}, {"compresschunks","compress"}, {"relight","lighting"},
        {"networkproc","network"}, {"udpsending","network"}, {"asyncparticles","particles"},
        {"chunkdb","chunk-db"}, {"server main","server"}, {"server thread","server"},
        {"ANGLE","angle"}, {"Adreno","adreno"}, {"mali-","mali"},
        {".NET TP","dotnet-pool"}, {"Thread Pool","dotnet-pool"},
        {"SGen","gc"}, {"GC Worker","gc"}, {".NET Server GC","gc"},
        {"Finalizer","finalizer"}, {"vp-sampler","sampler"}
    };
    for (unsigned i = 0; i < sizeof(names) / sizeof(names[0]); ++i)
        if (!strncasecmp(comm, names[i].prefix, strlen(names[i].prefix))) return names[i].label;
    return "other";
}

// /proc/self/task/<tid>/stat. Field 2 may contain whitespace or ')'.
// The start tick (field 22) prevents attributing time across reused TIDs.
static int vp_thread_parse(char *line, int tid, VpThread *out) {
    char *name = strchr(line, '('), *end = strrchr(line, ')');
    if (!name || !end || end <= name || end[1] != ' ' || !end[2] || end[3] != ' ') return 0;
    *end = 0;
    char *p = end + 4;
    uint64_t ticks = 0;
    for (int field = 4; field <= 22; ++field) {
        if (field == 14 || field == 15 || field == 22) {
            if (*p < '0' || *p > '9') return 0;
            errno = 0;
            uint64_t n = strtoull(p, &end, 10);
            if (errno || (*end != ' ' && *end != '\n' && *end != 0)) return 0;
            if (field == 22) {
                *out = (VpThread){tid, n, ticks, vp_thread_label(name + 1)};
                return 1;
            }
            if (n > UINT64_MAX - ticks) return 0;
            ticks += n;
        }
        p = strchr(p, ' ');
        if (!p || !*++p) return 0;
    }
    return 0;
}

static void vp_threads_read(VpThreadSnapshot *out) {
    out->count = 0;
    DIR *dir = opendir("/proc/self/task");
    if (!dir) return;
    struct dirent *item;
    unsigned scanned = 0;
    while (scanned < VP_THREAD_LIMIT && (item = readdir(dir)) != NULL) {
        char *end;
        long tid = strtol(item->d_name, &end, 10);
        if (*end || tid <= 0 || tid > INT32_MAX) continue;
        ++scanned;
        char path[32], text[1024];
        snprintf(path, sizeof(path), "%ld/stat", tid);
        int fd = openat(dirfd(dir), path, O_RDONLY | O_CLOEXEC);
        if (fd < 0) continue; // Thread exited, or proc access is restricted.
        ssize_t bytes = read(fd, text, sizeof(text) - 1);
        close(fd);
        if (bytes <= 0) continue;
        text[bytes] = 0;
        if (vp_thread_parse(text, (int)tid, &out->threads[out->count])) ++out->count;
    }
    closedir(dir);
}

static unsigned vp_threads_rank(const VpThreadSnapshot *prev, const VpThreadSnapshot *now,
                                VpThreadDelta top[VP_THREAD_TOP]) {
    unsigned count = 0;
    for (unsigned i = 0; i < now->count; ++i) {
        const VpThread *cur = &now->threads[i];
        for (unsigned j = 0; j < prev->count; ++j) {
            const VpThread *old = &prev->threads[j];
            if (cur->tid != old->tid) continue;
            if (cur->start != old->start || cur->ticks <= old->ticks) break;
            uint64_t delta = cur->ticks - old->ticks;
            unsigned pos = count;
            while (pos && top[pos - 1].ticks < delta) {
                if (pos < VP_THREAD_TOP) top[pos] = top[pos - 1];
                --pos;
            }
            if (pos < VP_THREAD_TOP) {
                top[pos] = (VpThreadDelta){cur, delta};
                if (count < VP_THREAD_TOP) ++count;
            }
            break;
        }
    }
    return count;
}

static void vp_threads_sample(long long uptime, long long interval) {
    static VpThreadSnapshot snapshots[2];
    static unsigned slot;
    VpThreadSnapshot *prev = &snapshots[slot];
    slot ^= 1;
    VpThreadSnapshot *now = &snapshots[slot];
    vp_threads_read(now);
    if (interval <= 0) return; // New foreground session, establish baseline.
    long hz = sysconf(_SC_CLK_TCK);
    char line[384] = "unavailable";
    if (prev->count && now->count && hz > 0) {
        VpThreadDelta top[VP_THREAD_TOP];
        unsigned n = vp_threads_rank(prev, now, top);
        strcpy(line, "none");
        size_t used = 0;
        for (unsigned i = 0; i < n; ++i) {
            const VpThread *t = top[i].thread;
            int wrote = snprintf(line + used, sizeof(line) - used, "%s%d/%s/%.1f",
                    i ? "," : "", t->tid, t->label, 100000.0 * top[i].ticks / hz / interval);
            if (wrote < 0 || (size_t)wrote >= sizeof(line) - used) break;
            used += (size_t)wrote;
        }
    }
    printf("VintagePort threads uptimeMs=%lld intervalMs=%lld observed=%u top=%s\n",
           uptime, interval, now->count, line);
}
#endif
