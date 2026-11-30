#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>

/* ROLE is a string literal, for example "genuine". */
#ifndef ROLE
#define ROLE "unset"
#endif

/* Writes "ROLE <parent-pid> <uid>" so the test can see which image ran and as whom. */
int main(void)
{
    const char *path = getenv("UPDATE_MARKER");
    if (path == NULL)
        return 2;
    FILE *f = fopen(path, "w");
    if (f == NULL)
        return 3;
    fprintf(f, ROLE " %d %d\n", (int)getppid(), (int)getuid());
    if (fclose(f) != 0)
        return 4;
    return 0;
}
