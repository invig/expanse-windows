#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>

/* Waits until `signal` exists, then copies `payload` over `dest` if this process can
   take an exclusive advisory lock. .NET on Unix takes that lock for every FileShare
   except None (shared) and for FileShare.None (exclusive). A handle held open across
   the launch therefore makes this copy fail. A check that has already closed the
   handle does not. */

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
    close(in);
    if (n < 0)
        return -1;
    if (ftruncate(dest, st.st_size) != 0)
        return -1;
    (void)fsync(dest);
    return 0;
}

int main(int argc, char **argv)
{
    if (argc != 4)
        return 2;
    const char *signal = argv[1], *dest = argv[2], *payload = argv[3];
    char waiting[4096];
    snprintf(waiting, sizeof waiting, "%s.waiting", signal);
    int wfd = open(waiting, O_CREAT | O_WRONLY | O_TRUNC, 0644);
    if (wfd >= 0)
        close(wfd);
    for (int i = 0; i < 500; i++)
    {
        if (access(signal, F_OK) == 0)
            break;
        usleep(10000);
    }
    if (access(signal, F_OK) != 0)
        return 3;
    for (int i = 0; i < 200; i++)
    {
        int fd = open(dest, O_WRONLY);
        if (fd >= 0)
        {
            if (flock(fd, LOCK_EX | LOCK_NB) == 0)
            {
                int rc = copy_over(fd, payload);
                flock(fd, LOCK_UN);
                close(fd);
                return rc == 0 ? 0 : 4;
            }
            close(fd);
        }
        usleep(5000);
    }
    return 5; /* locked the whole window: the replacement did not land */
}
