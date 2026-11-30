/* Lets Links.Forward and CommandServer reach the pipe on a non-Windows host.
   BrowserSending asks kernel32 for the parent process; a failed snapshot is the
   scripting path (Allowed returns true). Elevation reads a medium integrity level
   so CommandServer uses the ordinary pipe constructor. PostMessage fails closed
   so a real server can still answer. */
#ifdef KERNEL32
#include <stdint.h>
uint32_t GetCurrentProcessId(void) { return 42; }
intptr_t CreateToolhelp32Snapshot(uint32_t flags, uint32_t pid) { (void)flags; (void)pid; return (intptr_t)-1; }
intptr_t OpenProcess(uint32_t access, int inherit, uint32_t pid) { (void)access; (void)inherit; (void)pid; return 1; }
int CloseHandle(intptr_t h) { (void)h; return 1; }
#endif
#ifdef ADVAPI32
#include <stdint.h>
static unsigned char subcount = 1;
static int integrity = 0x2000; /* medium: not an administrator */
static intptr_t sid;
int OpenProcessToken(intptr_t process, uint32_t access, intptr_t *token) {
    (void)process; (void)access; if (token) *token = 1; return 1;
}
int GetTokenInformation(intptr_t token, int cls, intptr_t info, int length, int *returned) {
    (void)token; (void)cls;
    if (length < (int)sizeof(intptr_t)) { if (returned) *returned = (int)sizeof(intptr_t); return 0; }
    sid = (intptr_t)&subcount;
    *(intptr_t *)info = sid;
    if (returned) *returned = (int)sizeof(intptr_t);
    return 1;
}
intptr_t GetSidSubAuthorityCount(intptr_t s) { (void)s; return (intptr_t)&subcount; }
intptr_t GetSidSubAuthority(intptr_t s, uint32_t index) { (void)s; (void)index; return (intptr_t)&integrity; }
#endif
#ifdef USER32
#include <stdint.h>
int PostMessageW(intptr_t hwnd, uint32_t msg, intptr_t w, intptr_t l) { (void)hwnd; (void)msg; (void)w; (void)l; return 0; }
int PostMessage(intptr_t hwnd, uint32_t msg, intptr_t w, intptr_t l) { return PostMessageW(hwnd, msg, w, l); }
#endif
