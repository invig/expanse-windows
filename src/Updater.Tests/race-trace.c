/* Trace one process and, at the start of its second openat of a watched path,
   replace that path with another file. A check that opens the path, closes it,
   and opens it again then installs the replacement. A check that copies from
   the same open it verified does not open a second time, so the replacement
   is never swapped in. */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ptrace.h>
#include <sys/stat.h>
#include <sys/user.h>
#include <sys/wait.h>
#include <unistd.h>

#ifndef SYS_openat
#define SYS_openat 257
#endif

static int peek_str(pid_t pid, unsigned long addr, char *buf, size_t cap)
{
    size_t i = 0;
    while (i + sizeof(long) < cap) {
        errno = 0;
        long word = ptrace(PTRACE_PEEKDATA, pid, (void *)(addr + i), NULL);
        if (errno)
            return -1;
        memcpy(buf + i, &word, sizeof word);
        if (memchr(buf + i, '\0', sizeof word))
            return 0;
        i += sizeof word;
    }
    buf[cap - 1] = '\0';
    return 0;
}

static int copy_over(const char *from, const char *to)
{
    char tmp[4096];
    if (strlen(to) + 5 >= sizeof tmp)
        return -1;
    snprintf(tmp, sizeof tmp, "%s.swp", to);
    int in = open(from, O_RDONLY);
    if (in < 0)
        return -1;
    int out = open(tmp, O_WRONLY | O_CREAT | O_TRUNC, 0600);
    if (out < 0) {
        close(in);
        return -1;
    }
    char buf[8192];
    ssize_t n;
    while ((n = read(in, buf, sizeof buf)) > 0) {
        ssize_t off = 0;
        while (off < n) {
            ssize_t w = write(out, buf + off, (size_t)(n - off));
            if (w < 0) {
                close(in);
                close(out);
                return -1;
            }
            off += w;
        }
    }
    close(in);
    struct stat st;
    if (fstat(out, &st) == 0) {
        /* mode comes from the source, applied after the bytes are in place */
    }
    close(out);
    if (stat(from, &st) == 0)
        chmod(tmp, st.st_mode & 0777);
    if (rename(tmp, to) != 0)
        return -1;
    return n < 0 ? -1 : 0;
}

int main(int argc, char **argv)
{
    if (argc != 4) {
        fprintf(stderr, "usage: race-trace PID WATCHED REPLACEMENT\n");
        return 2;
    }
    pid_t pid = (pid_t)atoi(argv[1]);
    const char *watch = argv[2];
    const char *repl = argv[3];
    int opens = 0;
    int swapped = 0;
    int in_syscall = 0;

    /* Seize the calling thread without the group-stop SIGSTOP uses. A runtime
       has other threads; stopping the whole process and continuing one thread
       leaves it stuck. The caller is blocked just before the section we count. */
    if (ptrace(PTRACE_SEIZE, pid, NULL, NULL) != 0) {
        perror("ptrace seize");
        return 2;
    }
    if (ptrace(PTRACE_INTERRUPT, pid, NULL, NULL) != 0) {
        perror("ptrace interrupt");
        return 2;
    }
    int status = 0;
    if (waitpid(pid, &status, 0) < 0) {
        perror("waitpid");
        return 2;
    }
    fprintf(stderr, "attached\n");
    fflush(stderr);

    if (ptrace(PTRACE_SYSCALL, pid, NULL, NULL) != 0) {
        perror("ptrace syscall");
        return 2;
    }

    while (1) {
        if (waitpid(pid, &status, 0) < 0) {
            perror("waitpid loop");
            return 2;
        }
        if (WIFEXITED(status) || WIFSIGNALED(status))
            break;
        if (!WIFSTOPPED(status))
            continue;
        int sig = WSTOPSIG(status);
        if (sig != SIGTRAP) {
            long inject = (sig == SIGSTOP || sig == SIGTTIN || sig == SIGTTOU) ? 0 : sig;
            if (ptrace(PTRACE_SYSCALL, pid, NULL, (void *)inject) != 0) {
                perror("ptrace inject");
                return 2;
            }
            continue;
        }

        struct user_regs_struct regs;
        if (ptrace(PTRACE_GETREGS, pid, NULL, &regs) != 0) {
            perror("ptrace getregs");
            return 2;
        }
        if (!in_syscall) {
            in_syscall = 1;
            if ((long)regs.orig_rax == SYS_openat) {
                char path[4096];
                if (peek_str(pid, regs.rsi, path, sizeof path) == 0 && strcmp(path, watch) == 0) {
                    opens++;
                    if (opens == 2 && !swapped) {
                        if (copy_over(repl, watch) != 0) {
                            fprintf(stderr, "race-trace: swap failed: %s\n", strerror(errno));
                            return 2;
                        }
                        swapped = 1;
                    }
                }
            }
        } else {
            in_syscall = 0;
        }
        if (ptrace(PTRACE_SYSCALL, pid, NULL, NULL) != 0) {
            perror("ptrace continue");
            return 2;
        }
    }

    fprintf(stderr, "race-trace opens=%d swapped=%d\n", opens, swapped);
    return 0;
}
