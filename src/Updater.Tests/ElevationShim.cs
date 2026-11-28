namespace Expanse;

// Updater.Open asks whether this process is elevated. Download, verify, and install do not.
// The real check lives in Elevation.cs and needs the windowing stack, which this suite does not run.
static class Elevation
{
    public static bool IsElevated => false;
}
