using Expanse;
using Expanse.Native;
using static Expanse.Native.User32;

// Any web page can start Expanse through an expanse:// link, and a quote in one splits off
// arguments of its own (see Links.Register): so only these whole command lines do anything.
string pictureKind = "shared";
string? link = null;
switch (args)
{
    case []:
        break;
    case ["--restore"]:
        Originals.RestoreFromFile();
        return 0;
    // --pictures dwm: DWM thumbnails instead of shared visuals (which fall back to them anyway).
    case ["--pictures", "dwm" or "shared"]:
        pictureKind = args[1];
        break;
    case [var l, Links.LinkEnd] when Links.IsPlainLink(l):
        link = l;
        break;
    default:
        Log.Info($"command line not understood ({args.Length} arguments): nothing done");
        return 1;
}

Log.ToFile = Settings.Load().DetailedLogging;
// An expanse:// link: handed to the running Expanse, which does it. This one goes again.
if (link != null)
    return Links.Forward(link) ? 0 : 1;
using var mutex = new Mutex(true, @"Local\Expanse", out bool first);
if (!first)
{
    // Another Expanse, perhaps handing over to this one (Include Admin Windows): it takes a moment.
    try { first = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
    catch (AbandonedMutexException) { first = true; }
    if (!first)
    {
        Log.Info("another Expanse is already running");
        return 1;
    }
}

Log.Info($"Expanse {Updater.CurrentVersion} starting (pid {Environment.ProcessId}, {(Elevation.IsElevated ? "as administrator" : "not as administrator")})");
Updater.CleanUp();
// Include Admin Windows is on: run as administrator (Windows asks). Nothing's been touched yet,
// so the new one simply starts; said no, this one carries on without admin windows.
if (Settings.Load().RunAsAdmin && !Elevation.IsElevated)
{
    if (Elevation.StartElevated() is string why) Log.Info($"run as administrator: {why}");
    else return 0;
}
// Handed over (see Canvas.HandOver): the windows are where the last run left them on purpose.
// Otherwise anything in originals.json is from a crash, and those windows go back.
if (LayoutStore.Load()?.HandOver != true) Originals.RestoreFromFile();

var overlay = new Overlay();
var canvas = new Canvas(overlay, pictureKind);
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    Log.Info($"crashed: {e.ExceptionObject}");
    canvas.Quit();
};

// Ctrl+Alt + the key below Esc (` on a US layout, ` ¬ on a UK one), found by scan code so it's
// the same key on every layout. Alt+` alone is the Japanese IME toggle.
uint vk = MapVirtualKey(0x29, MAPVK_VSC_TO_VK);
bool hotkey = RegisterHotKey(overlay.Hwnd, Canvas.HotkeyCanvas, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, vk);
Log.Info(hotkey ? $"hotkey Ctrl+Alt+VK 0x{vk:X2}" : "couldn't register Ctrl+Alt+`: something else has it");
if (!hotkey) canvas.ShortcutProblems.Add("Ctrl + Alt + ` is taken by another app: zoom out with the hot corner or the tray icon instead.");
// Hops: Ctrl+Alt+arrows (Ctrl+arrows is word-jump everywhere, Win+arrows is Snap).
foreach (var (id, key, name) in new[] { (Canvas.HotkeyLeft, VK_LEFT, "Left"), (Canvas.HotkeyRight, VK_RIGHT, "Right"),
                                         (Canvas.HotkeyUp, VK_UP, "Up"), (Canvas.HotkeyDown, VK_DOWN, "Down") })
    if (!RegisterHotKey(overlay.Hwnd, id, MOD_CONTROL | MOD_ALT, (uint)key))
    {
        Log.Info($"couldn't register Ctrl+Alt+{name}: something else has it");
        canvas.ShortcutProblems.Add($"Ctrl + Alt + {name} is taken by another app (some graphics drivers use it to rotate the screen): " +
            "turn that off in its settings for hops that way.");
    }
// Ctrl+Alt+C centres the window you're in (the Mac's ⌃⌥C); Ctrl+Alt+Shift+` turns auto-centring on
// or off (⌥⇧`).
if (!RegisterHotKey(overlay.Hwnd, Canvas.HotkeyCentre, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)VK_C))
{
    Log.Info("couldn't register Ctrl+Alt+C: something else has it");
    canvas.ShortcutProblems.Add("Ctrl + Alt + C is taken by another app: centre a window from the tray icon instead.");
}
if (!RegisterHotKey(overlay.Hwnd, Canvas.HotkeyAutoCentre, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, vk))
    Log.Info("couldn't register Ctrl+Alt+Shift+`: something else has it");

new CommandServer(overlay.Hwnd).Start();
Links.Register();
// Told early when Windows signs out or restarts: windows go back before apps save where they are
// (see Canvas.WillPowerOff).
Kernel32.SetProcessShutdownParameters(0x3FF, 0);
canvas.Start();
canvas.WelcomeIfNew();

// The message loop. While the camera animates it runs a frame at a time: handle whatever
// input is waiting, move the pictures, then wait for DWM to compose (DwmFlush).
while (true)
{
    if (canvas.IsAnimating)
    {
        while (PeekMessage(out var m, 0, 0, 0, PM_REMOVE))
        {
            if (m.message == WM_QUIT) return 0;
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
        canvas.Tick();
        if (canvas.IsAnimating) Dwm.DwmFlush();
    }
    else
    {
        if (GetMessage(out var m, 0, 0, 0) <= 0) break;
        TranslateMessage(ref m);
        DispatchMessage(ref m);
    }
}
Log.Info("Expanse quit");
return 0;
