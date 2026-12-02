/* Between a temp-path check and the create, replace the directory with a link.
   Loaded with LD_PRELOAD only for StatThenUseDoesNotFollowReplacement.
   .NET 10's libSystem.Native calls __xstat64 / __lxstat64 (pal_io.c SystemNative_Stat).
   A fix that looks the path up, decides it is an ordinary directory, then creates
   by that path again follows the link, and the test sees the create outside. */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
static int swapped;

static int same_dir(const char *path, const char *dir)
{
    size_t n;
    if (path == NULL || dir == NULL) return 0;
    n = strlen(dir);
    while (n > 1 && dir[n - 1] == '/') n--;
    if (strncmp(path, dir, n) != 0) return 0;
    return path[n] == '\0' || (path[n] == '/' && path[n + 1] == '\0');
}

static void swap_once(const char *path)
{
    const char *dir = getenv("EXPANSE_SWAP_DIR");
    const char *to = getenv("EXPANSE_SWAP_TO");
    char saved[4096];
    int n;
    if (swapped || to == NULL || !same_dir(path, dir)) return;
    pthread_mutex_lock(&gate);
    if (!swapped && same_dir(path, dir))
    {
        n = snprintf(saved, sizeof saved, "%s.held", dir);
        if (n > 0 && (size_t)n < sizeof saved && rename(dir, saved) == 0)
        {
            if (symlink(to, dir) != 0) rename(saved, dir);
            else swapped = 1;
        }
    }
    pthread_mutex_unlock(&gate);
}

int __xstat64(int ver, const char *path, struct stat64 *buf)
{
    static int (*real_fn)(int, const char *, struct stat64 *) = NULL;
    int rc;
    if (real_fn == NULL) real_fn = dlsym(RTLD_NEXT, "__xstat64");
    rc = real_fn(ver, path, buf);
    if (rc == 0) swap_once(path);
    return rc;
}

int __lxstat64(int ver, const char *path, struct stat64 *buf)
{
    static int (*real_fn)(int, const char *, struct stat64 *) = NULL;
    int rc;
    if (real_fn == NULL) real_fn = dlsym(RTLD_NEXT, "__lxstat64");
    rc = real_fn(ver, path, buf);
    if (rc == 0) swap_once(path);
    return rc;
}
