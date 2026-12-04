/* Stand-in for the Win32 calls Originals.RestoreFromFile and Links.BrowserSending make.
   The real imports are DllImport("user32.dll") and DllImport("kernel32.dll") in src/Native/Win32.cs.
   Each function appends one line to the path in NATIVE_LOG so a test can see the call. */
#include <stdio.h>
#include <stdint.h>
#include <stdlib.h>

static void note(const char *line)
{
    const char *path = getenv("NATIVE_LOG");
    if (!path) return;
    FILE *f = fopen(path, "a");
    if (!f) return;
    fputs(line, f);
    fputc('\n', f);
    fclose(f);
}

int IsWindow(intptr_t hwnd)
{
    char b[64];
    snprintf(b, sizeof b, "IsWindow %ld", (long)hwnd);
    note(b);
    return hwnd != 0;
}

int SetWindowPos(intptr_t hwnd, intptr_t after, int x, int y, int cx, int cy, unsigned flags)
{
    char b[96];
    snprintf(b, sizeof b, "SetWindowPos %ld %d %d", (long)hwnd, x, y);
    note(b);
    return 1;
}

int IsZoomed(intptr_t hwnd)
{
    note("IsZoomed");
    return 0;
}

int ShowWindow(intptr_t hwnd, int cmd)
{
    char b[64];
    snprintf(b, sizeof b, "ShowWindow %ld %d", (long)hwnd, cmd);
    note(b);
    return 1;
}

unsigned int GetCurrentProcessId(void)
{
    note("GetCurrentProcessId");
    return 1;
}
