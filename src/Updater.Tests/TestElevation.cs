namespace Expanse;

/// Updater.Open is the only caller, and these tests never install or open a page.
/// Download does not consult elevation; the real Elevation type needs the Win32 bindings.
static class Elevation
{
    public static bool IsElevated => false;
}
