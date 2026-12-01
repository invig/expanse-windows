namespace Expanse.UpdateSwapTests;

static class Libc
{
    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    public static extern uint getuid();
}
