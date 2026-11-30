#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

/* Interposes the two libc calls the updater's launch uses on Unix:
   rename (File.Move of the staged program onto the running path) and
   execve (Process.Start of that path, from the vfork child in
   pal_process.c). The real product code is not modified. */

static int (*real_execve)(const char *, char *const[], char *const[]);
static int (*real_rename)(const char *, const char *);

static void init(void) __attribute__((constructor));
static void init(void)
{
    real_execve = dlsym(RTLD_NEXT, "execve");
    real_rename = dlsym(RTLD_NEXT, "rename");
}

static int copy_over(int dest, const char *payload)
{
    int in = open(payload, O_RDONLY);
    if (in < 0)
        return -1;
    struct stat st;
    if (fstat(in, &st) != 0)
    {
        close(in);
        return -1;
    }
    if (ftruncate(dest, 0) != 0)
    {
        close(in);
        return -1;
    }
    char buf[1 << 16];
    ssize_t n;
    while ((n = read(in, buf, sizeof buf)) > 0)
    {
        ssize_t off = 0;
        while (off < n)
        {
            ssize_t w = write(dest, buf + off, (size_t)(n - off));
            if (w < 0)
            {
                close(in);
                return -1;
            }
            off += w;
        }
    }
    int read_err = n < 0;
    close(in);
    if (read_err || ftruncate(dest, st.st_size) != 0)
        return -1;
    (void)fsync(dest);
    return 0;
}

/* Another process, so the lock is not the one this process already holds. */
static int locked_replace(const char *dest, const char *payload)
{
    pid_t pid = fork();
    if (pid < 0)
        return -1;
    if (pid == 0)
    {
        for (int fd = 3; fd < 256; fd++)
            close(fd);
        int out = open(dest, O_WRONLY);
        if (out < 0)
            _exit(2);
        if (flock(out, LOCK_EX | LOCK_NB) != 0)
        {
            close(out);
            _exit(3);
        }
        int rc = copy_over(out, payload);
        flock(out, LOCK_UN);
        close(out);
        _exit(rc == 0 ? 0 : 4);
    }
    int status = 0;
    if (waitpid(pid, &status, 0) < 0)
        return -1;
    return WIFEXITED(status) && WEXITSTATUS(status) == 0 ? 0 : -1;
}

int rename(const char *old, const char *newp)
{
    const char *mode = getenv("UPDATE_SWAP_MODE");
    const char *target = getenv("UPDATE_SWAP_TARGET");
    const char *payload = getenv("UPDATE_SWAP_PAYLOAD");
    if (real_rename != NULL && mode != NULL && strcmp(mode, "rename") == 0 &&
        target != NULL && payload != NULL && old != NULL && newp != NULL &&
        strcmp(newp, target) == 0 && strstr(old, "Expanse.old.exe") == NULL)
        (void)locked_replace(old, payload);
    return real_rename(old, newp);
}

int execve(const char *path, char *const argv[], char *const envp[])
{
    const char *mode = getenv("UPDATE_SWAP_MODE");
    const char *target = getenv("UPDATE_SWAP_TARGET");
    const char *signal = getenv("UPDATE_SWAP_SIGNAL");
    if (real_execve != NULL && mode != NULL && strcmp(mode, "exec") == 0 &&
        target != NULL && signal != NULL && path != NULL && strcmp(path, target) == 0)
    {
        /* .NET's Unix Process.Start vforks and calls execve in the child
           (pal_process.c). Sleeping here is after every managed check and
           before the image is loaded. A separate process, already waiting,
           uses that window. */
        int fd = open(signal, O_CREAT | O_WRONLY | O_TRUNC, 0644);
        if (fd >= 0)
            close(fd);
        struct timespec ts = {0, 400000000L};
        nanosleep(&ts, NULL);
    }
    return real_execve(path, argv, envp);
}
