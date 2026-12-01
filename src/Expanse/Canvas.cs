using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Expanse.Native;
using static Expanse.Native.User32;

namespace Expanse;

/// The canvas: every window at a fixed spot, and a camera over them.
///
/// At 100% the windows are real: each sits where the camera puts it, which on Windows can be
/// wholly off-screen (no corner parking as on the Mac). Zoomed out, the overlay rises and shows
/// every window as a live picture from DWM (see IPictures), laid out by the camera. Clicking one animates the
/// camera to it at 100%, then the real windows move once, it gets focus and the overlay drops.
/// Timings and the camera maths follow the Mac app (CanvasController.swift).
sealed class Canvas
{
    readonly Overlay overlay;
    IPictures pictures;
    readonly Wallpaper wallpaper = new();
    readonly Settings settings = Settings.Load();
    readonly Tray tray;
    readonly TrayPanel panel;
    readonly Updater updater;
    readonly ConcurrentQueue<Action> posted = new();
    const uint WM_RUN = WM_APP + 6;
    readonly WinEvents events;
    readonly DesktopInput desktopInput;
    /// Bottom-most first: the last window is the frontmost, as in the Mac app.
    readonly List<CanvasWindow> windows = new();
    readonly List<Request> idleWaiters = new();
    Camera camera = Camera.Identity;
    /// What you left when zooming out: the 100% view, the window you were in and where it was, and
    /// whether you'd placed the view yourself. Leaving the canvas without picking a window goes
    /// back there, however much you've moved around since: you didn't choose anywhere else.
    Camera? returnCamera;
    CanvasWindow? returnWindow;
    RectD? returnFrame;
    bool returnPlaced;
    /// You moved the view at 100% yourself (dragged or scrolled it): the windows you can see are
    /// where you want them. Clicking one that's partly on screen focuses it there, and diving into
    /// one on screen keeps the view (the Mac's viewPlaced). Any glide or zoom clears it.
    bool viewPlaced;
    RECT monitor, work;
    bool active;   // the overlay is up: zoomed out, or mid-glide
    bool gliding;  // up only to glide/dive into a window; input waits until it's handed back
    bool paused;   // windows put back; the canvas ignores events and the hotkey until resumed
    bool pendingSync; // windows came or went mid-glide: sync once it's handed back
    nint lastFocusedWindow; // the canvas window you were last in
    (nint hwnd, long at) lastOwnFocus;
    CanvasWindow? hovered;
    CanvasWindow? glideTarget; // where the glide or dive in flight is heading
    Drag? drag;                // a press on the zoomed-out canvas, until the button comes up
    /// Windows picked zoomed out (Shift-click, a marquee, Ctrl+A): they drag and close together.
    readonly HashSet<CanvasWindow> selected = new();
    RectD? marquee;            // the box being dragged out, view space
    bool spaceHeld;            // Space down, zoomed out: dragging pans
    /// The origin of the 100% camera you zoomed out from: zoomed out, the real windows are still
    /// where it put them.
    Vec liveOrigin;
    readonly List<CanvasWindow> closing = new(); // asked to close a moment ago
    /// Dialogs that came and went in the last sync (for their pictures).
    readonly List<CanvasWindow> ownedArrived = new(), ownedLeft = new();
    List<Layout.GuideLine> guides = new(); // snapping guides, canvas space
    bool guidesOverPictures;   // drawn by the pictures (shared visuals), not under them
    bool pendingTidy;          // Tidy Up from 100%: once zoomed out
    bool initialSyncDone;
    /// Windows that became visible since the last sync (EVENT_OBJECT_SHOW): the new ones among
    /// them are placed in free space.
    readonly HashSet<nint> shownRecently = new();
    /// Windows minimised, hidden or cloaked: they come back to their spots.
    readonly Dictionary<nint, CanvasWindow> departed = new();
    /// The layout saved by the last run, and its entries no window has claimed yet: an app opened
    /// later that had windows last time gets their spots.
    SavedLayout? saved;
    List<SavedWindow> savedPool = new();
    /// Saved spots are for windows coming back after a restart: at launch, and from apps that start
    /// in the minutes after (Windows reopening them as you sign in). Then the spots of windows that
    /// haven't come back are let go, except ones still out of view (see LetGoOfSavedSpots).
    long restartSpotsUntil = long.MaxValue;
    const long RestartSpotsFor = 180_000;
    /// Windows gone in the last half minute, as saved spots. A restart quits apps before Expanse,
    /// and the layout it saves on the way out must still have their windows (see Save); only those
    /// whose app has quit count, and a window you just closed doesn't.
    readonly List<(long at, SavedWindow spot)> justGone = new();
    const long JustGoneKept = 30_000;
    /// Paused because Windows is signing out, restarting or shutting down (see WillPowerOff).
    bool pausedForPowerOff;
    string? lastSavedJson;
    /// When the newest snapshot was taken, and the layout as last saved (for a snapshot before
    /// restoring another).
    DateTime lastSnapshotAt = LayoutStore.Snapshots().FirstOrDefault()?.Taken ?? DateTime.MinValue;
    SavedLayout? lastLayout;
    SavedLayout? pendingRestore; // Restore Layout from 100%: once zoomed out
    /// While displays change, Windows moves windows about; until things settle those moves are put
    /// back, not followed (the Mac's suspendTracking).
    bool suspendTracking;
    /// At the lock screen, or with the displays off: tracking stays suspended until you're back.
    bool screenLocked, displaysOff;
    /// The layout is back in place after a display change (or unlocking), and the view with it, but
    /// Windows may still move windows: their moves aren't followed, but a window that opens
    /// meanwhile is placed as usual.
    bool settleArmed;
    bool Settling => suspendTracking && settleArmed && !screenLocked && !displaysOff && !active;
    /// When you switched windows, for a switch held back while displays settle (see FocusSettled).
    long? heldFocusAt;
    bool screenResized;
    CanvasWindow? centreAfterResize; // the window you were in when the screen changed
    SizeD? screenOverride;           // `screen W H`: pretend the screen is that size (testing)
    /// The canvas is the main screen's, as on the Mac. Other monitors: windows that turn up there
    /// are left alone, and nothing parked may land on one (ParkingSpot).
    List<RECT> otherMonitors = new();
    readonly List<RECT> pretendMonitors = new(); // `monitor X Y W H`: another one, for testing
    readonly HashSet<nint> elsewhere = new();    // windows on other monitors, left alone
    /// The main screen's DPI now, and the DPI the canvas's pixels are for: when they differ, the
    /// scaling changed and the canvas is scaled to match (ScaleCanvas).
    uint dpi = PrimaryDpi(), canvasDpi = PrimaryDpi();
    /// Windows you resized by dragging an edge (Windows brackets that with MOVESIZESTART/END):
    /// their new size is the size you chose.
    readonly HashSet<nint> userSized = new();
    /// The window you're dragging or sizing by its frame right now (MOVESIZESTART to END).
    nint movingNow;
    /// Maximising or restoring a window moved the view (see KeepTopLeft): every window follows.
    bool commitAfterSync;
    /// Visible windows not on the canvas yet, and when each was first seen: one its app hasn't
    /// titled yet, say, is looked at again every 2 s for its first minute (see NoteSkipped).
    readonly Dictionary<nint, long> pendingWindows = new();
    readonly HashSet<nint> loggedSkips = new();
    /// A scan is waiting for the mouse button to come up (logged once per press).
    bool scanWaitingForButton;

    enum DragKind { Windows, Marquee, Pan, Minimap, Resize, ToolScreen }
    readonly Minimap minimap = new();
    readonly DesktopsPanel desktopsPanel = new();
    int hoveredDesktop = -1;

    /// A press on the zoomed-out canvas: on a window (it moves, with the rest of the selection if
    /// it's in one), on empty canvas (a marquee), or with Space held (the canvas pans).
    sealed class Drag(DragKind what, Vec startPoint)
    {
        public readonly DragKind What = what;
        public readonly Vec StartPoint = startPoint;
        public Vec Last = startPoint;
        public CanvasWindow? Clicked;
        public List<(CanvasWindow w, RectD start)> Moving = new();
        /// A marquee keeps what was selected before it (with Shift).
        public HashSet<CanvasWindow> Base = new();
        public bool Moved;
        /// A window's edges being dragged, and the frame it (or the screen tool's frame) started at.
        public WindowEdges Edges;
        public RectD StartFrame;
    }

    /// Where a window dragged over another, or into a screen you built, would go (see PlanDrop): its
    /// slot filled, the screen outlined. `Members`: the screen's windows already there, which stay.
    sealed record DropPlan(List<(CanvasWindow w, Slot slot)> Placements, RectD Screen, RectD SlotFrame, List<CanvasWindow> Members);
    DropPlan? dropPlan;

    /// The screen tool (S with nothing selected, or New screen): a screen frame you fill by clicking
    /// a slot then a window, or a window then a slot.
    sealed class ScreenTool(RectD screen)
    {
        public RectD Screen = screen;
        public Slot? Slot, Hover;
        public CanvasWindow? Window;
        /// Undo steps it has taken, so Esc can put everything back.
        public int Steps;
    }
    ScreenTool? tool;
    /// "Same size as...": the window that takes the size of the next one you click.
    CanvasWindow? sizing;
    /// The screen whose ring the pointer is over (see ScreenRing).
    List<CanvasWindow>? ringGroup;
    /// The pointer for what's under it, zoomed out (see Hover).
    int hoverCursor = IDC_ARROW;
    /// A short message over the canvas, and the window whose size is shown as you drag its edges.
    string? hint;
    CanvasWindow? sizeShown;
    const nint HintTimer = 14;
    nint previousForeground;
    Animation? animation;
    Bench? bench;
    string lastAnimation = "", lastFocus = "", lastOverlayFocus = "";

    sealed class Animation
    {
        public Camera From, To;
        public long Start;
        public double Duration;
        public Action? Completion;
        public int Frames;
        public long FirstFrame, LastFrame;
        public double MaxGap, LayoutTotal;
        /// Windows moving on the canvas at the same time (Tidy Up).
        public List<(CanvasWindow w, RectD from, RectD to)>? Moves;
    }

    public Canvas(Overlay overlay, string pictureKind)
    {
        this.overlay = overlay;
        pictures = Pictures.Create(overlay.Hwnd, pictureKind);
        ReadScreen();
        overlay.Painter = Paint;
        overlay.Handler = Handle;
        Log.Info($"screen {monitor}, work area {work}, dpi {GetDpiForWindow(overlay.Hwnd)}");
        tray = new Tray(overlay.Hwnd);
        panel = MakePanel();
        updater = new Updater(Post) { OnReady = UpdateReady };
        events = new WinEvents(OnWindowEvent);
        desktopInput = new DesktopInput(overlay.Hwnd);
        // Told when the screen locks and the displays sleep (see Handle).
        if (!WTSRegisterSessionNotification(overlay.Hwnd, 0 /* NOTIFY_FOR_THIS_SESSION */))
            Log.Info($"not told of the screen locking ({Marshal.GetLastPInvokeError()})");
        if (RegisterPowerSettingNotification(overlay.Hwnd, GUID_CONSOLE_DISPLAY_STATE, 0 /* DEVICE_NOTIFY_WINDOW_HANDLE */) == 0)
            Log.Info($"not told of the displays sleeping ({Marshal.GetLastPInvokeError()})");
        lastFocusedWindow = GetForegroundWindow();
    }

    public bool IsAnimating => animation != null;

    /// The primary screen and its work area (or, with `screen W H`, a pretend smaller one at its
    /// top-left).
    void ReadScreen()
    {
        (monitor, work) = PrimaryMonitor();
        dpi = PrimaryDpi();
        otherMonitors = Monitors().Where(m => !m.primary).Select(m => m.monitor).Concat(pretendMonitors).ToList();
        if (screenOverride is SizeD o)
        {
            monitor = new RECT(monitor.Left, monitor.Top, monitor.Left + (int)o.W, monitor.Top + (int)o.H);
            work = new RECT(work.Left, work.Top, Math.Min(work.Right, monitor.Right), Math.Min(work.Bottom, monitor.Bottom));
        }
    }
    Vec ViewSize => new(monitor.Width, monitor.Height);
    RectD View => new(0, 0, monitor.Width, monitor.Height);

    // MARK: Windows

    /// Brings the window list up to date. At 100%, a window found somewhere other than where we
    /// put it was moved by someone else, and its canvas spot follows it. Returns the windows that
    /// came and went.
    public (List<CanvasWindow> added, List<CanvasWindow> removed) Sync()
    {
        var added = new List<CanvasWindow>();
        ownedArrived.Clear();
        ownedLeft.Clear();
        var admin = new List<nint>();
        var skipped = new Dictionary<nint, string>();
        var found = CanvasWindow.Scan(admin, skipped); // topmost first
        NoteAdminWindows(admin);
        NoteSkipped(skipped);
        var known = windows.ToDictionary(w => w.Hwnd);
        var next = new List<CanvasWindow>(found.Count);
        for (int i = found.Count - 1; i >= 0; i--)
        {
            nint h = found[i];
            if (!known.TryGetValue(h, out var w))
            {
                // A window that turns up on another monitor is left alone (the Mac takes on only
                // windows on its screen), unless it's one Expanse had: minimised, or parked by the
                // Expanse that handed over (saved by its handle). One off every screen is taken on:
                // left alone it would be out of reach.
                if (OnOtherMonitorOnly(Dwm.FrameBounds(h)) && !departed.ContainsKey(h) && !savedPool.Any(e => e.Hwnd == h))
                {
                    if (elsewhere.Add(h)) Log.Info($"window {CanvasWindow.Describe(h)} is on another monitor: left alone");
                    continue;
                }
                elsewhere.Remove(h);
                if (departed.TryGetValue(h, out var back))
                {
                    // Back from being minimised or hidden: the same window, with everything known
                    // about it (where it was before Expanse moved it, its home spot, the size you
                    // chose, maximised). Arrive puts it back at its spot.
                    w = back;
                    w.Title = Title(h);
                    var f = w.ReadScreenFrame();
                    w.Frame = w.Frame with { W = f.Width, H = f.Height };
                    w.Placed = null;
                    if (IsZoomed(h)) (w.Maximised, w.RestoredByUs) = (true, false);
                    Log.Info($"window {w} is back");
                    added.Add(w);
                    next.Add(w);
                    continue;
                }
                w = new CanvasWindow(h) { Maximised = IsZoomed(h) };
                w.Frame = ScreenToCanvas(w.ReadScreenFrame());
                w.Preferred = w.Frame.Size;
                Log.Info($"window {w} at {w.Frame}");
                // Waited for since it first showed: it's a new window, placed as one (see Arrive).
                if (pendingWindows.Remove(h)) shownRecently.Add(h);
                added.Add(w);
            }
            else
            {
                w.Title = Title(h);
                var f = w.ReadScreenFrame();
                if (!active)
                {
                    bool zoomed = IsZoomed(h);
                    bool maximiseChanged = zoomed != w.Maximised && !w.RestoredByUs;
                    if (maximiseChanged)
                    {
                        w.Maximised = zoomed;
                        w.NormalRect = null;
                        Log.Info($"window {w} {(zoomed ? "maximised" : "restored from maximised")}");
                    }
                    var size = new SizeD(f.Width, f.Height);
                    // A VM or remote-screen window: the size its app gives it is the size chosen.
                    if (w.SizesItself && !suspendTracking && size != w.Preferred) w.Preferred = size;
                    bool ours = w.LastSized is SizeD l && Math.Abs(l.W - size.W) < 2 && Math.Abs(l.H - size.H) < 2;
                    // Dragging an edge, or a resize right after your click or key press in the window's
                    // app (Snap from Win+arrows or a snap layout, a tool like FancyZones, an app's own
                    // zoom) that Expanse didn't cause: the size you chose. Maximising isn't a size.
                    bool yours = userSized.Contains(h) || (!zoomed && InputSince(Environment.TickCount64 - 1500)
                        && Environment.TickCount64 - w.LastSizedAt > 2000 && ForegroundPid() == w.Pid);
                    if (yours && !ours && !suspendTracking && size != w.Preferred)
                    {
                        Log.Info($"window {w}: you chose {size.W:0}x{size.H:0}");
                        w.Preferred = size;
                        w.LastSized = null;
                    }
                    bool atPlaced = w.Placed is POINT p && p.X == f.Left && p.Y == f.Top;
                    // Your drag, and the move that lands just as you let go: followed even while
                    // displays settle (otherwise the spot stayed where the drag was last seen).
                    bool yourDrag = movingNow == h || userSized.Contains(h);
                    if (maximiseChanged && !suspendTracking && !OnOtherMonitorOnly(f)) KeepTopLeft(w, w.Frame.Origin, f, zoomed);
                    else if (atPlaced) w.Frame = w.Frame with { W = f.Width, H = f.Height };
                    else if (Environment.TickCount64 < w.ArrivingUntil && !yourDrag)
                    {
                        // Just placed as it opened: not you moving it. (Followed, a window lost the
                        // spot it was given, and went back to where its app first put it.)
                        w.Frame = w.Frame with { W = f.Width, H = f.Height };
                        w.Placed = null;
                        commitAfterSync = true;
                    }
                    else if (suspendTracking && !yourDrag)
                    {
                        // A display change: Windows moved it; it goes back where the canvas says.
                        w.Frame = w.Frame with { W = f.Width, H = f.Height };
                        w.Placed = null;
                    }
                    else if (OnOtherMonitorOnly(f))
                    {
                        // You moved it onto another monitor: it's yours there, off the canvas, until
                        // you bring it back. (Off every screen it's still ours: one parked off the
                        // main screen, nudged as Windows rescaled it.)
                        Log.Info($"window {w} moved to another monitor: off the canvas");
                        elsewhere.Add(h);
                        continue;
                    }
                    else
                    {
                        var frame = ScreenToCanvas(f);
                        if (w.Placed != null) Log.Info($"window {w} moved by someone else: {w.Frame} -> {frame}");
                        var before = w.Frame.Origin;
                        w.Frame = frame;
                        w.Placed = null;
                        NoteUserMove(w, before);
                    }
                }
            }
            next.Add(w);
        }
        var removed = windows.Except(next).ToList();
        foreach (var gone in removed)
        {
            // Still there, just minimised, hidden or cloaked: it'll come back to its spot.
            if (elsewhere.Contains(gone.Hwnd)) { }
            else if (IsWindow(gone.Hwnd)) departed[gone.Hwnd] = gone;
            else if (initialSyncDone) justGone.Add((Environment.TickCount64, Away(LayoutStore.Entry(gone))));
            if (!elsewhere.Contains(gone.Hwnd)) Log.Info($"window {gone} {(IsWindow(gone.Hwnd) ? "left the canvas for now" : "gone")}");
            ownedLeft.AddRange(gone.Owned);
            gone.Owned.Clear();
        }
        foreach (var h in departed.Keys.Where(h => !IsWindow(h)).ToList()) departed.Remove(h);
        windows.Clear();
        windows.AddRange(next);
        SyncOwned();
        return (added, removed);
    }

    /// Dialogs and other owned windows, onto their owners (see CanvasWindow.Owner). At 100% each
    /// is read from the screen unless it and its owner are where Expanse put them: you or the app
    /// moved it, or its owner (which Windows doesn't move it with). Zoomed out they keep their
    /// place by their owner.
    void SyncOwned()
    {
        var byHwnd = windows.ToDictionary(w => w.Hwnd);
        var found = new Dictionary<CanvasWindow, List<CanvasWindow>>();
        foreach (var (h, root) in CanvasWindow.ScanOwned()) // topmost first
        {
            if (!byHwnd.TryGetValue(root, out var owner)) continue;
            var o = owner.Owned.FirstOrDefault(x => x.Hwnd == h);
            if (o == null)
            {
                o = new CanvasWindow(h) { Owner = owner };
                o.Frame = ScreenToCanvas(o.ReadScreenFrame());
                Log.Info($"dialog {o} of {owner} at {o.Frame}");
                KeepWithOwner(o);
                ownedArrived.Add(o);
            }
            else
            {
                o.Title = Title(h);
                var f = o.ReadScreenFrame();
                bool atPlaced = o.Placed is POINT p && p.X == f.Left && p.Y == f.Top;
                if (!active && suspendTracking) o.Placed = null; // a display change: it goes back by its owner
                if (!active && !suspendTracking && (!atPlaced || owner.Placed == null))
                {
                    o.Frame = ScreenToCanvas(f);
                    o.Placed = null;
                }
                else o.Frame = o.Frame with { W = f.Width, H = f.Height };
            }
            if (!found.TryGetValue(owner, out var list)) found[owner] = list = new();
            list.Add(o);
        }
        foreach (var w in windows)
        {
            var now = found.TryGetValue(w, out var list) ? Enumerable.Reverse(list).ToList() : new();
            foreach (var gone in w.Owned.Except(now))
            {
                Log.Info($"dialog {gone} closed");
                ownedLeft.Add(gone);
            }
            w.Owned.Clear();
            w.Owned.AddRange(now);
        }
    }

    /// A new dialog nowhere near its owner, while the owner is off screen (or zoomed out,
    /// anywhere): the app put it where you'd see it (Windows centres a message box on the screen
    /// when its owner isn't on one), but it belongs with its owner, so it goes in the middle of
    /// it. Focus on it then glides there with its owner (FocusSettled).
    void KeepWithOwner(CanvasWindow o)
    {
        var owner = o.Owner!;
        if (o.Frame.Intersects(owner.Frame)) return;
        if (!active && View.Contains(camera.ToView(owner.Frame))) return;
        o.Frame = o.Frame with { X = Layout.Round(owner.Frame.MidX - o.Frame.W / 2), Y = Layout.Round(owner.Frame.MidY - o.Frame.H / 2) };
        Log.Info($"dialog {o} opened away from {owner}: moved onto it, {o.Frame}");
        if (!active) Place(o);
    }

    /// The canvas window `hwnd` is, or the one it belongs to (a dialog's owner).
    CanvasWindow? CanvasWindowOf(nint hwnd)
    {
        if (hwnd == 0) return null;
        nint root = CanvasWindow.RootOwner(hwnd);
        return windows.FirstOrDefault(w => w.Hwnd == hwnd) ?? windows.FirstOrDefault(w => w.Hwnd == root);
    }

    /// `w`'s canvas frame changed: its picture, and its dialogs', follow.
    void PictureMoved(CanvasWindow w)
    {
        foreach (var x in w.WithOwned()) pictures.Moved(x, camera, View);
    }

    /// Every picture, bottom-most first: each window, then its dialogs.
    List<CanvasWindow> Stack() => windows.SelectMany(w => w.WithOwned()).ToList();

    /// The first sync: windows already open stay where they are.
    /// The first sync: the layout saved last time comes back (Mac: the first window scan). The
    /// camera first, so windows it doesn't know keep their real position; then each window it
    /// does goes back to its spot.
    public void Start()
    {
        SetTimer(overlay.Hwnd, HotCornerTimer, 33, 0); // the hot corner's poll, 30 times a second
        updater.Start(() => settings.CheckForUpdates);
        Layout.Gap = settings.ValidGap;
        ReadScreen();
        saved = LayoutStore.Load();
        if (saved != null) LayoutStore.ToDpi(saved, dpi);
        canvasDpi = dpi;
        // Saved windows go back where you last saw them, moved only if this screen differs.
        if (fittedView == null && saved?.FittedWidth is double fw && saved.FittedHeight is double fh) fittedView = new SizeD(fw, fh);
        savedPool = saved?.Windows.ToList() ?? new();
        if (saved != null)
        {
            camera = Camera.Centered(new Vec(saved.CenterX, saved.CenterY), 1, ViewSize);
            camera.Origin = new Vec(Layout.Round(camera.Origin.X), Layout.Round(camera.Origin.Y));
        }
        Sync();
        if (saved?.HandOver == true) Originals.Adopt(windows);
        var open = OpenKeys();
        var strangers = windows.Where(w => !TakeSavedSpot(w, open)).ToList();
        int restored = windows.Count - strangers.Count;
        // Saved on another screen, perhaps: fitted to this one from the home layout.
        if (restored > 0) FitLayoutToScreen(tidy: false, rederiving: new HashSet<nint>());
        // Windows the saved layout has no spot for (opened since, or closed before a restart and
        // opened again as you signed in) go beside what's in view, as a window opened later would:
        // not where Windows put them, on top of the layout coming back.
        if (restored > 0) PlaceStrangers(strangers);
        int moved = Commit();
        Log.Info(saved == null ? "no saved layout" : $"saved layout: {restored} of {windows.Count} windows back at their spots ({moved} moved)");
        initialSyncDone = true;
        restartSpotsUntil = Environment.TickCount64 + RestartSpotsFor;
        SetTimer(overlay.Hwnd, LetGoTimer, (uint)RestartSpotsFor + 1000, 0);
        Save();
    }

    /// Windows found at launch that the saved layout has no spot for: each in a free spot beside the
    /// restored window most in view. They're moved out of the way first, so that where Windows had
    /// them doesn't take up the spots.
    void PlaceStrangers(List<CanvasWindow> strangers)
    {
        if (strangers.Count == 0) return;
        var visible = camera.ToCanvas(new RectD(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height));
        double Shown(CanvasWindow w)
        {
            double width = Math.Min(w.Frame.Right, visible.Right) - Math.Max(w.Frame.X, visible.X);
            double height = Math.Min(w.Frame.Bottom, visible.Bottom) - Math.Max(w.Frame.Y, visible.Y);
            return width > 0 && height > 0 ? width * height : 0;
        }
        var anchor = windows.Except(strangers).MaxBy(Shown);
        foreach (var w in strangers) w.Frame = w.Frame with { X = -1e7, Y = -1e7 };
        foreach (var w in strangers)
        {
            var others = windows.Where(x => x != w).Select(x => x.Frame).ToList();
            var target = anchor?.Frame.Center ?? camera.Center(ViewSize);
            if (Layout.FreeSpot(w.Frame.Size, anchor?.Frame, others, target, visible, onScreenOnly: false) is not Vec o)
            {
                w.Frame = w.Frame with { X = target.X - w.Frame.W / 2, Y = target.Y - w.Frame.H / 2 };
                continue;
            }
            w.Frame = w.Frame with { X = o.X, Y = o.Y };
            w.Home = null;
            Log.Info($"placed {w} at {o.X:0},{o.Y:0}{(anchor != null ? $" beside {anchor}" : "")}: the saved layout has no spot for it");
        }
    }

    /// The restart is over (see restartSpotsUntil): saved spots of windows that haven't come back
    /// go, so a window opened later is placed beside you. Windows still out of view keep theirs.
    void LetGoOfSavedSpots()
    {
        if (Environment.TickCount64 < restartSpotsUntil) return; // resumed since, which starts again
        int before = savedPool.Count;
        savedPool.RemoveAll(e => !LayoutStore.IsOpen(e));
        if (savedPool.Count == before) return;
        Log.Info($"let go of {before - savedPool.Count} saved window spots; {savedPool.Count} still out of view");
        ScheduleSave();
    }

    static SavedWindow Away(SavedWindow e)
    {
        e.Away = true;
        return e;
    }

    /// Says once, in the log, why a window that's on screen isn't on the canvas, so one that wasn't
    /// picked up can be explained afterwards; and keeps looking at it for its first minute, every
    /// 2 s: nothing says when a window its app was still setting up becomes an ordinary one.
    void NoteSkipped(Dictionary<nint, string> skipped)
    {
        if (loggedSkips.Count > 5000) loggedSkips.Clear();
        long now = Environment.TickCount64;
        foreach (var (h, why) in skipped)
        {
            if (loggedSkips.Add(h)) Log.Info($"not on the canvas: {CanvasWindow.Describe(h)}: {why}");
            if (initialSyncDone) pendingWindows.TryAdd(h, now);
        }
        foreach (var h in pendingWindows.Keys.Where(h => !skipped.ContainsKey(h) && !IsWindowVisible(h)).ToList()) pendingWindows.Remove(h);
        if (pendingWindows.Values.Any(at => now - at < 60_000)) SetTimer(overlay.Hwnd, PendingScanTimer, 2000, 0);
        else KillTimer(overlay.Hwnd, PendingScanTimer);
    }

    HashSet<(long, uint)> OpenKeys() =>
        windows.Concat(departed.Values).Select(w => ((long)w.Hwnd, w.Pid)).ToHashSet();

    /// Its saved spot, if the last run had one for it (see LayoutStore.TakeMatch).
    bool TakeSavedSpot(CanvasWindow w, ISet<(long, uint)> open)
    {
        if (LayoutStore.TakeMatch(w, open, savedPool) is not SavedWindow e) return false;
        w.Frame = w.Frame with { X = e.X, Y = e.Y };
        if (e.PW is double pw && e.PH is double ph && pw > 0) w.Preferred = new SizeD(pw, ph);
        if (e.HX is double hx && e.HY is double hy) w.Home = new Vec(hx, hy);
        return true;
    }

    // MARK: Saving

    const nint SaveTimer = 3, LetGoTimer = 11, PowerOffTimer = 12, PendingScanTimer = 13;
    bool savePending;

    /// A second after the first change, so a burst of changes (a glide, a drag) is one save. Not
    /// after the last: while changes kept coming, it was put off each time, and a size you'd just
    /// chosen could be lost. As on the Mac.
    void ScheduleSave()
    {
        if (!initialSyncDone || paused || savePending) return;
        savePending = true;
        SetTimer(overlay.Hwnd, SaveTimer, 1000, 0);
    }

    /// `cleanExit`: windows are about to be put back where they were (quit, pause). `handOver`:
    /// they're staying put for the next Expanse (HandOver).
    void Save(bool cleanExit = false, bool handOver = false)
    {
        if (paused || !initialSyncDone) return;
        HomeFromCanvas();
        // Windows of apps that quit moments ago, newest first, in case this is a restart (see
        // justGone); their spots go if it isn't, half a minute on.
        long now = Environment.TickCount64;
        justGone.RemoveAll(g => now - g.at > JustGoneKept);
        var quit = Enumerable.Reverse(justGone).Where(g => Kernel32.Started(g.spot.Pid) == null).Select(g => g.spot);
        // Windows away (minimised, hidden) keep their spots too, and so do saved ones not open now.
        var layout = new SavedLayout
        {
            CenterX = camera.Center(ViewSize).X, CenterY = camera.Center(ViewSize).Y, CleanExit = cleanExit, HandOver = handOver,
            Dpi = canvasDpi,
            FittedWidth = fittedView?.W, FittedHeight = fittedView?.H,
            Windows = windows.Select(LayoutStore.Entry)
                .Concat(quit)
                .Concat(departed.Values.Where(w => IsWindow(w.Hwnd)).Select(w => Away(LayoutStore.Entry(w))))
                .Concat(savedPool.Take(60).Select(Away)).ToList(),
        };
        string? before = lastSavedJson;
        lastSavedJson = LayoutStore.Save(layout, lastSavedJson);
        // Not with nothing on the canvas: an empty picture would push out an earlier layout worth
        // going back to.
        if (lastSavedJson != before && DateTime.Now - lastSnapshotAt >= LayoutStore.SnapshotSpacing && windows.Count > 0) Snapshot(layout);
        lastLayout = layout;
    }

    /// A snapshot now, because you asked, however recent the last one.
    public void TakeSnapshot()
    {
        Save();
        if (lastLayout != null && windows.Count > 0) Snapshot(lastLayout);
    }

    void Snapshot(SavedLayout layout)
    {
        LayoutStore.SaveSnapshot(layout);
        lastSnapshotAt = DateTime.Now;
        Log.Info("layout snapshot taken");
    }

    // MARK: The home layout

    /// How far short of the size asked for a window can end up because its app rounds sizes
    /// (a terminal to whole character cells): that's still the chosen size, not one shrunk for a
    /// smaller screen. Shrinking to fit a screen takes far more.
    const double AppRounding = 32;
    /// True while the canvas is a tightened version of the home layout: some window is smaller
    /// than its chosen size because this screen is smaller.
    bool IsDerived => windows.Any(w => !w.Maximised && !w.SizesItself && w.Preferred.W > 0 &&
        (w.Frame.W < w.Preferred.W - AppRounding || w.Frame.H < w.Preferred.H - AppRounding));

    /// While no window is shrunk for a smaller screen, the canvas layout is the home layout. Not
    /// while the screen is changing (windows are still being shuffled).
    void HomeFromCanvas()
    {
        if (!IsDerived && !suspendTracking) foreach (var w in windows) w.Home = w.Frame.Origin;
    }

    /// You moved a window (dragging its picture, or for real). On the big screen its new spot is
    /// its home spot, straight away: anything that fits the layout from home spots before the next
    /// save (Tidy Up, a window coming back) would otherwise put it back. On a smaller screen its
    /// home spot keeps the gaps it now has to its neighbours (see HomeSpot), so the move survives
    /// going back to the big screen.
    void NoteUserMove(CanvasWindow w, Vec before)
    {
        // Where you put it is where it goes: no push left for the next fit to take back.
        w.FitPush = default;
        if (!IsDerived)
        {
            if (!suspendTracking) w.Home = w.Frame.Origin;
            return;
        }
        int i = windows.IndexOf(w);
        if (i >= 0) w.Home = HomeSpot(i, windows.Select(FittedFrame).ToArray());
    }

    /// The work area the layout was last fitted to (see FitLayoutToScreen); none before the first.
    SizeD? fittedView;
    SizeD WorkSize => new(work.Width, work.Height);

    /// A window's size in the home layout: the size you chose, or for one that sizes itself (a VM)
    /// or is maximised, the size it is.
    static SizeD HomeSize(CanvasWindow w) => w.SizesItself || w.Maximised || w.Preferred.W <= 0 ? w.Frame.Size : w.Preferred;

    /// The size fitting gives a window on a work area of `view`: the size you chose, capped at it.
    static SizeD FittedSize(CanvasWindow w, SizeD view) =>
        w.SizesItself || w.Maximised ? w.Frame.Size : Layout.Cap(w.Preferred.W > 0 ? w.Preferred : w.Frame.Size, view);

    /// Where the last fit had the window, before pushing it clear of overlaps, at the size that fit
    /// gave it: Windows squeezing windows during a display change doesn't count.
    RectD FittedFrame(CanvasWindow w)
    {
        var size = fittedView is SizeD v ? FittedSize(w, v) : w.Frame.Size;
        return new RectD(w.Frame.X - w.FitPush.X, w.Frame.Y - w.FitPush.Y, size.W, size.H);
    }

    RectD[] HomeFrames(IReadOnlyList<RectD> here) => windows.Select((w, j) =>
    {
        var o = w.Home ?? here[j].Origin;
        var size = HomeSize(w);
        return new RectD(o.X, o.Y, size.W, size.H);
    }).ToArray();

    /// A home spot for window `i` that puts it back where it is here (`here`, see FittedFrame): it
    /// keeps what Layout.Derive keeps (see Layout.AnchorOf), measured here and applied to the
    /// anchor's home spot. The inverse of Derive, for a window whose canvas spot came from this
    /// screen rather than from the home layout.
    Vec HomeSpot(int i, IReadOnlyList<RectD> here)
    {
        var home = HomeFrames(here);
        // Along x; for y the same, transposed. Of equally near windows (two stacked with their
        // right edges lined up here, say), the one that puts it furthest along: clear of all of
        // them at home, where they may differ in size.
        double Along(IReadOnlyList<RectD> hereF, IReadOnlyList<RectD> homeF)
        {
            var r = hereF[i];
            var spots = Layout.Anchors(i, hereF).Select(a => a.Edge
                ? homeF[a.Index].X + r.X - hereF[a.Index].X
                : homeF[a.Index].Right + r.X - hereF[a.Index].Right).ToList();
            return Layout.Round(spots.Count > 0 ? spots.Max() : r.X);
        }
        return new Vec(Along(here, home), Along(here.Select(r => r.Transposed).ToArray(), home.Select(r => r.Transposed).ToArray()));
    }

    /// Windows whose home spot doesn't explain where they are: opened while the screen was smaller
    /// (no home spot yet), left where they were when a window beside them closed (the layout would
    /// close up around it), moved before home spots followed neighbours, or overlapping a window
    /// in the home layout that they're clear of here. A bigger screen would move them by the wrong
    /// amount, or leave them where they are while their neighbours grow over them. Each gets a home
    /// spot from its neighbours here instead (see HomeSpot), so it moves along with them.
    void RehomeStrays()
    {
        var here = windows.Select(FittedFrame).ToArray();
        var hereT = here.Select(r => r.Transposed).ToArray();
        var sizes = windows.Select(w => fittedView is SizeD v ? FittedSize(w, v) : w.Frame.Size).ToArray();
        var rehomed = new HashSet<int>();
        // A new home spot can change which windows another one is anchored to, so again until
        // nothing changes (a few rounds at most).
        for (int round = 0; round < 4; round++)
        {
            var home = HomeFrames(here);
            var strays = round == 0 ? Enumerable.Range(0, windows.Count).Where(k => windows[k].Home == null).ToHashSet() : new HashSet<int>();
            for (int i = 0; i < windows.Count; i++)
                for (int j = i + 1; j < windows.Count; j++)
                {
                    if (!home[i].Inset(0.5, 0.5).Intersects(home[j]) || here[i].Inset(0.5, 0.5).Intersects(here[j])) continue;
                    // The one below (or, side by side, on the right) is the one out of place.
                    bool stacked = here[i].Bottom <= here[j].Y + 0.5 || here[j].Bottom <= here[i].Y + 0.5;
                    strays.Add(stacked ? (here[j].Y > here[i].Y ? j : i) : (here[j].X > here[i].X ? j : i));
                }
            var derived = Layout.Derive(home, sizes);
            var homeT = home.Select(r => r.Transposed).ToArray();
            for (int i = 0; i < windows.Count; i++)
                if (derived[i].DistanceTo(here[i].Origin) >= 1
                    || !Layout.IsNearest(Layout.AnchorOf(i, home), i, here)
                    || !Layout.IsNearest(Layout.AnchorOf(i, homeT), i, hereT))
                    strays.Add(i);
            // Left to right and top to bottom, so a stray next to another stray measures from its
            // new spot; twice, for one anchored to a stray further on.
            var order = strays.OrderBy(k => here[k].X).ThenBy(k => here[k].Y).ToList();
            bool changed = false;
            for (int pass = 0; pass < 2; pass++)
                foreach (int i in order)
                {
                    var spot = HomeSpot(i, here);
                    if (windows[i].Home is Vec h && h.DistanceTo(spot) < 1) continue;
                    windows[i].Home = spot;
                    rehomed.Add(i);
                    changed = true;
                }
            if (!changed) break;
        }
        if (rehomed.Count > 0) Log.Info($"re-homed {rehomed.Count} windows: {string.Join(", ", rehomed.Order().Select(k => windows[k]))}");
    }

    /// Fit the layout to this screen without rebuilding it (the Mac's fitLayoutToScreen). Sizes:
    /// what you chose, capped at the work area. Positions: the home layout, tightened by however
    /// much windows shrank, so every gap (inside groups and between them) keeps its size
    /// (Layout.Derive); on the big screen that's the home layout exactly. With `tidy`, the home
    /// layout itself is tidied first (Layout.TidyUp).
    /// `rederiving`: the windows placed from their home spots; null for all of them. The rest keep
    /// where you see them, moved only as far as the screen change since the last fit moves their
    /// spot in the derived layout. Re-deriving everything would also undo whatever the layout
    /// picked up since then (windows opening and closing change the derived layout), and every
    /// window would jump.
    /// `rehoming`: false when the home spots were just set (see RestoreLayout), so RehomeStrays
    /// doesn't rework them.
    void FitLayoutToScreen(bool tidy, IReadOnlySet<nint>? rederiving = null, bool rehoming = true)
    {
        if (rehoming) RehomeStrays();
        var view = WorkSize;
        var home = windows.Select(w =>
        {
            var o = w.Home ?? w.Frame.Origin;
            var size = HomeSize(w);
            return new RectD(o.X, o.Y, size.W, size.H);
        }).ToArray();
        if (tidy)
        {
            Layout.TidyUp(home);
            for (int i = 0; i < windows.Count; i++) windows[i].Home = new Vec(Layout.Round(home[i].X), Layout.Round(home[i].Y));
        }
        // Maximised windows are the size Windows gives them (see Place).
        foreach (var w in windows.Where(w => !w.Maximised && !w.SizesItself))
        {
            var chosen = w.Preferred.W > 0 ? w.Preferred : w.Frame.Size;
            var target = Layout.Cap(chosen, view);
            if (Math.Abs(target.W - w.Frame.W) <= 1 && Math.Abs(target.H - w.Frame.H) <= 1) continue;
            var actual = ResizeReal(w, target);
            Log.Info($"fit size {w} {w.Frame.W:0}x{w.Frame.H:0} -> {actual.W:0}x{actual.H:0}");
            // Asked for the size you chose and the app came as close as it goes: that's the chosen
            // size from now on, rather than asking again at every fit.
            if (chosen.W <= view.W && chosen.H <= view.H &&
                Math.Abs(actual.W - target.W) <= AppRounding && Math.Abs(actual.H - target.H) <= AppRounding)
                w.Preferred = actual;
            w.Frame = w.Frame with { W = actual.W, H = actual.H };
        }
        // A little off its home size, when that fits the screen, is an app rounding, not a smaller
        // screen: counted as home, or the windows beyond it would creep every time the screen changes.
        var sizes = windows.Select((w, i) =>
            home[i].W <= view.W && home[i].H <= view.H
            && Math.Abs(w.Frame.W - home[i].W) <= AppRounding && Math.Abs(w.Frame.H - home[i].H) <= AppRounding
                ? home[i].Size : w.Frame.Size).ToList();
        var origins = Layout.Derive(home, sizes);
        if (rederiving != null && !tidy && fittedView is SizeD last)
        {
            // Worked out from the screen sizes rather than measured, so a round trip between two
            // screens comes back exactly. Last fit's push apart is taken back first: on this
            // screen there may be no overlap to push.
            var before = Layout.Derive(home, windows.Select(w => FittedSize(w, last)).ToList());
            var after = Layout.Derive(home, windows.Select(w => FittedSize(w, view)).ToList());
            for (int i = 0; i < windows.Count; i++)
            {
                var w = windows[i];
                if (rederiving.Contains(w.Hwnd)) continue;
                origins[i] = new Vec(w.Frame.X - w.FitPush.X + after[i].X - before[i].X,
                                     w.Frame.Y - w.FitPush.Y + after[i].Y - before[i].Y);
            }
        }
        var frames = origins.Select((o, i) => new RectD(o.X, o.Y, windows[i].Frame.W, windows[i].Frame.H)).ToArray();
        // Only overlaps this screen caused, pushed apart to the standard gap. Windows you have
        // overlapping in the home layout stay that way (pushing them apart would push everything
        // below and to the right too, and the move would stick when you're back on the big screen).
        Layout.Separate(frames, Layout.Gap, onlyOverlaps: true, keep: Layout.OverlappingPairs(home));
        for (int i = 0; i < windows.Count; i++) windows[i].FitPush = new Vec(frames[i].X - origins[i].X, frames[i].Y - origins[i].Y);
        fittedView = view;
        int moved = 0;
        for (int i = 0; i < windows.Count; i++)
        {
            var o = new Vec(Layout.Round(frames[i].X), Layout.Round(frames[i].Y));
            if (o.DistanceTo(windows[i].Frame.Origin) >= 1)
            {
                moved++;
                if (tidy) Log.Info($"tidy moved {windows[i]} by {o.X - windows[i].Frame.X:0}, {o.Y - windows[i].Frame.Y:0}");
            }
            windows[i].Frame = windows[i].Frame with { X = o.X, Y = o.Y };
        }
        Log.Info($"layout fitted: {moved} of {windows.Count} windows moved, derived={IsDerived}");
    }

    /// Shrinks a window that doesn't fit the screen, or grows it back toward the size you chose,
    /// before going to it (the Mac's fitToScreen).
    void FitToScreen(CanvasWindow w)
    {
        if (w.Preferred.W <= 0 || w.Maximised || w.SizesItself) return;
        var target = Layout.Cap(w.Preferred, WorkSize);
        if (Math.Abs(target.W - w.Frame.W) <= 1 && Math.Abs(target.H - w.Frame.H) <= 1) return;
        var actual = ResizeReal(w, target);
        Log.Info($"resize {w} {w.Frame.W:0}x{w.Frame.H:0} -> {actual.W:0}x{actual.H:0}");
        var c = w.Frame.Center;
        w.Frame = new RectD(c.X - actual.W / 2, c.Y - actual.H / 2, actual.W, actual.H);
    }

    /// Resizes the real window (its visible frame to `size`). Synchronous, to read back what the
    /// app accepted; a hung app is left alone.
    SizeD ResizeReal(CanvasWindow w, SizeD size)
    {
        if (IsHungAppWindow(w.Hwnd) || IsZoomed(w.Hwnd) || w.SizesItself) return w.Frame.Size;
        int width = (int)size.W + w.Insets.Left + w.Insets.Right, height = (int)size.H + w.Insets.Top + w.Insets.Bottom;
        SetWindowPos(w.Hwnd, 0, 0, 0, width, height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE);
        var f = w.ReadScreenFrame();
        var actual = new SizeD(f.Width, f.Height);
        w.LastSized = actual;
        w.LastSizedAt = Environment.TickCount64;
        if (active)
        {
            // Its picture at the new size; the caller decides where the frame goes.
            var before = w.Frame;
            w.Frame = before with { W = actual.W, H = actual.H };
            pictures.Resized(w);
            w.Frame = before;
        }
        return actual;
    }

    // MARK: Display changes

    const nint RelayoutTimer = 4, FinalRelayoutTimer = 5, SettleTimer = 6;

    /// The screen changed (resolution, scale, taskbar): the window you're in is noted, then once
    /// Windows has finished moving windows about, everything is fitted to the new screen from the
    /// home layout, with that window in the middle. A second pass catches windows moved late;
    /// moves until things settle are put back, not followed. As on the Mac.
    void DisplaysChanging(int delayMs = 1000)
    {
        if (paused) return;
        DisplaysWillChange();
        SetTimer(overlay.Hwnd, RelayoutTimer, (uint)delayMs, 0);
        SetTimer(overlay.Hwnd, FinalRelayoutTimer, (uint)delayMs + 1500, 0);
    }

    /// Windows is about to move windows about (or the lock screen hides them): the window you're
    /// in is noted, and moves aren't followed until a relayout has settled.
    void DisplaysWillChange()
    {
        if (paused) return;
        centreAfterResize ??= CanvasWindowOf(GetForegroundWindow()) ?? CanvasWindowOf(lastFocusedWindow);
        suspendTracking = true;
        settleArmed = false;
        KillTimer(overlay.Hwnd, SettleTimer);
        KillTimer(overlay.Hwnd, RelayoutTimer);
        KillTimer(overlay.Hwnd, FinalRelayoutTimer);
    }

    void RelayoutForScreen(bool final)
    {
        if (paused) return;
        // Windows still moving (a glide): wait for them, or they'd land where the old screen wanted.
        if (gliding) { SetTimer(overlay.Hwnd, final ? FinalRelayoutTimer : RelayoutTimer, 500, 0); return; }
        var oldSize = ViewSize;
        ReadScreen();
        if (dpi != canvasDpi)
        {
            ScaleCanvas((double)dpi / canvasDpi);
            canvasDpi = dpi;
        }
        if (ViewSize != oldSize)
        {
            // Whatever was in the middle of the old screen stays in the middle of the new one.
            var centre = camera.Center(oldSize);
            camera = Camera.Centered(centre, camera.Scale, ViewSize);
            if (!active) camera.Origin = new Vec(Layout.Round(camera.Origin.X), Layout.Round(camera.Origin.Y));
            Log.Info($"display changed: {oldSize.X:0}x{oldSize.Y:0} -> {ViewSize.X:0}x{ViewSize.Y:0}, work area {work}");
            screenResized = true;
        }
        // Whatever Windows did to the real windows, every one is placed again.
        foreach (var w in windows) w.Placed = null;
        if (!active)
        {
            if (final) RestoreSizesAndPlace(); else Commit();
        }
        else if (final)
        {
            // Zoomed out, the layout still fits the new screen (the real windows follow on the way
            // out), but there's no window to centre.
            overlay.Show(monitor, activate: false);
            FitLayoutToScreen(tidy: false, rederiving: new HashSet<nint>());
            foreach (var w in windows) PictureMoved(w);
            Relayout();
            screenResized = false;
            centreAfterResize = null;
        }
        if (final)
        {
            settleArmed = true;
            SetTimer(overlay.Hwnd, SettleTimer, 10_000, 0);
        }
    }

    /// Sizes back to what you chose (capped at this screen), the layout fitted from home; then,
    /// if the screen changed size, the window you were in goes in the middle.
    void RestoreSizesAndPlace()
    {
        FitLayoutToScreen(tidy: false, rederiving: new HashSet<nint>());
        if (screenResized && (centreAfterResize is CanvasWindow c && windows.Contains(c) ? c
                : CanvasWindowOf(GetForegroundWindow())) is CanvasWindow w)
        {
            camera = ViewCamera(w);
            viewPlaced = false;
            Log.Info($"display change: centred on {w}");
        }
        screenResized = false;
        centreAfterResize = null;
        int moved = Commit();
        Log.Info($"display change: placed {moved} windows");
        ScheduleSave();
    }

    /// A window that wasn't on the canvas appeared. Back from minimise (or hidden, or another
    /// virtual desktop): to its old spot. New (just shown): into free space beside the window
    /// you were in (Layout.FreeSpot), and the view glides there if that's off screen, as on
    /// the Mac.
    void Arrive(CanvasWindow w)
    {
        if (departed.Remove(w.Hwnd, out var away))
        {
            w.Frame = away.Frame with { W = w.Frame.W, H = w.Frame.H };
            Log.Info($"{w} back at its spot {w.Frame}");
            if (!active) Place(w);
            return;
        }
        if (!initialSyncDone) return;
        // Saved spots are for windows coming back after a restart (see restartSpotsUntil): at launch
        // (see Start), or an app's when that app has just started then. A window an app opens later,
        // or an app you quit and open again, is new: in a spot of its own beside where you are. The
        // same window back from out of view always has its own.
        bool mayTakeSavedSpot = (Environment.TickCount64 < restartSpotsUntil && JustStarted(w.Pid))
            || savedPool.Any(e => e.Hwnd == w.Hwnd && e.Pid == w.Pid);
        const long ArrivingFor = 3000;
        if (mayTakeSavedSpot && TakeSavedSpot(w, OpenKeys()))
        {
            w.ArrivingUntil = Environment.TickCount64 + ArrivingFor;
            // An app opened now that had windows last time: quietly back to their spot (focus
            // decides whether the view goes there), as on the Mac.
            Log.Info($"{w} back at its saved spot {w.Frame}");
            // It comes with the spot and size of the screen it was saved on: fitted to this one,
            // only it placed from its home spot (the windows already here stay where you see them).
            FitLayoutToScreen(tidy: false, rederiving: new HashSet<nint> { w.Hwnd });
            if (!active) Commit();
            return;
        }
        if (mayTakeSavedSpot && LayoutStore.LargerSpot(w, OpenKeys(), savedPool) is SavedWindow spot)
        {
            // An app opening again shows a small box first (an update or loading screen): it goes
            // in the middle of where the app's window was, which the window itself takes when it
            // comes, so the view doesn't go somewhere else in between.
            double sw = spot.PW ?? spot.W, sh = spot.PH ?? spot.H;
            w.Frame = w.Frame with { X = Layout.Round(spot.X + sw / 2 - w.Frame.W / 2), Y = Layout.Round(spot.Y + sh / 2 - w.Frame.H / 2) };
            w.ArrivingUntil = Environment.TickCount64 + ArrivingFor;
            Log.Info($"{w} is a small window of an app opening again: centred on its window's spot");
            if (!active) Place(w);
            return;
        }
        if (!shownRecently.Contains(w.Hwnd)) return;
        var anchor = windows.FirstOrDefault(x => x.Hwnd == lastFocusedWindow && x != w);
        var visible = camera.ToCanvas(new RectD(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height));
        var others = windows.Where(x => x != w).Select(x => x.Frame).ToList();
        var target = anchor?.Frame.Center ?? camera.Center(ViewSize);
        if (Layout.FreeSpot(w.Frame.Size, anchor?.Frame, others, target, visible, onScreenOnly: !settings.AutoCentre) is not Vec o) return;
        w.Frame = w.Frame with { X = o.X, Y = o.Y };
        w.ArrivingUntil = Environment.TickCount64 + ArrivingFor;
        Log.Info($"placed new window {w} at {o.X:0},{o.Y:0}{(anchor != null ? $" beside {anchor}" : "")}");
        if (active) return; // its picture goes there; the window follows at the hand-back
        // Displays changing (an app opened just after unlocking, say): it has its spot on the canvas,
        // and the real window goes there with the rest once the layout is back in place.
        if (suspendTracking && !Settling) return;
        if (visible.Contains(w.Frame)) Place(w);
        else Glide(w, sync: false); // a sync now would read it back from where the app opened it
    }

    /// Canvas = screen - monitor origin + the 100% camera's origin. Zoomed out, the real windows
    /// are still where the camera you zoomed out from put them.
    RectD ScreenToCanvas(RECT f)
    {
        var origin = active ? liveOrigin : camera.Origin;
        return new(f.Left - monitor.Left + origin.X, f.Top - monitor.Top + origin.Y, f.Width, f.Height);
    }

    CanvasWindow? WindowAt(Vec viewPoint)
    {
        // A dialog's picture counts as its owner's.
        for (int i = windows.Count - 1; i >= 0; i--)
            if (windows[i].WithOwned().Any(w => camera.ToView(w.Frame).Contains(viewPoint))) return windows[i];
        return null;
    }

    CanvasWindow? Find(string query)
    {
        if (query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(query[2..], System.Globalization.NumberStyles.HexNumber, null, out long h))
            return windows.FirstOrDefault(w => w.Hwnd == (nint)h);
        return windows.LastOrDefault(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            ?? windows.LastOrDefault(w => w.App.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    void BringToFront(CanvasWindow w)
    {
        if (windows.Count > 0 && windows[^1] == w) return;
        windows.Remove(w);
        windows.Add(w);
        if (active) foreach (var x in w.WithOwned()) pictures.Raise(x);
    }

    // MARK: Live tracking

    const nint SyncTimer = 1, FocusTimer = 2;
    public const int HotkeyCanvas = 1, HotkeyLeft = 2, HotkeyRight = 3, HotkeyUp = 4, HotkeyDown = 5,
        HotkeyCentre = 6, HotkeyAutoCentre = 7;

    /// A window event (see WinEvents). Nothing heavy happens here: comings and goings and moves
    /// are gathered into one sync 50 ms after the last of them, and focus acts where it settles
    /// 120 ms later (it often bounces, as on the Mac).
    void OnWindowEvent(uint ev, nint hwnd)
    {
        if (paused) return;
        bool known = windows.Any(w => w.Hwnd == hwnd || w.Owned.Any(o => o.Hwnd == hwnd));
        switch (ev)
        {
            case EVENT_SYSTEM_FOREGROUND:
                SetTimer(overlay.Hwnd, FocusTimer, 120, 0);
                break;
            case EVENT_OBJECT_NAMECHANGE:
                if (windows.FirstOrDefault(w => w.Hwnd == hwnd) is CanvasWindow named)
                {
                    named.Title = Title(hwnd);
                    if (active && !gliding) Redraw();
                }
                break;
            case EVENT_SYSTEM_MOVESIZESTART:
                movingNow = hwnd;
                break;
            case EVENT_OBJECT_LOCATIONCHANGE:
            case EVENT_SYSTEM_MOVESIZEEND:
                if (ev == EVENT_SYSTEM_MOVESIZEEND && movingNow == hwnd) movingNow = 0;
                // Zoomed out or gliding, windows move because we move them.
                if (known && !active)
                {
                    if (ev == EVENT_SYSTEM_MOVESIZEEND) userSized.Add(hwnd);
                    ScheduleSync();
                }
                // One on another monitor may be coming onto the main screen.
                else if (!active && elsewhere.Contains(hwnd)) ScheduleSync();
                break;
            case EVENT_OBJECT_SHOW:
            case EVENT_OBJECT_UNCLOAKED:
            case EVENT_SYSTEM_MINIMIZEEND:
                if (GetAncestor(hwnd, GA_ROOT) != hwnd) break;
                if (ev == EVENT_OBJECT_SHOW) shownRecently.Add(hwnd);
                else if (ev == EVENT_OBJECT_UNCLOAKED && !known && !departed.ContainsKey(hwnd) && !JustChangedDesktop())
                    shownRecently.Add(hwnd); // a Store app's new window comes out from under a cloak
                ScheduleSync();
                break;
            case EVENT_OBJECT_HIDE:
            case EVENT_OBJECT_DESTROY:
            case EVENT_OBJECT_CLOAKED:
            case EVENT_SYSTEM_MINIMIZESTART:
                // Windows then gives focus to the next window in line (see FocusSettled). Some apps
                // (Notepad) hide a window they're closing first.
                if (ev != EVENT_OBJECT_CLOAKED && windows.Any(w => w.Hwnd == hwnd)) lastGoneAt = Environment.TickCount64;
                if (known) ScheduleSync();
                break;
        }
    }

    /// Windows also uncloak when you switch virtual desktop: those aren't new, just on one Expanse
    /// hasn't seen yet.
    bool JustChangedDesktop()
    {
        int now = VirtualDesktops.Read().current;
        if (now != lastDesktop)
        {
            lastDesktop = now;
            desktopChangedAt = Environment.TickCount64;
        }
        return Environment.TickCount64 - desktopChangedAt < 2000;
    }
    int lastDesktop = VirtualDesktops.Read().current;
    long desktopChangedAt = -10_000;

    void ScheduleSync() => SetTimer(overlay.Hwnd, SyncTimer, 50, 0);

    /// The left mouse button is down: you may be dragging a window, or a tab out of a browser into
    /// a window of its own, and scans wait (see SyncLive).
    static bool ButtonHeld => GetAsyncKeyState(GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON) < 0;

    /// Sync, and zoomed out, pictures for windows that came and none for ones that went.
    void SyncLive()
    {
        if (paused) return;
        if (gliding) { pendingSync = true; return; }
        // Not while the mouse button is down: a tab dragged out of a browser is a new window its app
        // moves with the pointer, and taking it on then moved it from under you. It goes beside the
        // window it came from once you let go.
        bool held = ButtonHeld;
        if (held != scanWaitingForButton)
        {
            scanWaitingForButton = held;
            if (held) Log.Info("scans wait: mouse button held");
        }
        if (held) { SetTimer(overlay.Hwnd, SyncTimer, 100, 0); return; }
        bool wasActive = active;
        var (added, removed) = Sync();
        foreach (var w in added) Arrive(w);
        shownRecently.Clear();
        userSized.Clear();
        if ((suspendTracking || commitAfterSync) && !active) Commit();
        commitAfterSync = false;
        ScheduleSave();
        // An arrival may have started a glide, whose pictures are already up.
        if (!wasActive || gliding || (added.Count == 0 && removed.Count == 0 && ownedArrived.Count == 0 && ownedLeft.Count == 0)) return;
        foreach (var w in removed)
        {
            pictures.Remove(w);
            if (hovered == w) hovered = null;
            selected.Remove(w);
        }
        foreach (var o in ownedLeft) pictures.Remove(o);
        foreach (var w in added) foreach (var x in w.WithOwned()) pictures.Add(x);
        // A dialog opening brings its window to the front, as it does at 100%.
        foreach (var o in ownedArrived.Where(o => !added.Contains(o.Owner!)))
        {
            pictures.Add(o);
            BringToFront(o.Owner!);
        }
        Relayout();
    }

    /// A window got focus at 100%. If it isn't fully on screen (picked from the taskbar or
    /// Alt-Tab while parked, say), glide to it: the Mac's auto-centre. Not when focus comes back
    /// to the window you were already in, from the taskbar, tray or Start menu: on the Mac,
    /// clicking the menu bar never took focus away in the first place.
    ///
    /// What counts is the window in front once focus has settled, not the last event's: a click
    /// on a taskbar button whose window has a dialog up reports the taskbar, then activates the
    /// dialog without an event of its own.
    /// When a canvas window last went away (closed, hidden or minimised; Environment.TickCount64).
    long lastGoneAt = -10_000;

    /// A click or key press since `at` (Environment.TickCount64), as on the Mac: the pointer moving
    /// doesn't count. Clicks come from the mouse hook; any later input that wasn't the mouse's is a
    /// key (or touch, or a pen).
    bool InputSince(long at)
    {
        uint since = (uint)at;
        if ((int)(desktopInput.LastButtonDown - since) >= 0 && desktopInput.LastButtonDown != 0) return true;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) && (int)(info.dwTime - since) >= 0 && info.dwTime != desktopInput.LastMouseEvent;
    }

    static uint ForegroundPid()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        return pid;
    }

    /// An app whose process started under a minute ago: one opening again, whose windows may take
    /// their saved spots. A window an app opens later (a new Explorer window, explorer.exe having
    /// run all along) is a new one, beside where you are.
    static bool JustStarted(uint pid) => Kernel32.Started(pid) is DateTime t && DateTime.UtcNow - t < TimeSpan.FromMinutes(1);

    void FocusSettled()
    {
        nint hwnd = GetForegroundWindow();
        if (paused || hwnd == 0) return;
        // The panel, Welcome, the canvas: nothing to go to.
        GetWindowThreadProcessId(hwnd, out uint front);
        if (front == Kernel32.GetCurrentProcessId()) return;
        if (suspendTracking)
        {
            // While displays change, and for a while after (waking or unlocking is one), Windows
            // moves focus about by itself, so only a switch you just made is followed.
            if (screenLocked) return;
            long now = Environment.TickCount64;
            long? at = heldFocusAt ?? (InputSince(now - 1500) ? now : null);
            heldFocusAt = null;
            if (at == null)
            {
                Log.Info($"{CanvasWindow.Describe(hwnd)} focused while displays settle, not by you: not followed");
                return;
            }
            // Windows still going back where the canvas says: followed once they're there.
            if (!settleArmed || active)
            {
                if (now - at < 5000)
                {
                    heldFocusAt = at;
                    SetTimer(overlay.Hwnd, FocusTimer, 500, 0);
                }
                return;
            }
        }
        if (active || animation != null) return;
        // A window being dragged out of its app (a tab) isn't placed yet: looked at once you let go.
        if (ButtonHeld) { SetTimer(overlay.Hwnd, FocusTimer, 200, 0); return; }
        // Our own hand-back just focused it: the window you're in now.
        if (lastOwnFocus.hwnd == hwnd && Stopwatch.GetElapsedTime(lastOwnFocus.at).TotalSeconds < 1)
        {
            if (CanvasWindowOf(hwnd) is CanvasWindow own) lastFocusedWindow = own.Hwnd;
            return;
        }
        var w = CanvasWindowOf(hwnd);
        if (w == null || (w.Hwnd != hwnd && w.Owned.All(o => o.Hwnd != hwnd)))
        {
            SyncLive();
            if (active || animation != null) return; // an arrival started a glide
            w = CanvasWindowOf(hwnd);
            if (w == null) return;
        }
        // Focus on a dialog: whether the dialog is in view is what counts, and its owner comes too.
        var focused = w.Owned.FirstOrDefault(o => o.Hwnd == hwnd) ?? w;
        bool returning = w.Hwnd == lastFocusedWindow;
        lastFocusedWindow = w.Hwnd;
        if (returning || !settings.AutoCentre) return;
        var r = camera.ToView(focused.Frame);
        var screen = View.Inset(-1, -1);
        if (r.X >= screen.X && r.Y >= screen.Y && r.Right <= screen.Right && r.Bottom <= screen.Bottom) return;
        // The key that closed it (Alt+F4, Ctrl+W) is still being let go for a moment: that's not
        // you picking another window.
        if (Environment.TickCount64 - lastGoneAt < 1500 && !InputSince(lastGoneAt + 300))
        {
            // You closed (or minimised) a window, and Windows gave focus to the next one in line,
            // wherever that is. The view stays where you were; going to it looked like a window
            // reopening.
            Log.Info($"{focused} got focus after a window went away; the view stays");
            return;
        }
        if (viewPlaced && GoesOnScreen(r))
        {
            // Partly on screen, in a view you put there: it's the one you clicked, not one to go to.
            Log.Info($"view placed by you: {focused} focused where it is");
            return;
        }
        Log.Info($"focus went to {focused}, not fully on screen: glide to {w}");
        Glide(w);
    }

    // MARK: Hops

    /// Ctrl+Alt+arrow (or an arrow, zoomed out): the nearest window that way (Layout.Nearest).
    /// At 100% the view glides to it and it gets focus; zoomed out the highlight moves and the
    /// view follows. Mid-glide, the glide re-aims from the window it was heading to.
    public void Navigate(Direction direction)
    {
        if (paused) return;
        if (gliding)
        {
            if (glideTarget != null && Nearest(direction, glideTarget.Frame) is CanvasWindow next)
            {
                Log.Info($"hop {direction} (chained) to {next}");
                BringToFront(next);
                glideTarget = next;
                Animate(ViewCamera(next), 0.3, () => HandBack(next));
            }
            return;
        }
        if (animation != null) return;
        var centre = camera.Center(ViewSize);
        RectD from;
        if (active) from = (hovered ?? windows.LastOrDefault())?.Frame ?? new RectD(centre.X, centre.Y, 0, 0);
        else if (CanvasWindowOf(GetForegroundWindow()) is CanvasWindow current) from = current.Frame;
        else from = new RectD(centre.X, centre.Y, 0, 0);
        if (Nearest(direction, from) is not CanvasWindow target) return;
        Log.Info($"hop {direction} to {target}");

        if (active)
        {
            hovered = target;
            var outline = ScreenGroupOf(target) is { } group ? Outline(group) : target.Frame;
            Animate(Camera.Centered(outline.Center, camera.Scale, ViewSize), 0.25);
            return;
        }
        // With auto-centre on, every hop centres its window: a hop that only moved focus to a
        // window already on screen looked like nothing happened (as on the Mac). Between the windows
        // of a screen group that's on screen, only focus moves: the group is the place you're at.
        var r = camera.ToView(target.Frame);
        if (HopStaysInGroup(target, from) || (!settings.AutoCentre && View.Inset(-1, -1).Contains(r)))
        {
            BringToFront(target);
            lastFocus = $"{target}: {Focus(target.Hwnd)}";
            lastFocusedWindow = target.Hwnd;
        }
        else Glide(target);
    }

    CanvasWindow? Nearest(Direction direction, RectD from) =>
        Layout.Nearest(direction, from, windows.Select(w => w.Frame).ToList()) is int i ? windows[i] : null;

    // MARK: Screen groups

    /// The screen group `w` is in (see Layout.ScreenGroups), or null for a window on its own.
    List<CanvasWindow>? ScreenGroupOf(CanvasWindow w)
    {
        int i = windows.IndexOf(w);
        if (i < 0) return null;
        foreach (var g in Layout.ScreenGroups(windows.Select(x => x.Frame).ToList(), WorkSize))
            if (g.Contains(i)) return g.Select(k => windows[k]).ToList();
        return null;
    }

    /// The rectangle around a group's windows (canvas space).
    static RectD Outline(IReadOnlyList<CanvasWindow> group) => group.Skip(1).Aggregate(group[0].Frame, (b, w) => b.Union(w.Frame));

    /// A hop between two windows of a screen group that's all on screen.
    bool HopStaysInGroup(CanvasWindow target, RectD from)
    {
        if (ScreenGroupOf(target) is not { } group || !group.Any(w => w.Frame == from)) return false;
        return group.All(w => View.Inset(-1, -1).Contains(camera.ToView(w.Frame)));
    }

    /// Going to `w`: its screen group framed (centred in the work area; it fits), or the window
    /// centred on its own (see FocusCamera).
    Camera ViewCamera(CanvasWindow w)
    {
        if (ScreenGroupOf(w) is not { } group) return FocusCamera(w);
        var outline = Outline(group);
        double ax = work.Left - monitor.Left, ay = work.Top - monitor.Top;
        return new Camera(new Vec(Layout.Round(outline.MidX - ax - work.Width / 2.0), Layout.Round(outline.MidY - ay - work.Height / 2.0)), 1);
    }

    // MARK: Maximising

    /// You maximised a window, or restored it: it keeps its top-left on the canvas (`origin`) and
    /// grows or shrinks from there, and the view moves to where Windows put it (`real`) instead. The
    /// windows above and to the left of a maximised window aren't covered, and restoring it puts
    /// the view back where it was (the Mac's Fill). The others move to match after the scan.
    void KeepTopLeft(CanvasWindow w, Vec origin, RECT real, bool maximised)
    {
        var before = camera.Origin;
        w.Frame = new RectD(origin.X, origin.Y, real.Width, real.Height);
        camera.Origin = new Vec(origin.X - (real.Left - monitor.Left), origin.Y - (real.Top - monitor.Top));
        w.Placed = new POINT(real.Left, real.Top);
        viewPlaced = false;
        NoteUserMove(w, origin);
        var d = camera.Origin - before;
        if (Math.Abs(d.X) > 0.5 || Math.Abs(d.Y) > 0.5)
        {
            Log.Info($"{(maximised ? "maximised" : "restored")} {w}: kept its top-left; view moved by {d.X:0}, {d.Y:0}");
            commitAfterSync = true;
        }
    }

    // MARK: Tidy Up

    /// T, or the panel: each group of windows tidied where it is (Layout.TidyUp: overlaps
    /// pushed apart, edges that nearly line up lined up, gaps closed to the standard 20), shown
    /// zoomed out with every window gliding to its new spot. The real windows follow at the
    /// hand-back. (The Mac also caps window sizes at the screen here; not yet.)
    public void Tidy()
    {
        if (paused || gliding || windows.Count == 0) return;
        if (!active) { pendingTidy = true; Enter(zoomOut: true); return; }
        if (animation != null || drag != null) return;
        // Home spots are otherwise brought up to date when the layout is saved, which windows
        // you've only just moved may still be waiting for: Tidy would put them back.
        HomeFromCanvas();
        ShowRearranged(() => FitLayoutToScreen(tidy: true), "tidy");
    }

    /// Rearranges the canvas with `arrange` (which sets every window's frame), shown zoomed out:
    /// every window glides from where it was to its new spot while the camera fits them all.
    /// The real windows follow at the hand-back.
    void ShowRearranged(Action arrange, string what)
    {
        var start = windows.Select(w => w.Frame).ToArray();
        arrange();
        var end = windows.Select(w => w.Frame).ToArray();
        var moves = windows.Select((w, i) => (w, start[i], end[i])).Where(m => m.Item2 != m.Item3).ToList();
        Log.Info($"{what}: {moves.Count} of {windows.Count} windows move");
        var target = FitCamera(1);
        for (int i = 0; i < start.Length; i++) windows[i].Frame = start[i] with { W = end[i].W, H = end[i].H };
        Animate(target, 0.3, null, moves);
        ScheduleSave();
    }

    // MARK: Restore Layout

    /// Puts every window back where `layout` (a snapshot) had it, fitted to this screen (it may
    /// have been taken on another); windows it doesn't know stay where they are. The layout it
    /// replaces becomes a snapshot itself, so this can be undone. Shown zoomed out, like Tidy Up.
    public void RestoreLayout(SavedLayout layout)
    {
        if (paused || gliding) return;
        if (!active) { pendingRestore = layout; Enter(zoomOut: true); return; }
        if (animation != null || drag != null) return;
        Save();
        if (lastLayout != null) Snapshot(lastLayout);
        // Undoing a screen or a size afterwards would mix the two layouts.
        undoSteps.Clear();
        LayoutStore.ToDpi(layout, canvasDpi);
        var pool = layout.Windows.ToList();
        var open = OpenKeys();
        // Taken on this screen: every window where you saw it then. On another, from home spots,
        // fitted to this one.
        var view = WorkSize;
        bool sameScreen = layout.FittedWidth == view.W && layout.FittedHeight == view.H;
        int restored = 0;
        ShowRearranged(() =>
        {
            foreach (var w in windows)
            {
                if (LayoutStore.TakeMatch(w, open, pool) is not SavedWindow e) continue;
                // Its home spot and chosen size; fitting works out where it goes on this screen.
                w.Home = new Vec(e.HX ?? e.X, e.HY ?? e.Y);
                var at = sameScreen ? new Vec(e.X, e.Y) : w.Home.Value;
                w.Frame = w.Frame with { X = at.X, Y = at.Y };
                w.FitPush = default;
                if ((e.PW ?? e.W) is double pw && (e.PH ?? e.H) is double ph && pw > 0) w.Preferred = new SizeD(pw, ph);
                restored++;
            }
            if (sameScreen) fittedView = view;
            // The snapshot's home spots as they are: re-homing works them out from where windows
            // are now, which is what the restore is replacing.
            FitLayoutToScreen(tidy: false, rederiving: sameScreen ? new HashSet<nint>() : null, rehoming: false);
        }, "restore layout");
        Log.Info($"restored a layout: {restored} of {windows.Count} windows");
    }

    // MARK: The zoomed-out mouse

    /// As on the Mac: with Space held, dragging pans. On a window, its × closes it (or the
    /// selection it's in), Shift toggles it in the selection, and otherwise it drags (with the
    /// selection, if it's in one). On empty canvas a marquee selects what it touches, adding to
    /// the selection with Shift.
    void Press(Vec p, bool shift)
    {
        if (sizing != null) { FinishSizing(p); return; }
        if (tool != null && !desktopsPanel.Panel.Contains(p) && !minimap.Panel.Contains(p)) { ToolClick(p); return; }
        if (desktopsPanel.Panel.Contains(p))
        {
            // The Desktops panel: a tile goes to that desktop (its windows come onto the canvas).
            // This desktop's own tile: back to it at 100%, which is what leaving the canvas does.
            int i = desktopsPanel.TileAt(p);
            if (i < 0 || desktopsPanel.Current < 0) return;
            if (i == desktopsPanel.Current) Exit(null);
            else
            {
                Log.Info($"desktop {desktopsPanel.Current + 1} -> {i + 1}");
                VirtualDesktops.Move(i - desktopsPanel.Current);
            }
            return;
        }
        if (minimap.Panel.Contains(p))
        {
            // The minimap: the view goes where you click, and follows as you drag.
            drag = new Drag(DragKind.Minimap, p);
            minimap.Frozen = true;
            CentreOn(minimap.CanvasPoint(p));
        }
        else if (spaceHeld) drag = new Drag(DragKind.Pan, p);
        else if (!shift && ResizeHandle(p) is var (sized, edges))
        {
            selected.Clear();
            BringToFront(sized);
            drag = new Drag(DragKind.Resize, p) { Clicked = sized, Edges = edges, StartFrame = sized.Frame };
            SetCursor(LoadCursor(0, ResizeCursor(edges)));
        }
        else if (WindowAt(p) is CanvasWindow w)
        {
            double k = UiScale;
            if (CloseShown(w, w, k) && Marks.CloseRect(camera.ToView(w.Frame), k).Contains(p))
            {
                Close(w);
                return;
            }
            if (shift)
            {
                if (!selected.Remove(w)) selected.Add(w);
                Redraw();
                return;
            }
            List<CanvasWindow> group = InGroup(w) ? windows.Where(selected.Contains).ToList() : [w];
            if (group.Count == 1) selected.Clear();
            foreach (var g in group) BringToFront(g);
            drag = new Drag(DragKind.Windows, p) { Clicked = w, Moving = group.Select(g => (g, g.Frame)).ToList() };
        }
        else if (!shift && ScreenRing(p) is { } ring)
        {
            // A screen's ring: the whole screen moves (a click without moving goes to it).
            selected.Clear();
            foreach (var g in ring) BringToFront(g);
            drag = new Drag(DragKind.Windows, p) { Clicked = ring[0], Moving = ring.Select(g => (g, g.Frame)).ToList() };
            SetCursor(LoadCursor(0, IDC_SIZEALL));
        }
        else
        {
            drag = new Drag(DragKind.Marquee, p) { Base = shift ? selected.ToHashSet() : new() };
            if (!shift) selected.Clear();
        }
        SetCapture(overlay.Hwnd);
        Redraw();
    }

    /// Dragged pictures move their windows' spots: one window, or the selection's bounding box as
    /// one block, snapping to the other windows' edges, centres and the standard gap (Layout.Snap)
    /// unless Ctrl is held (⌘ on the Mac). A press that doesn't move 3 px is a click: dive in.
    void DragTo(Vec p, bool snap)
    {
        var d = drag!;
        switch (d.What)
        {
            case DragKind.Minimap:
                d.Moved = true;
                CentreOn(minimap.CanvasPoint(p));
                return;
            case DragKind.Pan:
                d.Moved = true;
                PanBy(p - d.Last);
                d.Last = p;
                return;
            case DragKind.Marquee:
            {
                d.Moved = true;
                var box = new RectD(Math.Min(d.StartPoint.X, p.X), Math.Min(d.StartPoint.Y, p.Y),
                    Math.Abs(p.X - d.StartPoint.X), Math.Abs(p.Y - d.StartPoint.Y));
                marquee = box;
                selected.Clear();
                selected.UnionWith(d.Base);
                selected.UnionWith(windows.Where(w => camera.ToView(w.Frame).Intersects(box)));
                Redraw();
                return;
            }
            case DragKind.ToolScreen:
                d.Moved = true;
                if (tool != null)
                    tool.Screen = d.StartFrame.Offset(new Vec(Layout.Round((p.X - d.StartPoint.X) / camera.Scale), Layout.Round((p.Y - d.StartPoint.Y) / camera.Scale)));
                Redraw();
                return;
            case DragKind.Resize:
            {
                if (!d.Moved && p.DistanceTo(d.StartPoint) < 3) return;
                d.Moved = true;
                var w = d.Clicked!;
                var minimum = new SizeD(200 * UiScale, 120 * UiScale);
                var moved = d.Edges.Move(d.StartFrame, new Vec((p.X - d.StartPoint.X) / camera.Scale, (p.Y - d.StartPoint.Y) / camera.Scale), minimum);
                var (frame, edgeLines) = snap
                    ? Layout.SnapEdges(moved, d.Edges, windows.Where(x => x != w).Select(x => x.Frame).ToList(), WorkSize, camera.Scale)
                    : (moved, new List<Layout.GuideLine>());
                w.Frame = d.Edges.Move(frame, new Vec(0, 0), minimum);
                // Undistorted while the frame changes; the real window catches up when you let go.
                pictures.Preview(w, Math.Min(w.Frame.W / d.StartFrame.W, w.Frame.H / d.StartFrame.H));
                PictureMoved(w);
                ShowGuides(edgeLines);
                sizeShown = w;
                hovered = w;
                Relayout();
                return;
            }
        }
        if (!d.Moved && p.DistanceTo(d.StartPoint) < 3) return;
        d.Moved = true;
        var bounds = d.Moving.Skip(1).Aggregate(d.Moving[0].start, (b, m) => b.Union(m.start));
        var proposed = bounds.Offset(new Vec((p.X - d.StartPoint.X) / camera.Scale, (p.Y - d.StartPoint.Y) / camera.Scale));
        var moving = d.Moving.Select(m => m.w).ToHashSet();
        // Over a drop zone a window follows the pointer, unsnapped (Ctrl turns both off).
        dropPlan = snap && d.Moving.Count == 1 && selected.Count == 0 ? PlanDrop(d.Clicked!, p) : null;
        var (snapped, lines) = snap && dropPlan == null
            ? Layout.Snap(proposed, windows.Where(w => !moving.Contains(w)).Select(w => w.Frame).ToList(), camera.Scale, camera.Center(ViewSize))
            : (proposed, new List<Layout.GuideLine>());
        foreach (var (w, start) in d.Moving)
        {
            w.Frame = new RectD(snapped.X + (start.X - bounds.X), snapped.Y + (start.Y - bounds.Y), start.W, start.H);
            PictureMoved(w);
        }
        ShowGuides(lines);
        hovered = d.Clicked;
        Relayout();
    }

    void EndDrag(bool click)
    {
        if (drag is not Drag d) return;
        drag = null;
        ReleaseCapture();
        ShowGuides(new());
        marquee = null;
        minimap.Frozen = false;
        var dropped = dropPlan;
        dropPlan = null;
        sizeShown = null;
        switch (d.What)
        {
            case DragKind.Windows when d.Moved && dropped != null && click:
                // From where it started: Ctrl+Z puts it back there, not where you let go.
                d.Clicked!.Frame = d.Moving[0].start;
                PictureMoved(d.Clicked);
                Arrange(dropped.Placements, dropped.Screen.Origin, dropped.Members, "drop");
                break;
            case DragKind.Resize:
                pictures.Preview(d.Clicked!, 1);
                if (d.Moved)
                {
                    // From where it started, so Ctrl+Z puts it back there.
                    var target = d.Clicked!.Frame;
                    d.Clicked.Frame = d.StartFrame;
                    PictureMoved(d.Clicked);
                    if (click) ResizeWindow(d.Clicked, target.Size, target.Origin, "handle");
                }
                break;
            case DragKind.Windows when d.Moved:
                Log.Info(d.Moving.Count == 1 ? $"dragged {d.Clicked} to {d.Clicked!.Frame}"
                    : $"dragged {d.Moving.Count} windows by {d.Clicked!.Frame.X - d.Moving.First(m => m.w == d.Clicked).start.X:0},{d.Clicked.Frame.Y - d.Moving.First(m => m.w == d.Clicked).start.Y:0}");
                foreach (var (w, start) in d.Moving) NoteUserMove(w, start.Origin);
                ScheduleSave();
                break;
            case DragKind.Windows when click:
                Log.Info($"click on {d.Clicked}");
                selected.Clear();
                Exit(d.Clicked);
                break;
            case DragKind.Marquee when d.Moved:
                Log.Info($"marquee: {selected.Count} selected");
                break;
        }
        Redraw();
    }

    /// Part of a selection of more than one window (which × and Ctrl+W close together).
    bool InGroup(CanvasWindow? w) => w != null && selected.Count > 1 && selected.Contains(w);

    // MARK: Camera, by hand

    /// Wheel, pinch, Space-drag and the zoom keys.
    void PanBy(Vec d)
    {
        CancelAnimation();
        camera.Pan(d);
        viewPlaced = Math.Abs(camera.Scale - 1) < 0.001;
        if (drag == null) HoverAtCursor();
        Relayout();
    }

    void ZoomBy(double factor, Vec anchor)
    {
        CancelAnimation();
        camera.Zoom(camera.Scale * factor, anchor);
        viewPlaced = false;
        HoverAtCursor();
        Relayout();
    }

    /// The view's middle to canvas point `c`, at the same zoom (the minimap).
    void CentreOn(Vec c)
    {
        CancelAnimation();
        camera = Camera.Centered(c, camera.Scale, ViewSize);
        Relayout();
    }

    /// 1, - and =: to `scale` about the middle of the screen, animated. (0 fits every window.)
    void ZoomKey(double scale)
    {
        CancelAnimation();
        var target = camera;
        target.Zoom(scale, new Vec(ViewSize.X / 2, ViewSize.Y / 2));
        viewPlaced = false;
        Animate(target, 0.22);
    }

    /// You took over the camera mid-animation: it stops where it is, and windows moving on the
    /// canvas (Tidy Up) land.
    void CancelAnimation()
    {
        if (animation is not Animation a) return;
        animation = null;
        if (a.Moves != null)
            foreach (var (w, _, to) in a.Moves)
            {
                w.Frame = to;
                PictureMoved(w);
            }
        a.Completion?.Invoke();
    }

    /// The pointer may be over a different window with no move to tell us (the canvas moved).
    void HoverAtCursor()
    {
        GetCursorPos(out var p);
        hovered = WindowAt(new Vec(p.X - monitor.Left, p.Y - monitor.Top));
    }

    double UiScale => GetDpiForWindow(overlay.Hwnd) / 96.0;

    /// Enough of a window on screen to count as one you can see (the Mac's goesOnScreen): its top
    /// not above the screen, and at least 48 px of it in each direction.
    bool GoesOnScreen(RectD r)
    {
        var x0 = Math.Max(r.X, 0); var x1 = Math.Min(r.Right, ViewSize.X);
        var y0 = Math.Max(r.Y, 0); var y1 = Math.Min(r.Bottom, ViewSize.Y);
        return r.Y >= -1 && x1 - x0 >= 48 && y1 - y0 >= 48;
    }

    /// A wheel turn zoomed out, as on the Mac: the wheel (and a touchpad's two-finger scroll) pans;
    /// with Ctrl (and a touchpad pinch, which arrives as Ctrl+wheel) it zooms around the pointer;
    /// Shift turns a plain wheel sideways. `at`: the pointer, in screen coordinates (packed).
    void Wheel(bool horizontal, int delta, bool ctrl, bool shift, nint at)
    {
        var screen = new Vec((short)(at & 0xFFFF), (short)((at >> 16) & 0xFFFF));
        double step = 0.5 * UiScale; // 60 px a notch at 100%
        Vec d;
        if (horizontal) d = new Vec(-delta * step, 0);
        else if (ctrl) { ZoomBy(Math.Pow(1.2, delta / 120.0), new Vec(screen.X - monitor.Left, screen.Y - monitor.Top)); return; }
        else if (shift) d = new Vec(delta * step, 0);
        else d = new Vec(0, delta * step);
        PanBy(d);
        scrollTravel += d;
        // A mouse wheel turns in whole notches; a touchpad's scroll comes in small steps.
        if (delta % 120 != 0) scrollIsWheel = false;
        // Neither says when the scroll ends: a pause is the end.
        SetTimer(overlay.Hwnd, ScrollEndTimer, 250, 0);
    }

    /// How far the scroll under way has moved the view's contents, and whether it's a mouse wheel's
    /// (see Layout.SnappedMove).
    Vec scrollTravel;
    bool scrollIsWheel = true;

    const nint ScrollEndTimer = 10;

    /// A scroll at 100% has ended: if it left windows cut off by the screen's edges, the view moves
    /// on a little, to where they're whole or out of sight (see Layout.SnappedMove). As on the Mac.
    void ScrollEnded()
    {
        var travel = scrollTravel;
        bool wheel = scrollIsWheel;
        scrollTravel = new Vec(0, 0);
        scrollIsWheel = true;
        if (!active || gliding || animation != null || drag != null || Math.Abs(camera.Scale - 1) >= 0.001) return;
        var move = Layout.SnappedMove(windows.Select(w => camera.ToView(w.Frame)).ToList(), WorkRect, travel, wheel);
        var target = camera;
        target.Pan(move);
        target.Origin = new Vec(Layout.Round(target.Origin.X), Layout.Round(target.Origin.Y));
        if (target.Origin == camera.Origin) return;
        Log.Info($"scroll ended: view snapped by {camera.Origin.X - target.Origin.X:0}, {camera.Origin.Y - target.Origin.Y:0}");
        Animate(target, 0.25);
    }

    /// The work area, in view coordinates.
    RectD WorkRect => new(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height);

    // MARK: Dialogs over the canvas

    /// While the canvas is up it never covers a dialog asking you something (as on the Mac): a
    /// window on the canvas with a modal dialog up (the window itself disabled), or another app's
    /// always-on-top dialog. The dialog is shown over the canvas, so you can answer it where you
    /// are: made always-on-top for the while (the canvas is, and the newest goes in front), and put
    /// back when it closes or the canvas goes. Checked twice a second (nothing says one opened).
    void KeepDialogsVisible()
    {
        if (active) ShowDialogOverCanvas(AskingDialog());
    }

    void ShowDialogOverCanvas(nint dialog)
    {
        if (dialog == dialogOnTop) return;
        const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
        if (dialogOnTop != 0 && IsWindow(dialogOnTop) && !dialogWasTopmost)
            SetWindowPos(dialogOnTop, HWND_NOTOPMOST, 0, 0, 0, 0, flags);
        dialogOnTop = dialog;
        if (dialog == 0) return;
        dialogWasTopmost = (ExStyle(dialog) & WS_EX_TOPMOST) != 0;
        // Off the screen (by its window, wherever that is), it comes to the middle of the screen;
        // the hand-back puts it back by its window.
        var f = Dwm.FrameBounds(dialog);
        GetWindowRect(dialog, out var r);
        bool onScreen = f.Left >= monitor.Left && f.Top >= monitor.Top && f.Right <= monitor.Right && f.Bottom <= monitor.Bottom;
        int x = monitor.Left + (monitor.Width - f.Width) / 2 - (f.Left - r.Left), y = monitor.Top + (monitor.Height - f.Height) / 2 - (f.Top - r.Top);
        SetWindowPos(dialog, HWND_TOPMOST, x, y, 0, 0, onScreen ? flags : SWP_NOSIZE | SWP_NOACTIVATE);
        Log.Info($"dialog of {CanvasWindow.Describe(dialog)} shown over the canvas{(onScreen ? "" : ", brought onto the screen")}");
    }

    nint AskingDialog()
    {
        foreach (var w in windows)
            if (!IsWindowEnabled(w.Hwnd))
            {
                nint popup = GetLastActivePopup(w.Hwnd);
                if (popup != w.Hwnd && popup != 0 && IsWindowVisible(popup) && IsWindowEnabled(popup)) return popup;
            }
        nint found = 0;
        uint self = Kernel32.GetCurrentProcessId();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || (ExStyle(h) & WS_EX_TOPMOST) == 0 || ClassName(h) != "#32770") return true;
            GetWindowThreadProcessId(h, out uint pid);
            var f = Dwm.FrameBounds(h);
            if (pid == self || Dwm.IsCloaked(h) || f.Width < 100 || f.Height < 50) return true;
            // Over the whole screen isn't a dialog: the canvas would open under it for nothing.
            if (f.Left <= monitor.Left && f.Top <= monitor.Top && f.Right >= monitor.Right && f.Bottom >= monitor.Bottom) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    // MARK: Closing

    const int CloseMinWidth = 220; // no × on pictures narrower than this (as on the Mac)
    const nint CloseTimer = 7, HotCornerTimer = 8, DialogTimer = 9;
    nint dialogOnTop; // the dialog shown over the canvas, or 0 (see KeepDialogsVisible)
    bool dialogWasTopmost;
    readonly HotCorner hotCorner = new();

    /// Whether `w` shows its × with the pointer over `pointer`: the window under the pointer
    /// shows one, and with it every window of the selection it's in. Not on small pictures, nor
    /// where a window in front covers the corner.
    bool CloseShown(CanvasWindow w, CanvasWindow? pointer, double k)
    {
        if (w != pointer && !(InGroup(pointer) && selected.Contains(w))) return false;
        var r = camera.ToView(w.Frame);
        if (r.W < CloseMinWidth * k) return false;
        var c = Marks.CloseRect(r, k);
        return !windows.Skip(windows.IndexOf(w) + 1).SelectMany(f => f.WithOwned()).Concat(w.Owned)
            .Any(f => camera.ToView(f.Frame).Intersects(c));
    }

    /// Closes `w`, or the whole selection if it's part of one: each is sent WM_CLOSE, as its own
    /// close button would. Their pictures go when the windows do (the sync after).
    void Close(CanvasWindow w)
    {
        List<CanvasWindow> ws = InGroup(w) ? windows.Where(selected.Contains).ToList() : [w];
        if (ws.Count > 1) selected.Clear();
        Log.Info(ws.Count == 1 ? $"close {w}" : $"close {ws.Count} windows");
        foreach (var x in ws) PostMessage(x.Hwnd, WM_CLOSE, 0, 0);
        closing.Clear();
        closing.AddRange(ws);
        SetTimer(overlay.Hwnd, CloseTimer, 500, 0);
        Redraw();
    }

    /// Ctrl+W: the selection if there is one, otherwise the window under the pointer.
    void CloseKey()
    {
        if ((windows.FirstOrDefault(selected.Contains) ?? hovered) is CanvasWindow w) Close(w);
    }

    /// Half a second after closing: a window still there with its input disabled has a dialog up
    /// ("Save changes?"), which the overlay would cover. Dive into it so it can be answered.
    void CloseSettled()
    {
        var asking = closing.FirstOrDefault(w => windows.Contains(w) && IsWindow(w.Hwnd) && IsWindowVisible(w.Hwnd) && !IsWindowEnabled(w.Hwnd));
        closing.Clear();
        if (asking == null || !active || gliding) return;
        Log.Info($"close: {asking} is asking something first: dive in");
        Exit(asking);
    }

    void ShowGuides(List<Layout.GuideLine> lines)
    {
        guides = lines;
        // The Mac's 1 pt guides are 2 px on a Retina screen.
        double thickness = Math.Max(2, Math.Round(2 * GetDpiForWindow(overlay.Hwnd) / 96.0));
        guidesOverPictures = pictures.SetGuides(lines.Select(l => (camera.ToView(l.From), camera.ToView(l.To))).ToList(), thickness);
    }

    // MARK: Pause

    /// Puts every window back where it was before Expanse moved it and stops following them.
    public void Pause()
    {
        if (paused || active) return;
        Save(cleanExit: true);
        Originals.Restore(windows);
        paused = true;
        tray.SetTip("Expanse (paused)");
        Log.Info("paused");
    }

    /// Signing out, restarting or shutting down: apps are about to quit (Expanse asks Windows to
    /// tell it first). Windows go back to where they were before Expanse, so that's where they
    /// reopen (not parked off screen), and the layout is kept as it is for when Expanse starts
    /// again. Still running a few minutes on, it was cancelled: carry on.
    void WillPowerOff()
    {
        if (paused) return;
        Log.Info("signing out or restarting: windows back where they were, layout kept for next time");
        LeaveCanvasNow();
        Pause();
        pausedForPowerOff = true;
        SetTimer(overlay.Hwnd, PowerOffTimer, 180_000, 0);
    }

    /// Back at 100% straight away, with no animation: there's no time for one.
    void LeaveCanvasNow()
    {
        if (!active) return;
        animation = null;
        drag = null;
        camera = LeavingCamera().camera;
        HandBack(null);
    }

    /// Like a fresh launch: the canvas comes back from the layout saved by Pause.
    public void Resume()
    {
        if (!paused) return;
        paused = false;
        pausedForPowerOff = false;
        KillTimer(overlay.Hwnd, PowerOffTimer);
        windows.Clear();
        departed.Clear();
        camera = Camera.Identity;
        initialSyncDone = false;
        lastSavedJson = null;
        Start();
        tray.SetTip("Expanse");
        Log.Info("resumed");
    }

    // MARK: The panel

    TrayPanel.State PanelState() => new(paused, active && !gliding, windows.Select(w => w.Frame).ToList(), camera.ToCanvas(View),
        settings.AutoCentre, settings.Wallpaper, settings.ShowNames, settings.HotCorner, updater.Ready?.release.Version,
        settings.DetailedLogging, File.Exists(Log.FilePath), LoginItem.IsOn, Layout.Gap, settings.Motion, settings.CheckForUpdates, Elevation.IsElevated);

    TrayPanel MakePanel() => new(PanelState, new TrayPanel.Actions(
        ToggleCanvas: Toggle,
        SetPaused: pause => { if (pause) { LeaveCanvasNow(); Pause(); } else Resume(); },
        CentreWindow: CentreCurrentWindow,
        Tidy: Tidy,
        RestoreAll: RestoreAll,
        RestoreLayout: s => { if (LayoutStore.Load(s) is SavedLayout layout) RestoreLayout(layout); },
        TakeSnapshot: TakeSnapshot,
        AutoCentre: ToggleAutoCentre,
        Wallpaper: () =>
        {
            settings.Wallpaper = !settings.Wallpaper;
            settings.Save();
            if (active) { pictures.SetDesktop(settings.Wallpaper ? monitor : null); overlay.Invalidate(); Redraw(); }
        },
        Names: () => { settings.ShowNames = !settings.ShowNames; settings.Save(); if (active) Redraw(); },
        Corner: corner =>
        {
            // Off again if it's the only one lit: the dots switch.
            settings.HotCorner = corner == settings.HotCorner && corner != "all" ? "off" : corner;
            settings.Save();
            Log.Info($"hot corner: {settings.HotCorner}");
        },
        InstallUpdate: () => { if (active) { pendingInstall = true; Exit(null); } else InstallUpdate(); },
        DetailedLogging: ToggleDetailedLogging,
        CopyLogs: CopyLogs,
        ShowLogFile: ShowLogFile,
        ReportIssue: () => Updater.Open(BugReport.IssuesUrl),
        OpenAtLogin: on => LoginItem.Set(on),
        Gap: gap =>
        {
            settings.WindowGap = gap;
            settings.Save();
            Layout.Gap = settings.ValidGap;
            Log.Info($"gaps between windows: {Layout.Gap}");
        },
        Motion: motion =>
        {
            settings.Motion = motion;
            settings.Save();
            Log.Info($"glides and zooms: {motion}");
        },
        AutoUpdates: on => { settings.CheckForUpdates = on; settings.Save(); },
        CheckForUpdates: () => { if (active) Exit(null); CheckForUpdates(); },
        AdminWindows: ToggleAdminWindows,
        Welcome: ShowWelcome,
        Quit: () => Quit("the panel's Quit"),
        RestoreFocus: () =>
        {
            if (active) Focus(overlay.Hwnd);
            else if (IsWindow(lastFocusedWindow)) SetForegroundWindow(lastFocusedWindow);
        },
        Focus: Focus));

    bool pendingInstall;

    // MARK: Zoom out, dive in

    public void Toggle()
    {
        if (gliding || paused) return;
        if (active) Exit(null); else Enter(zoomOut: true);
    }

    /// Raises the overlay with every picture exactly over its real window, then (zoomOut)
    /// animates out to every window.
    /// `overview`: false rises at 100% without zooming out (moving around from where you are).
    public void Enter(bool zoomOut, bool sync = true, bool overview = true)
    {
        if (active)
        {
            if (zoomOut && !gliding) Animate(OverviewCamera(), 0.22);
            return;
        }
        if (!CompositorSettled)
        {
            Log.Info("compositor restarting: not zooming out yet");
            return;
        }
        ReadScreen();
        if (sync) Sync();
        previousForeground = GetForegroundWindow();
        active = true;
        gliding = !zoomOut;
        hovered = null;
        camera.Scale = 1;
        liveOrigin = camera.Origin;
        if (pictures.Lost || picturesStale)
        {
            picturesStale = false;
            RemakePictures();
        }
        if (!pictures.Attach(Stack()) && pictures is SharedVisualPictures)
        {
            Log.Info("pictures: shared visuals failed for every window; falling back to DWM thumbnails");
            pictures.Dispose();
            pictures = new ThumbnailPictures(overlay.Hwnd);
            pictures.Attach(Stack());
        }
        pictures.SetDesktop(settings.Wallpaper ? monitor : null);
        Relayout();
        pictures.Flush();
        overlay.Show(monitor, activate: zoomOut);
        SetTimer(overlay.Hwnd, DialogTimer, 500, 0);
        Lift();
        if (zoomOut)
        {
            var leaving = CanvasWindowOf(previousForeground) ?? CanvasWindowOf(lastFocusedWindow);
            lastOverlayFocus = Focus(overlay.Hwnd);
            Log.Info($"zoom out: {windows.Count} windows; overlay foreground {lastOverlayFocus}");
            if (!overview) { returnCamera = null; returnWindow = null; HoverAtCursor(); return; }
            returnCamera = camera;
            returnWindow = leaving;
            returnFrame = leaving?.Frame;
            returnPlaced = viewPlaced;
            // The pointer may already be over a window, with no move to tell us.
            Animate(OverviewCamera(), 0.22, () =>
            {
                HoverAtCursor();
                if (pendingTidy) { pendingTidy = false; Tidy(); }
                if (pendingRestore is SavedLayout restore) { pendingRestore = null; RestoreLayout(restore); }
            });
        }
    }

    bool compositorUp = true, picturesStale;
    long compositorBackAt = -10_000;

    /// Up, and for long enough that windows' frames and pictures can be read again.
    bool CompositorSettled => compositorUp && Environment.TickCount64 - compositorBackAt > 1000;

    /// DWM restarts after a graphics driver reset or update. While it's down there's nothing to
    /// draw with; once it's back the pictures are made again (they died with it).
    void WatchCompositor()
    {
        bool up = Dwm.Running;
        if (up == compositorUp) return;
        compositorUp = up;
        Log.Info(up ? "compositor back" : "compositor stopped");
        if (!up) return;
        compositorBackAt = Environment.TickCount64;
        picturesStale = true;
        ScheduleSync(); // frames read while it was down are off by the invisible borders
    }

    /// The compositor restarted under us: the old pictures can't draw, so make a new set of the
    /// same kind (see IPictures.Lost).
    void RemakePictures()
    {
        string kind = pictures is SharedVisualPictures ? "shared" : "dwm";
        Log.Info($"pictures: {pictures.Name} lost (the compositor restarted?); making new ones");
        try { pictures.Dispose(); } catch (Exception e) { Log.Info($"pictures: dispose after loss: {e.Message}"); }
        pictures = Pictures.Create(overlay.Hwnd, kind);
    }

    /// GDI-drawn apps (classic Win32, Explorer's file list) only paint the parts of a window
    /// that are on a screen, so a window parked off-screen keeps a stale picture, or none if it
    /// was never on screen. While the overlay covers the screen, every window comes onto it,
    /// underneath, and paints; the hand-back puts each where the camera says.
    void Lift()
    {
        int lifted = 0;
        bool newOriginals = false;
        foreach (var w in Stack())
        {
            GetWindowRect(w.Hwnd, out var r);
            int fx = r.Left + w.Insets.Left, fy = r.Top + w.Insets.Top;
            int fw = r.Width - w.Insets.Left - w.Insets.Right, fh = r.Height - w.Insets.Top - w.Insets.Bottom;
            int x = Math.Clamp(fx, monitor.Left, Math.Max(monitor.Left, monitor.Right - fw));
            int y = Math.Clamp(fy, monitor.Top, Math.Max(monitor.Top, monitor.Bottom - fh));
            if (x == fx && y == fy) continue;
            if (w.Original == null) { w.Original = r; newOriginals = true; }
            SetWindowPos(w.Hwnd, 0, x - w.Insets.Left, y - w.Insets.Top, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
            lifted++;
        }
        if (newOriginals) Originals.Save(windows);
        if (lifted > 0) Log.Info($"lifted {lifted} off-screen windows under the overlay");
    }

    /// Back to 100%: on `focus` (centred in the work area), or where you were.
    public void Exit(CanvasWindow? focus, double duration = 0.18)
    {
        if (!active || (gliding && focus == null)) return;
        Camera target;
        if (focus != null)
        {
            BringToFront(focus);
            FitToScreen(focus);
            if (viewPlaced && Math.Abs(camera.Scale - 1) < 0.001 && GoesOnScreen(camera.ToView(focus.Frame)))
            {
                // You put the view here: the window you picked is on screen, and the view stays.
                Log.Info($"view placed by you: diving into {focus} where it is");
                target = new Camera(new Vec(Math.Round(camera.Origin.X), Math.Round(camera.Origin.Y)), 1);
            }
            else
            {
                viewPlaced = false;
                target = ViewCamera(focus);
            }
        }
        else
        {
            var leaving = LeavingCamera();
            if (leaving.placed is bool placed) viewPlaced = placed;
            target = leaving.camera;
        }
        gliding = true;
        hovered = null;
        glideTarget = focus;
        Log.Info(focus != null ? $"dive into {focus}" : "back to 100%");
        Animate(target, duration, () => HandBack(focus));
    }

    /// Where leaving the canvas without picking a window takes the view, and whether that's a view
    /// you placed (null: as it is).
    (Camera camera, bool? placed) LeavingCamera()
    {
        if (returnCamera is Camera back)
        {
            // Back to the window you were in, as you left it. If it moved meanwhile (you dragged it,
            // Tidy Up), it's centred where it is now.
            if (returnWindow is CanvasWindow w && windows.Contains(w) && returnFrame is RectD f && w.Frame.Origin != f.Origin)
                return (ViewCamera(w), false);
            return (back, returnPlaced);
        }
        // Opened at 100% (a scroll on the desktop): where you've moved the view to.
        return (Camera.Centered(camera.Center(ViewSize), 1, ViewSize), null);
    }

    /// From 100%: the overlay rises at scale 1 (pictures over the real windows), the camera
    /// glides to `w`, then everything is handed back as after a dive.
    public void Glide(CanvasWindow w, bool sync = true)
    {
        if (gliding) return;
        viewPlaced = false;
        if (active) { Exit(w); return; }
        Enter(zoomOut: false, sync);
        Exit(w, 0.3);
    }

    /// Moves the real windows to where the camera says, waits for the ones in view to land,
    /// focuses, then drops the overlay.
    void HandBack(CanvasWindow? focus)
    {
        var t0 = Stopwatch.GetTimestamp();
        int moved = Commit();
        int waited = WaitForMoves();
        // Back where you were: the window you were in gets the keyboard back, rather than whichever
        // is in front there (one cut off at the edge would then be glided to).
        var back = returnWindow != null && windows.Contains(returnWindow) && camera.ToView(returnWindow.Frame).Intersects(View) ? returnWindow : null;
        var target = focus ?? back ?? CanvasWindowOf(previousForeground)
            ?? windows.LastOrDefault(w => camera.ToView(w.Frame).Intersects(View));
        if (target != null && IsWindow(target.Hwnd))
        {
            // Its dialog, if that's where you last were (or it's asking something, which leaves
            // the window itself disabled).
            nint popup = GetLastActivePopup(target.Hwnd);
            nint to = popup != 0 && IsWindowVisible(popup) && IsWindowEnabled(popup) ? popup : target.Hwnd;
            lastFocus = $"{target}: {Focus(to)}";
            lastOwnFocus = (target.Hwnd, Stopwatch.GetTimestamp());
            lastFocusedWindow = target.Hwnd;
            Log.Info($"focus {lastFocus}");
        }
        overlay.Hide();
        KillTimer(overlay.Hwnd, DialogTimer);
        ShowDialogOverCanvas(0);
        pictures.Detach();
        active = false;
        gliding = false;
        glideTarget = null;
        returnCamera = null;
        returnWindow = null;
        selected.Clear();
        spaceHeld = false;
        tool = null;
        sizing = null;
        dropPlan = null;
        ringGroup = null;
        hint = null;
        hoverCursor = IDC_ARROW;
        if (pendingRestoreAll) { pendingRestoreAll = false; RestoreAll(); }
        if (pendingInstall) { pendingInstall = false; InstallUpdate(); }
        Log.Info($"handed back: moved {moved} windows, waited {waited} frames, {Ms(t0):0}ms");
        if (pendingSync) { pendingSync = false; SyncLive(); }
        ScheduleSave();
        CompleteIdleWaiters();
    }

    /// Moves every window to its camera spot (asynchronously: a hung app can't stall us).
    /// Windows can sit fully off-screen; the window manager's limit is about ±32k.
    int Commit()
    {
        int moved = windows.Count(w => Place(w, saveOriginals: false));
        Originals.Save(windows);
        return moved;
    }

    /// Moves one window to its camera spot, and its dialogs with it. True if it had to move.
    bool Place(CanvasWindow w, bool saveOriginals = true)
    {
        bool moved = PlaceOne(w, saveOriginals);
        foreach (var o in w.Owned) PlaceOne(o, saveOriginals: false);
        return moved;
    }

    bool PlaceOne(CanvasWindow w, bool saveOriginals)
    {
        var v = camera.ToView(w.Frame);
        if (w.Maximised && !IsHungAppWindow(w.Hwnd))
        {
            // Where maximised windows sit, it's maximised; anywhere else it's an ordinary window
            // of the same size, moved like any other (see CanvasWindow.Maximised).
            bool home = Math.Abs(v.X - (work.Left - monitor.Left)) < 1 && Math.Abs(v.Y - (work.Top - monitor.Top)) < 1;
            if (home && w.RestoredByUs)
            {
                w.Maximise();
                Log.Info($"maximised {w} again");
            }
            else if (!home && IsZoomed(w.Hwnd))
            {
                if (w.Original == null) { GetWindowRect(w.Hwnd, out var before); w.Original = before; }
                w.RestoreForMoving(work);
                Originals.Save(windows); // it's to be maximised again if Expanse stops
                Log.Info($"restored {w} from maximised to move it");
            }
        }
        int x = (int)Math.Round(v.X) + monitor.Left - w.Insets.Left;
        int y = (int)Math.Round(v.Y) + monitor.Top - w.Insets.Top;
        x = Math.Clamp(x, -30000, 30000);
        y = Math.Clamp(y, -30000, 30000);
        if (otherMonitors.Count > 0)
        {
            int fx = x + w.Insets.Left, fy = y + w.Insets.Top;
            var frame = new RECT(fx, fy, fx + (int)w.Frame.W, fy + (int)w.Frame.H);
            if (!OnMainScreen(frame) && ParkingSpot(frame) is POINT p) (x, y) = (p.X - w.Insets.Left, p.Y - w.Insets.Top);
        }
        w.Placed = new POINT(x + w.Insets.Left, y + w.Insets.Top);
        GetWindowRect(w.Hwnd, out var current);
        if (current.Left == x && current.Top == y) return false;
        if (w.Original == null)
        {
            w.Original = current;
            if (saveOriginals) Originals.Save(windows);
        }
        SetWindowPos(w.Hwnd, 0, x, y, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE | SWP_ASYNCWINDOWPOS);
        return true;
    }

    // MARK: Other monitors, scaling

    /// Whether a frame (screen coordinates) is at least partly on the main screen.
    bool OnMainScreen(RECT f) => Overlaps(f, monitor);

    /// On another monitor and not on the main screen at all.
    bool OnOtherMonitorOnly(RECT f) => !OnMainScreen(f) && otherMonitors.Any(m => Overlaps(f, m));

    static bool Overlaps(RECT a, RECT b) => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    static double Gap(RECT a, RECT b)
    {
        int dx = Math.Max(0, Math.Max(b.Left - a.Right, a.Left - b.Right));
        int dy = Math.Max(0, Math.Max(b.Top - a.Bottom, a.Top - b.Bottom));
        return Math.Sqrt((double)dx * dx + (double)dy * dy);
    }

    /// Where a window wholly off the main screen waits. At its camera spot, if that's clear of
    /// the other monitors and nearer the main screen than any of them; otherwise it'd show on one,
    /// and take that monitor's scaling (Windows rescales a window by the monitor it's nearest).
    /// Then just past the main screen's edge, the side it's heading first, on a side no other
    /// monitor reaches past at all (a window can grow as it's parked, rescaled back to the main
    /// screen's scaling, so being clear at its present size isn't enough); failing that, on a
    /// side where it's clear. Null: where it is will do (or nowhere is).
    POINT? ParkingSpot(RECT f)
    {
        bool Clear(RECT r) => otherMonitors.All(m => !Overlaps(r, m) && Gap(r, m) > Gap(r, monitor));
        if (Clear(f)) return null;
        int w = f.Width, h = f.Height;
        int cx = monitor.Left + (monitor.Width - w) / 2, cy = monitor.Top + (monitor.Height - h) / 2;
        const int Margin = 32; // past the window's shadow
        RECT At(int x, int y) => new(x, y, x + w, y + h);
        var sides = new (int beyond, bool open, RECT spot)[]
        {
            (monitor.Top - f.Bottom, otherMonitors.All(m => m.Top >= monitor.Top), At(cx, monitor.Top - Margin - h)),
            (f.Top - monitor.Bottom, otherMonitors.All(m => m.Bottom <= monitor.Bottom), At(cx, monitor.Bottom + Margin)),
            (monitor.Left - f.Right, otherMonitors.All(m => m.Left >= monitor.Left), At(monitor.Left - Margin - w, cy)),
            (f.Left - monitor.Right, otherMonitors.All(m => m.Right <= monitor.Right), At(monitor.Right + Margin, cy)),
        };
        var order = sides.OrderByDescending(s => s.beyond).ToList();
        foreach (var (_, open, spot) in order)
            if (open) return new POINT(spot.Left, spot.Top);
        foreach (var (_, _, spot) in order)
            if (Clear(spot)) return new POINT(spot.Left, spot.Top);
        return null;
    }

    /// The main screen's scaling changed (100% to 125%, say). Windows grows most windows by the
    /// same ratio and some apps don't follow, so the canvas follows Windows: every spot and home
    /// spot spreads from the middle of the view, and every chosen size grows, by `r`. The screen
    /// then holds less of the canvas, and fitting the layout to it (the display-change pass)
    /// brings each window to its chosen size, as for a smaller screen. As on the Mac, where scaling
    /// changes the screen's size in points and windows keep theirs.
    void ScaleCanvas(double r)
    {
        var c = camera.Center(ViewSize);
        Vec P(Vec p) => new(Layout.Round(c.X + (p.X - c.X) * r), Layout.Round(c.Y + (p.Y - c.Y) * r));
        SizeD Z(SizeD s) => new(Layout.Round(s.W * r), Layout.Round(s.H * r));
        foreach (var w in windows.Concat(departed.Values))
        {
            var owned = w.Owned.Select(o => (o, o.Frame.Origin)).ToList();
            // Maximised where it sits, Windows fits it to the screen as it is.
            if (!(w.Maximised && !w.RestoredByUs))
            {
                var o = P(w.Frame.Origin);
                w.Frame = w.Frame with { X = o.X, Y = o.Y }; // sizes are read from the windows
                if (w.Home is Vec home) w.Home = P(home);
            }
            if (w.Preferred.W > 0) w.Preferred = Z(w.Preferred);
            if (w.LastSized is SizeD l) w.LastSized = Z(l);
            foreach (var (o, at) in owned)
            {
                var p = P(at);
                o.Frame = o.Frame with { X = p.X, Y = p.Y };
            }
            w.Placed = null;
        }
        foreach (var e in savedPool) LayoutStore.Scale(e, c, r);
        if (fittedView is SizeD v) fittedView = Z(v);
        foreach (var w in windows) w.FitPush = w.FitPush * r;
        Log.Info($"scaling {canvasDpi * 100 / 96}% -> {dpi * 100 / 96}%: canvas scaled by {r:0.###}");
    }

    /// Up to ~10 frames for the windows that will be in view to reach their spots, so the
    /// overlay doesn't drop on a window still on its way.
    int WaitForMoves()
    {
        var inView = windows.Where(w => camera.ToView(w.Frame).Intersects(View) && w.Placed != null).ToList();
        bool Landed(CanvasWindow w)
        {
            var f = Dwm.FrameBounds(w.Hwnd);
            return !IsWindow(w.Hwnd) || (f.Left == w.Placed!.Value.X && f.Top == w.Placed.Value.Y);
        }
        for (int frame = 0; frame < 10; frame++)
        {
            if (inView.All(Landed)) return frame;
            Dwm.DwmFlush();
        }
        var late = inView.Where(w => !Landed(w)).Select(w => $"{w} at {Dwm.FrameBounds(w.Hwnd).ToRectD()}, not {w.Placed!.Value.X},{w.Placed.Value.Y}");
        Log.Info($"hand-back: still moving after 10 frames: {string.Join("; ", late)}");
        return 10;
    }

    /// Makes `hwnd` the foreground window. Windows only lets the foreground process (or the
    /// one that got the last input) do that: a hotkey or a click on the overlay qualifies. If
    /// it's refused, a dummy Alt tap (which makes us the last input's process), then
    /// AttachThreadInput. Returns which step worked, for the log and the spike write-up.
    static string Focus(nint hwnd)
    {
        nint before = GetForegroundWindow();
        string from = CanvasWindow.Describe(before);
        bool returned = SetForegroundWindow(hwnd);
        // Accepted, it can still take a while to show (a window just maximised, say): an Alt tap
        // then would land in it, and WinUI apps show their key tips.
        if (IsForeground(hwnd, returned ? 25 : 5)) return $"direct (from {from})";
        var steps = $"direct refused (returned {returned}, from {from})";
        // A key no app acts on, first: an Alt tap lands in the window in front, and WinUI apps
        // (Notepad, Settings) show their key tips for it.
        TapKey(0xFF);
        returned = SetForegroundWindow(hwnd);
        if (IsForeground(hwnd)) return steps + ", ok after a null key";
        steps += $", null key refused (returned {returned})";
        TapKey(VK_MENU);
        returned = SetForegroundWindow(hwnd);
        if (IsForeground(hwnd)) return steps + ", ok after Alt tap";
        steps += $", Alt tap refused (returned {returned})";
        uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint me = Kernel32.GetCurrentThreadId();
        bool attached = fg != me && AttachThreadInput(me, fg, true);
        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        if (attached) AttachThreadInput(me, fg, false);
        return steps + (IsForeground(hwnd) ? ", ok with AttachThreadInput" : ", AttachThreadInput refused");
    }

    /// The switch can take a moment to show up for another thread's window.
    static bool IsForeground(nint hwnd, int tries = 5)
    {
        for (int i = 0; i < tries; i++)
        {
            if (GetForegroundWindow() == hwnd) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    static void TapKey(int vk)
    {
        var inputs = new INPUT[2];
        inputs[0].type = INPUT_KEYBOARD;
        inputs[0].u.ki.wVk = (ushort)vk;
        inputs[1].type = INPUT_KEYBOARD;
        inputs[1].u.ki.wVk = (ushort)vk;
        inputs[1].u.ki.dwFlags = KEYEVENTF_KEYUP;
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    // MARK: Camera targets

    /// `w` at 100%, centred in the work area (below the top if it's taller).
    Camera FocusCamera(CanvasWindow w)
    {
        double ax = work.Left - monitor.Left, ay = work.Top - monitor.Top;
        // Maximised: exactly where maximised windows sit (Place maximises it there).
        if (w.Maximised) return new Camera(new Vec(Math.Round(w.Frame.X - ax), Math.Round(w.Frame.Y - ay)), 1);
        double x = ax + (work.Width - w.Frame.W) / 2;
        double y = w.Frame.H > work.Height ? ay : ay + (work.Height - w.Frame.H) / 2;
        return new Camera(new Vec(Math.Round(w.Frame.X - x), Math.Round(w.Frame.Y - y)), 1);
    }

    Camera OverviewCamera() => FitCamera(0.6);

    Camera FitCamera(double maxScale)
    {
        if (windows.Count == 0) return Camera.Centered(camera.Center(ViewSize), 0.5, ViewSize);
        var bounds = windows.Skip(1).Aggregate(windows[0].Frame, (b, w) => b.Union(w.Frame)).Inset(-80, -80);
        double s = Math.Min(Math.Min(ViewSize.X / bounds.W, ViewSize.Y / bounds.H), maxScale);
        return Camera.Centered(bounds.Center, Math.Max(s, Camera.MinScale), ViewSize);
    }

    // MARK: Animation

    /// Camera moves go straight to where they end (Settings' Moving around, or Windows' Animation
    /// effects being off). Read at each move, so a change to either counts from the next one.
    bool LowMotion => settings.Motion switch
    {
        "jump" => true,
        "glide" => false,
        _ => SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out int on, 0) && on == 0,
    };

    void Animate(Camera to, double duration, Action? completion = null, List<(CanvasWindow, RectD, RectD)>? moves = null)
    {
        // Low motion: over at the first frame, so what follows a move (a glide's hand-back, say)
        // still runs, and in the same order.
        bool jump = LowMotion;
        if (jump) Log.Info("low motion: the view jumps");
        animation = new Animation
        {
            From = camera, To = to, Start = Stopwatch.GetTimestamp(), Duration = jump ? 0 : duration, Completion = completion, Moves = moves,
        };
        // GDI labels and the ring go while moving; the visual-tree ones move along (but not on a
        // glide or dive: gliding hides them).
        if (pictures.DrawsDecorations) Redraw(); else overlay.Repaint();
    }

    /// One frame: called by the message loop, which then waits for DWM's next composition.
    public void Tick()
    {
        var a = animation;
        if (a == null) return;
        long now = Stopwatch.GetTimestamp();
        if (a.Frames == 0) a.FirstFrame = now;
        else
        {
            double gap = Stopwatch.GetElapsedTime(a.LastFrame, now).TotalMilliseconds;
            a.MaxGap = Math.Max(a.MaxGap, gap);
            bench?.Gaps.Add(gap);
        }
        a.Frames++;
        a.LastFrame = now;
        double t = a.Duration > 0 ? Math.Min(1, Stopwatch.GetElapsedTime(a.Start, now).TotalSeconds / a.Duration) : 1;
        double e = 1 - Math.Pow(1 - t, 3); // ease-out cubic
        double s = Math.Exp(Lerp(Math.Log(a.From.Scale), Math.Log(a.To.Scale), e));
        var c0 = a.From.Center(ViewSize);
        var c1 = a.To.Center(ViewSize);
        camera = t >= 1 ? a.To : Camera.Centered(new Vec(Lerp(c0.X, c1.X, e), Lerp(c0.Y, c1.Y, e)), s, ViewSize);
        long l0 = Stopwatch.GetTimestamp();
        if (a.Moves != null)
            foreach (var (w, from, to) in a.Moves)
            {
                w.Frame = t >= 1 ? to : new RectD(Lerp(from.X, to.X, e), Lerp(from.Y, to.Y, e), to.W, to.H);
                PictureMoved(w);
            }
        Relayout();
        double layout = Ms(l0);
        a.LayoutTotal += layout;
        bench?.Layouts.Add(layout);
        if (t < 1) return;

        lastAnimation = $"{a.Frames} frames in {Ms(a.Start):0}ms, first after {Stopwatch.GetElapsedTime(a.Start, a.FirstFrame).TotalMilliseconds:0}ms, " +
                        $"max gap {a.MaxGap:0}ms, layout {a.LayoutTotal / a.Frames:0.00}ms/frame";
        if (bench == null) Log.Info($"animation: {lastAnimation}");
        animation = null;
        a.Completion?.Invoke();
        if (animation == null)
        {
            if (active && !gliding) Redraw();
            CompleteIdleWaiters();
        }
    }

    static double Lerp(double a, double b, double t) => a + (b - a) * t;
    static double Ms(long since) => Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    // MARK: Input

    nint? Handle(uint msg, nint wParam, nint lParam)
    {
        if (msg == tray.TaskbarCreated) { tray.Add(); return 0; }
        switch (msg)
        {
            case WM_RUN:
                while (posted.TryDequeue(out var action)) action();
                return 0;
            case WM_TIMER when wParam == SyncTimer:
                KillTimer(overlay.Hwnd, SyncTimer);
                if (!CompositorSettled) { SetTimer(overlay.Hwnd, SyncTimer, 250, 0); return 0; }
                SyncLive();
                return 0;
            case WM_TIMER when wParam == RelayoutTimer:
                KillTimer(overlay.Hwnd, RelayoutTimer);
                RelayoutForScreen(final: false);
                return 0;
            case WM_TIMER when wParam == FinalRelayoutTimer:
                KillTimer(overlay.Hwnd, FinalRelayoutTimer);
                RelayoutForScreen(final: true);
                return 0;
            case WM_TIMER when wParam == ScrollEndTimer:
                KillTimer(overlay.Hwnd, ScrollEndTimer);
                ScrollEnded();
                return 0;
            case WM_TIMER when wParam == SettleTimer:
                KillTimer(overlay.Hwnd, SettleTimer);
                if (screenLocked || displaysOff) return 0;
                suspendTracking = false;
                settleArmed = false;
                Log.Info("display change settled");
                return 0;
            case WM_SETTINGCHANGE when (int)wParam == 0x2F: // SPI_SETWORKAREA: the taskbar changed
                DisplaysChanging();
                return null;
            case WM_TIMER when wParam == SaveTimer:
                KillTimer(overlay.Hwnd, SaveTimer);
                savePending = false;
                Save();
                return 0;
            case WM_TIMER when wParam == LetGoTimer:
                KillTimer(overlay.Hwnd, LetGoTimer);
                LetGoOfSavedSpots();
                return 0;
            case WM_TIMER when wParam == PendingScanTimer:
                ScheduleSync();
                return 0;
            case WM_TIMER when wParam == PowerOffTimer:
                KillTimer(overlay.Hwnd, PowerOffTimer);
                if (pausedForPowerOff && paused)
                {
                    Log.Info("still running: the sign-out was cancelled, so resuming");
                    Resume();
                }
                return 0;
            case WM_QUERYENDSESSION:
                WillPowerOff();
                return 1;
            case WM_ENDSESSION:
                // Somebody said no (an app with unsaved work, you): carry on now.
                if (wParam == 0 && pausedForPowerOff && paused)
                {
                    Log.Info("the sign-out was cancelled: resuming");
                    Resume();
                }
                return 0;
            case WM_TIMER when wParam == HotCornerTimer:
                WatchCompositor();
                desktopInput.Armed = !active && !paused;
                if (!CompositorSettled || panel.IsShown) { hotCorner.Disarm(); return 0; }
                if (!paused && !gliding && animation == null && drag == null && hotCorner.Poll(settings.HotCorner, monitor))
                {
                    Log.Info($"hot corner ({settings.HotCorner})");
                    Toggle();
                }
                return 0;
            case WM_TIMER when wParam == DialogTimer:
                KeepDialogsVisible();
                if (active && CompositorSettled && (pictures.Lost || picturesStale))
                {
                    picturesStale = false;
                    // The compositor restarted while zoomed out: new pictures, where the old were.
                    RemakePictures();
                    pictures.Attach(Stack());
                    pictures.SetDesktop(settings.Wallpaper ? monitor : null);
                    Relayout();
                }
                if (active && !gliding && animation == null) Redraw(); // the Desktops panel follows desktop changes
                return 0;
            case WM_TIMER when wParam == CloseTimer:
                KillTimer(overlay.Hwnd, CloseTimer);
                CloseSettled();
                return 0;
            case WM_TIMER when wParam == FocusTimer:
                KillTimer(overlay.Hwnd, FocusTimer);
                FocusSettled();
                return 0;
            case Tray.WM_TRAY:
                tray.Handle(lParam, () => panel.Toggle(tray.IconRect()));
                return 0;
            case WM_SETTINGCHANGE when lParam != 0 && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet":
                tray.ThemeChanged();
                minimap.ThemeChanged();
                return null;
            case WM_HOTKEY:
                switch ((int)wParam)
                {
                    case HotkeyCanvas: Log.Info("hotkey"); Toggle(); break;
                    case HotkeyLeft: Navigate(Direction.Left); break;
                    case HotkeyRight: Navigate(Direction.Right); break;
                    case HotkeyUp: Navigate(Direction.Up); break;
                    case HotkeyDown: Navigate(Direction.Down); break;
                    case HotkeyCentre: CentreCurrentWindow(); break;
                    case HotkeyAutoCentre: ToggleAutoCentre(); break;
                }
                return 0;
            case WM_MOUSEMOVE:
            {
                var p = new Vec((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (drag != null) DragTo(p, snap: ((int)wParam & MK_CONTROL) == 0);
                else Hover(p);
                return 0;
            }
            case WM_LBUTTONDOWN:
            {
                var p = new Vec((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF));
                if (active && !gliding && animation == null) Press(p, shift: ((int)wParam & MK_SHIFT) != 0);
                return 0;
            }
            case WM_LBUTTONUP:
                // Where you let go is where a drag ends, even if the last moves before it never came.
                if (drag is { Moved: true })
                    DragTo(new Vec((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)), snap: ((int)wParam & MK_CONTROL) == 0);
                EndDrag(click: true);
                return 0;
            case WM_CAPTURECHANGED:
                EndDrag(click: false);
                return 0;
            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            {
                // As on the Mac: the wheel (and a touchpad's two-finger scroll) pans; with Ctrl (and
                // a touchpad pinch, which arrives as Ctrl+wheel) it zooms around the pointer. Shift
                // turns a plain wheel sideways.
                if (!active || gliding || drag != null) return 0;
                int keys = (int)(wParam & 0xFFFF);
                Wheel(msg == WM_MOUSEHWHEEL, (short)((wParam >> 16) & 0xFFFF), (keys & MK_CONTROL) != 0, (keys & MK_SHIFT) != 0, lParam);
                return 0;
            }
            case DesktopInput.WM_DESKTOP_CLICK:
                if (!active && !paused && !gliding && !panel.IsShown && !panel.JustClosed &&
                    DesktopInput.NothingSelected(new POINT((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF))))
                {
                    Log.Info("click on the desktop");
                    Enter(zoomOut: true);
                }
                return 0;
            case DesktopInput.WM_DESKTOP_WHEEL:
            {
                // From 100%: the overlay rises where you are, and this turn (and the ones after,
                // which reach the overlay itself) moves around the canvas, as on the Mac.
                if (active || paused || gliding) return 0;
                Log.Info("scroll on the desktop: moving around from 100%");
                Enter(zoomOut: true, overview: false);
                int flags = (int)(wParam & 0xFFFF);
                Wheel((flags & DesktopInput.Horizontal) != 0, (short)((wParam >> 16) & 0xFFFF),
                    (flags & DesktopInput.Ctrl) != 0, (flags & DesktopInput.Shift) != 0, lParam);
                return 0;
            }
            case WM_SETCURSOR when active && (spaceHeld || drag?.What == DragKind.Pan):
                SetCursor(LoadCursor(0, IDC_SIZEALL));
                return 1;
            case WM_SETCURSOR when active && !gliding && drag == null && hoverCursor != IDC_ARROW:
                SetCursor(LoadCursor(0, hoverCursor));
                return 1;
            case WM_RBUTTONUP when active && !gliding && animation == null && drag == null:
                ContextMenu(new Vec((short)(lParam & 0xFFFF), (short)((lParam >> 16) & 0xFFFF)));
                return 0;
            case WM_TIMER when wParam == HintTimer:
                KillTimer(overlay.Hwnd, HintTimer);
                hint = null;
                if (active && !gliding) Redraw();
                return 0;
            case WM_KEYUP when (int)wParam == VK_SPACE:
                spaceHeld = false;
                if (drag?.What != DragKind.Pan) SetCursor(LoadCursor(0, IDC_ARROW));
                return 0;
            case WM_KEYDOWN:
            {
                if (!active || gliding) return 0;
                bool ctrl = GetKeyState(VK_CONTROL) < 0;
                switch ((int)wParam)
                {
                    case VK_ESCAPE when sizing != null:
                        sizing = null;
                        hoverCursor = IDC_ARROW;
                        SetCursor(LoadCursor(0, IDC_ARROW));
                        break;
                    case VK_ESCAPE when tool != null: FinishTool(cancel: true); break;
                    case VK_ESCAPE when selected.Count > 0: selected.Clear(); Redraw(); break;
                    case VK_ESCAPE: Exit(null); break;
                    case VK_Z when ctrl:
                        if (tool != null || undoSteps.Count == 0) MessageBeep(0); else Undo();
                        break;
                    case VK_S when !ctrl && tool == null:
                    {
                        // 2-4 picked: the screens they can make. None: the screen tool, here.
                        var picked = windows.Where(selected.Contains).ToList();
                        if (picked.Count == 0) StartTool(camera.ToCanvas(new Vec(ViewSize.X / 2, ViewSize.Y / 2)));
                        else if (picked.Count is >= 2 and <= 4) ShowLayouts(picked);
                        else MessageBeep(0);
                        break;
                    }
                    case VK_RETURN when tool != null: FinishTool(cancel: false); break;
                    case VK_RETURN when windows.Count > 0: Exit(hovered ?? windows[^1]); break;
                    case VK_SPACE when !spaceHeld:
                        spaceHeld = true;
                        SetCursor(LoadCursor(0, IDC_SIZEALL));
                        break;
                    case VK_A when ctrl: selected.UnionWith(windows); Redraw(); break;
                    case VK_W when ctrl: CloseKey(); break;
                    case VK_T when !ctrl: Tidy(); break;
                    case VK_0 or VK_NUMPAD0 when !ctrl:
                        CancelAnimation();
                        Animate(FitCamera(1), 0.22);
                        break;
                    case VK_1 or VK_NUMPAD1 when !ctrl: ZoomKey(1); break;
                    case VK_OEM_MINUS or VK_SUBTRACT: ZoomKey(camera.Scale / 1.5); break;
                    case VK_OEM_PLUS or VK_ADD: ZoomKey(camera.Scale * 1.5); break;
                    case VK_LEFT: Navigate(Direction.Left); break;
                    case VK_RIGHT: Navigate(Direction.Right); break;
                    case VK_UP: Navigate(Direction.Up); break;
                    case VK_DOWN: Navigate(Direction.Down); break;
                }
                return 0;
            }
            case WM_SYSCOMMAND when (wParam & 0xFFF0) == SC_KEYMENU:
                return 0; // Alt (ours, from the focus fallback, or the user's) mustn't enter menu mode

            case WM_DISPLAYCHANGE:
                Log.Info("display change");
                DisplaysChanging();
                return null;
            // Windows can move windows about while the screen is locked or the displays are off (a
            // monitor that drops out as it sleeps takes its windows with it). None of that is you,
            // so nothing is followed until you're back, then everything goes back where it was. As
            // on the Mac.
            case WM_WTSSESSION_CHANGE when (int)wParam is WTS_SESSION_LOCK or WTS_SESSION_UNLOCK:
                screenLocked = (int)wParam == WTS_SESSION_LOCK;
                if (paused) return 0;
                if (screenLocked)
                {
                    Log.Info("locked: window moves not followed until unlocked");
                    DisplaysWillChange();
                }
                else
                {
                    Log.Info("unlocked: re-placing windows");
                    DisplaysChanging();
                }
                return 0;
            case WM_POWERBROADCAST when (int)wParam == PBT_POWERSETTINGCHANGE:
            {
                // POWERBROADCAST_SETTING: the setting's GUID, the data's length, then the data.
                if (Marshal.PtrToStructure<Guid>(lParam) != GUID_CONSOLE_DISPLAY_STATE) return 1;
                bool off = Marshal.ReadInt32(lParam + 20) == 0;
                if (off == displaysOff) return 1;
                displaysOff = off;
                if (paused) return 1;
                if (off)
                {
                    Log.Info("displays off: window moves not followed until they're on");
                    DisplaysWillChange();
                }
                else
                {
                    Log.Info("displays on: re-placing windows");
                    DisplaysChanging();
                }
                return 1;
            }
            case WM_DPICHANGED: // the main screen's scaling (the overlay lives on it)
                Log.Info($"scaling change: {(int)(wParam & 0xFFFF) * 100 / 96}%");
                DisplaysChanging();
                return 0;
            case Overlay.WM_COMMAND_REQUEST:
            {
                var handle = GCHandle.FromIntPtr(wParam);
                var request = (Request)handle.Target!;
                handle.Free();
                Command(request);
                return 0;
            }
        }
        return null;
    }

    void Hover(Vec p)
    {
        if (!active || gliding || animation != null) return;
        int desk = desktopsPanel.Panel.Contains(p) ? desktopsPanel.TileAt(p) : -1;
        if (desk != hoveredDesktop) { hoveredDesktop = desk; Redraw(); }
        bool free = !minimap.Panel.Contains(p) && !desktopsPanel.Panel.Contains(p);
        if (tool != null)
        {
            var s = free ? Screens.ToolSlot(camera.ToCanvas(p), tool.Screen) : null;
            if (s != tool.Hover) { tool.Hover = s; Redraw(); }
        }
        var w = free ? WindowAt(p) : null;
        var ring = free && w == null && tool == null ? ScreenRing(p) : null;
        bool ringChanged = (ring == null) != (ringGroup == null) || ring?[0] != ringGroup?[0];
        if (ringChanged) ringGroup = ring;
        int cursor = IDC_ARROW;
        if (sizing != null) cursor = IDC_CROSS;
        else if (free && tool == null && ResizeHandle(p) is var (_, edges)) cursor = ResizeCursor(edges);
        else if (ring != null) cursor = IDC_SIZEALL;
        if (cursor != hoverCursor)
        {
            hoverCursor = cursor;
            if (!spaceHeld) SetCursor(LoadCursor(0, cursor));
        }
        if (w == hovered && !ringChanged) return;
        hovered = w;
        Redraw();
    }

    static int ResizeCursor(WindowEdges edges) => edges switch
    {
        WindowEdges.Left or WindowEdges.Right => IDC_SIZEWE,
        WindowEdges.Top or WindowEdges.Bottom => IDC_SIZENS,
        WindowEdges.Left | WindowEdges.Top or WindowEdges.Right | WindowEdges.Bottom => IDC_SIZENWSE,
        _ => IDC_SIZENESW,
    };

    /// Positions the pictures for the camera, with the titles and hover ring, and puts it all on
    /// screen at once.
    void Relayout()
    {
        pictures.Layout(Stack(), camera, View);
        Redraw();
    }

    /// Titles and the hover ring: in the pictures' visual tree when they can draw there, otherwise
    /// on the overlay's backdrop (only while still: GDI can't keep up with the camera).
    void Redraw()
    {
        if (!pictures.DrawsDecorations)
        {
            if (animation == null) overlay.Invalidate();
            pictures.Present();
            return;
        }
        bool show = active && !gliding;
        double k = UiScale;
        var labels = show && settings.ShowNames ? Labels().Select(l => new Label(l.w.Hwnd, LabelText(l.w), l.view)).ToList() : new List<Label>();
        if (show && sizeShown is CanvasWindow sized)
        {
            // "726 x 909" under the window's bottom-right corner as you resize it.
            var r = camera.ToView(sized.Frame);
            labels.Add(new Label(SizeLabelId, $"{sized.Frame.W:0} \u00d7 {sized.Frame.H:0}", new RectD(r.Right - 160 * k, r.Bottom + 34 * k, 160 * k, 0)));
        }
        if (show && hint != null) labels.Add(new Label(HintLabelId, hint, new RectD(0, 64 * k, ViewSize.X, 0)));
        pictures.SetLabels(labels, k);
        pictures.SetMarks(show ? CurrentMarks(k) : Marks.None, k);
        var map = show ? MinimapNow(k) : (MinimapDrawing?)null;
        pictures.SetMinimap(map, k);
        if (show) desktopsPanel.Refresh();
        pictures.SetDesktops(map is MinimapDrawing m ? desktopsPanel.Update(m.Panel, hoveredDesktop, k, m.Dark) : null, k);
        pictures.Present();
    }

    MinimapDrawing MinimapNow(double k) =>
        minimap.Update(windows.Select(w => w.Frame).ToList(), camera.ToCanvas(View), camera.Scale, ViewSize, k);

    /// Rings round the hovered and selected windows, the box round a selection of more than one,
    /// the marquee, and the × buttons showing.
    Marks CurrentMarks(double k)
    {
        var rings = windows.Where(w => w == hovered || selected.Contains(w))
            .Select(w => (w.Hwnd, camera.ToView(w.Frame), selected.Contains(w))).ToList();
        var picked = windows.Where(selected.Contains).Select(w => camera.ToView(w.Frame)).ToList();
        RectD? box = picked.Count > 1 ? picked.Skip(1).Aggregate(picked[0], (a, b) => a.Union(b)) : null;
        var closes = drag == null ? windows.Where(w => CloseShown(w, hovered, k)).Select(w => (w.Hwnd, camera.ToView(w.Frame))).ToList() : [];
        var marks = new Marks(rings, box, marquee, closes);
        if (picked.Count < 2 && dropPlan == null && tool == null && ((hovered != null ? ScreenGroupOf(hovered) : null) ?? ringGroup) is { } group)
            marks = marks with { GroupOutline = RingBox(group) };
        if (tool != null)
        {
            RectD SlotInView(Slot s) => camera.ToView(Screens.Frame(s, tool.Screen, Layout.Gap));
            marks = marks with
            {
                DropScreen = camera.ToView(tool.Screen),
                ToolSlots = [SlotInView(Slot.TopLeft), SlotInView(Slot.TopRight), SlotInView(Slot.BottomLeft), SlotInView(Slot.BottomRight)],
                DropSlot = (tool.Slot ?? tool.Hover) is Slot picked2 ? SlotInView(picked2) : null,
            };
        }
        else if (dropPlan != null)
            marks = marks with { DropScreen = camera.ToView(dropPlan.Screen), DropSlot = camera.ToView(dropPlan.SlotFrame) };
        return marks;
    }

    // MARK: Screens you build, and sizes picked zoomed out

    const nint SizeLabelId = -1, HintLabelId = -2;

    /// A message over the canvas for a moment (the Mac's toast).
    void ShowHint(string text)
    {
        hint = text;
        SetTimer(overlay.Hwnd, HintTimer, 2500, 0);
        Redraw();
    }

    /// The screen at 100% as a rectangle on the canvas with its top-left at `origin`: what a screen
    /// you build fills: the work area, where windows are when you get there (see Screens).
    RectD ScreenRect(Vec origin) => new(origin.X, origin.Y, work.Width, work.Height);

    /// A slot's size, with the gap you chose.
    SizeD SlotSize(Slot slot) => Screens.Frame(slot, ScreenRect(new Vec(0, 0)), Layout.Gap).Size;

    /// The window edges at `p` (its outer 6 px; two at a corner) of the top window there: dragging
    /// them resizes it. Inside only, so the gaps between a screen's windows still move the whole
    /// screen (see ScreenRing). Not a window that sizes itself (a VM's), one too small to tell its
    /// edges apart, or its close button.
    (CanvasWindow w, WindowEdges edges)? ResizeHandle(Vec p)
    {
        if (WindowAt(p) is not CanvasWindow w || w.SizesItself) return null;
        double k = UiScale;
        var r = camera.ToView(w.Frame);
        if (!r.Contains(p) || r.W <= 40 * k || r.H <= 30 * k) return null;
        if (CloseShown(w, w, k) && Marks.CloseRect(r, k).Contains(p)) return null;
        var edges = WindowEdges.None;
        if (p.X - r.X <= 6 * k) edges |= WindowEdges.Left; else if (r.Right - p.X <= 6 * k) edges |= WindowEdges.Right;
        if (p.Y - r.Y <= 6 * k) edges |= WindowEdges.Top; else if (r.Bottom - p.Y <= 6 * k) edges |= WindowEdges.Bottom;
        return edges == WindowEdges.None ? null : (w, edges);
    }

    /// Around a screen group, in the view: the outline drawn, and the ring you grab to move it.
    RectD RingBox(IReadOnlyList<CanvasWindow> group) => camera.ToView(Outline(group)).Inset(-12 * UiScale, -12 * UiScale);

    /// The screen group whose ring is at `p` (not on one of its windows: the outline round it, or a
    /// gap between them).
    List<CanvasWindow>? ScreenRing(Vec p)
    {
        foreach (var g in Layout.ScreenGroups(windows.Select(w => w.Frame).ToList(), WorkSize))
        {
            var group = g.Select(i => windows[i]).ToList();
            if (RingBox(group).Contains(p)) return group;
        }
        return null;
    }

    /// The groups that are screens you built (or arranged that way by hand), each window with its
    /// slot (see Screens.LayoutOf). `excluding`: a window being dragged, which isn't where it was.
    IEnumerable<(RectD screen, List<(CanvasWindow w, Slot slot)> members)> BuiltScreens(CanvasWindow? excluding)
    {
        var ws = windows.Where(w => w != excluding).ToList();
        foreach (var g in Layout.ScreenGroups(ws.Select(w => w.Frame).ToList(), WorkSize))
        {
            var members = g.Select(i => ws[i]).ToList();
            if (Screens.LayoutOf(members.Select(m => m.Frame).ToList(), WorkSize, Layout.Gap) is var (screen, slots))
                yield return (screen, members.Zip(slots).Select(z => (z.First, z.Second)).ToList());
        }
    }

    /// The drop zone under the pointer while `w` is dragged: an empty slot of a screen you built, or
    /// the top or bottom of one of its halves (split into quarters); else a side or corner of a
    /// window on its own (see Screens.DropZone), which pairs the two. Null over nothing, or the
    /// middle of a window: an ordinary move.
    DropPlan? PlanDrop(CanvasWindow w, Vec p)
    {
        var c = camera.ToCanvas(p);
        double gap = Layout.Gap;
        foreach (var (screen, members) in BuiltScreens(w))
        {
            if (!screen.Contains(c)) continue;
            var memberWindows = members.Select(m => m.w).ToList();
            foreach (var (m, slot) in members)
            {
                if (!m.Frame.Contains(c)) continue;
                if (slot is not (Slot.Left or Slot.Right)) return null;
                var q = slot.Quarters();
                bool top = c.Y < m.Frame.MidY;
                var mine = top ? q[0] : q[1];
                return new DropPlan([(m, top ? q[1] : q[0]), (w, mine)], screen, Screens.Frame(mine, screen, gap), memberWindows);
            }
            var taken = members.Select(m => m.slot).ToList();
            foreach (var s in new[] { Slot.Left, Slot.Right, Slot.TopLeft, Slot.TopRight, Slot.BottomLeft, Slot.BottomRight })
                if (!taken.Any(t => t.Overlaps(s)) && Screens.Frame(s, screen, gap).Contains(c))
                    return new DropPlan([(w, s)], screen, Screens.Frame(s, screen, gap), memberWindows);
            return null;
        }
        CanvasWindow? target = null;
        for (int i = windows.Count - 1; i >= 0 && target == null; i--)
            if (windows[i] != w && windows[i].Frame.Contains(c)) target = windows[i];
        if (target == null || Screens.DropZone(c, target.Frame) is not Slot mineSlot) return null;
        var theirs = mineSlot.OtherHalf();
        var origin = Screens.ScreenOrigin(target.Frame, theirs, WorkSize, gap);
        var built = ScreenRect(origin);
        return new DropPlan([(target, theirs), (w, mineSlot)], built, Screens.Frame(mineSlot, built, gap), []);
    }

    /// Puts windows into the slots of a screen whose top-left is `origin` (see Screens): each takes
    /// its slot's size for real, straight away, and its spot; windows in the way move clear, far
    /// enough not to join it. `members`: windows already in the screen, which stay. `how` says which
    /// way you built it, for the log.
    void Arrange(List<(CanvasWindow w, Slot slot)> placements, Vec origin, List<CanvasWindow> members, string how)
    {
        if (placements.Count == 0) return;
        var screen = ScreenRect(origin);
        RecordUndo($"screen of {placements.Count}");
        foreach (var (w, slot) in placements)
        {
            var f = Screens.Frame(slot, screen, Layout.Gap);
            var before = w.Frame.Origin;
            var size = SetSize(w, f.Size);
            w.Frame = new RectD(f.X, f.Y, size.W, size.H);
            NoteUserMove(w, before);
            PictureMoved(w);
        }
        Log.Info($"screen: {string.Join(", ", placements.Select(p => $"{p.w} {p.slot.Name()}"))} ({how})");
        MakeRoom(screen, placements.Select(p => p.w).Concat(members).ToHashSet(), Layout.ScreenGroupReach + 1);
        Relayout();
        ScheduleSave();
    }

    /// A size you picked zoomed out for one window (the right-click menu, an edge you dragged): its
    /// top-left stays put (or goes to `origin`, for a left or top edge), and windows it now overlaps
    /// move clear.
    void ResizeWindow(CanvasWindow w, SizeD size, Vec? origin, string how)
    {
        RecordUndo("resize");
        var before = w.Frame;
        if (origin is Vec o) w.Frame = w.Frame with { X = Layout.Round(o.X), Y = Layout.Round(o.Y) };
        var actual = SetSize(w, size);
        Log.Info($"resize {w} {before.W:0}x{before.H:0} -> {actual.W:0}x{actual.H:0} ({how})");
        NoteUserMove(w, before.Origin);
        PictureMoved(w);
        MakeRoom(w.Frame, new HashSet<CanvasWindow> { w }, 0);
        Relayout();
        ScheduleSave();
    }

    /// Same width, height or size as `model` for the other windows in `ws` (the right-click menu,
    /// with several picked): each keeps its top-left, and windows they now overlap are pushed apart
    /// (see Layout.Separate); overlaps there before are left.
    void EvenUp(List<CanvasWindow> ws, CanvasWindow model, bool width, bool height)
    {
        var before = windows.Select(w => w.Frame).ToArray();
        RecordUndo("even up");
        int changed = 0;
        foreach (var w in ws.Where(w => w != model && !w.SizesItself))
        {
            var size = new SizeD(width ? model.Frame.W : w.Frame.W, height ? model.Frame.H : w.Frame.H);
            if (size == w.Frame.Size) continue;
            SetSize(w, size);
            changed++;
        }
        var frames = windows.Select(w => w.Frame).ToArray();
        int m = windows.IndexOf(model);
        Layout.Separate(frames, Layout.Gap, onlyOverlaps: true, keep: Layout.OverlappingPairs(before), fixedFrames: m >= 0 ? new HashSet<int> { m } : null);
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (frames[i].Origin == w.Frame.Origin) continue;
            var was = w.Frame.Origin;
            w.Frame = w.Frame with { X = frames[i].X, Y = frames[i].Y };
            NoteUserMove(w, was);
            PictureMoved(w);
        }
        Log.Info($"even up: {(width && height ? "size" : width ? "width" : "height")} of {model} for {changed} windows");
        Relayout();
        ScheduleSave();
    }

    /// Sizes `w`, the real window too, straight away (zoomed out, the canvas hides it): the size it
    /// takes is the size you chose. An app that won't take it (a minimum width, a VM's window) keeps
    /// what it will, and a message says so. A maximised window becomes an ordinary one of that size.
    SizeD SetSize(CanvasWindow w, SizeD size)
    {
        var target = new SizeD(Layout.Round(size.W), Layout.Round(size.H));
        if (w.Maximised && !w.SizesItself)
        {
            if (IsZoomed(w.Hwnd)) w.RestoreForMoving(work);
            (w.Maximised, w.RestoredByUs, w.NormalRect) = (false, false, null);
        }
        var actual = w.SizesItself ? w.Frame.Size : ResizeReal(w, target);
        if (Math.Abs(actual.W - target.W) > AppRounding || Math.Abs(actual.H - target.H) > AppRounding)
        {
            Log.Info($"can't size {w} to {target.W:0}x{target.H:0}: took {actual.W:0}x{actual.H:0}");
            ShowHint($"{w.AppName} can't be made that size");
        }
        w.Frame = w.Frame with { W = actual.W, H = actual.H };
        w.Preferred = actual;
        return actual;
    }

    /// Windows other than `keeping` in `area`, or within `clearance` of it, move clear (see
    /// Layout.MakeRoom). Their spots go with them.
    void MakeRoom(RectD area, ISet<CanvasWindow> keeping, double clearance)
    {
        var others = windows.Where(w => !keeping.Contains(w)).ToList();
        var frames = Layout.MakeRoom(area, others.Select(w => w.Frame).ToList(), clearance);
        for (int i = 0; i < others.Count; i++)
        {
            var w = others[i];
            if (frames[i].Origin == w.Frame.Origin) continue;
            var before = w.Frame.Origin;
            w.Frame = w.Frame with { X = frames[i].X, Y = frames[i].Y };
            NoteUserMove(w, before);
            PictureMoved(w);
        }
    }

    /// How every window was before a screen or size change, for Ctrl+Z (see Undo).
    sealed record UndoState(CanvasWindow W, RectD Frame, SizeD Preferred, Vec? Home, Vec FitPush, bool Maximised);
    sealed record UndoStep(string Name, List<UndoState> States);
    readonly List<UndoStep> undoSteps = new();

    void RecordUndo(string name)
    {
        undoSteps.Add(new UndoStep(name, windows.Select(w => new UndoState(w, w.Frame, w.Preferred, w.Home, w.FitPush, w.Maximised)).ToList()));
        if (undoSteps.Count > 20) undoSteps.RemoveAt(0);
    }

    /// Ctrl+Z zoomed out: every window back as it was before the last screen you built or size you
    /// picked, real sizes too. Moves on their own aren't undone.
    void Undo()
    {
        if (undoSteps.Count == 0) return;
        var step = undoSteps[^1];
        undoSteps.RemoveAt(undoSteps.Count - 1);
        foreach (var s in step.States)
        {
            var w = s.W;
            if (!windows.Contains(w)) continue;
            bool resized = s.Frame.Size != w.Frame.Size;
            if (resized && !w.SizesItself) ResizeReal(w, s.Frame.Size);
            w.Frame = s.Frame;
            w.Preferred = s.Preferred;
            w.Home = s.Home;
            w.FitPush = s.FitPush;
            // Maximised again where maximised windows sit (see PlaceOne).
            if (s.Maximised && !w.Maximised) (w.Maximised, w.RestoredByUs) = (true, true);
            PictureMoved(w);
        }
        Log.Info($"undo: {step.Name}");
        Relayout();
        ScheduleSave();
    }

    // MARK: The right-click menu

    /// Zoomed out: a window's sizes, or on empty canvas, what you can do with it all.
    void ContextMenu(Vec p)
    {
        if (tool != null || desktopsPanel.Panel.Contains(p) || minimap.Panel.Contains(p)) return;
        sizing = null;
        GetCursorPos(out var at);
        var items = WindowAt(p) is CanvasWindow w ? WindowMenu(w) : CanvasMenu(camera.ToCanvas(p));
        Tray.Popup(overlay.Hwnd, at.X, at.Y, items);
    }

    List<Tray.Item?> WindowMenu(CanvasWindow w)
    {
        bool sizable = !w.SizesItself;
        var items = new List<Tray.Item?>
        {
            new("Fill screen", () => ResizeWindow(w, SlotSize(Slot.Full), null, "menu"), Enabled: sizable),
            new("Half screen", () => ResizeWindow(w, SlotSize(Slot.Left), null, "menu"), Enabled: sizable),
            new("Quarter screen", () => ResizeWindow(w, SlotSize(Slot.TopLeft), null, "menu"), Enabled: sizable),
            new("Same size as\u2026", () =>
            {
                sizing = w;
                hoverCursor = IDC_CROSS;
                SetCursor(LoadCursor(0, IDC_CROSS));
                ShowHint("Click the window whose size to take");
            }, Enabled: sizable),
            new("Back to its own size", () => ResizeWindow(w, new SizeD(w.Original.Value.Width - w.Insets.Left - w.Insets.Right, w.Original.Value.Height - w.Insets.Top - w.Insets.Bottom), null, "its own size"),
                Enabled: sizable && w.Original != null),
        };
        var picked = windows.Where(selected.Contains).ToList();
        if (picked.Contains(w) && picked.Count > 1)
        {
            // Evening up: the others take this one's width, height or both.
            items.Add(null);
            items.Add(new("Same width", () => EvenUp(picked, w, true, false)));
            items.Add(new("Same height", () => EvenUp(picked, w, false, true)));
            items.Add(new("Same size", () => EvenUp(picked, w, true, true)));
        }
        if (picked.Contains(w) && picked.Count is >= 2 and <= 4)
            items.Add(new("Make a screen", null, Children: LayoutMenu(picked)));
        return items;
    }

    List<Tray.Item?> CanvasMenu(Vec c) =>
    [
        new("New screen", () => StartTool(c)),
        null,
        new("Tidy up", Tidy),
        new("Fit everything", () => { CancelAnimation(); Animate(FitCamera(1), 0.22); }),
    ];

    /// The screens these 2-4 windows can make, drawn small: picking one (or pressing its number) puts
    /// them in, each in the slot nearest where it is.
    List<Tray.Item?> LayoutMenu(List<CanvasWindow> ws) => ScreenLayout.For(ws.Count)
        .Select((layout, i) => (Tray.Item?)new Tray.Item($"&{i + 1}  {layout.Title}", () => MakeScreen(ws, layout), Picture: layout)).ToList();

    void ShowLayouts(List<CanvasWindow> ws)
    {
        var box = RingBox(ws);
        Tray.Popup(overlay.Hwnd, monitor.Left + (int)box.MidX, monitor.Top + (int)box.MidY, LayoutMenu(ws));
    }

    /// The windows into `layout`, each in the slot nearest where it is (see Screens.Assign); the one
    /// in its first slot (the left, or top-left) stays where it is.
    void MakeScreen(List<CanvasWindow> ws, ScreenLayout layout)
    {
        var slots = Screens.Assign(ws.Select(w => w.Frame.Center).ToList(), layout);
        var placements = ws.Zip(slots).Select(z => (z.First, z.Second)).ToList();
        var anchor = placements.Cast<(CanvasWindow w, Slot slot)?>().FirstOrDefault(p => p!.Value.slot == layout.Slots[0]) ?? placements[0];
        var origin = Screens.ScreenOrigin(anchor.w.Frame, anchor.slot, WorkSize, Layout.Gap);
        selected.Clear();
        Arrange(placements, origin, [], "layout");
    }

    // MARK: The screen tool

    void StartTool(Vec c)
    {
        tool = new ScreenTool(ScreenRect(new Vec(Layout.Round(c.X - work.Width / 2.0), Layout.Round(c.Y - work.Height / 2.0))));
        selected.Clear();
        Log.Info("screen tool: started");
        Redraw();
    }

    /// The windows in the screen at `screen`, each with its slot (see Screens.SlotOf).
    List<(CanvasWindow w, Slot slot)> ScreenMembers(RectD screen) => windows
        .Select(w => (w, slot: Screens.SlotOf(w.Frame, screen, Layout.Gap)))
        .Where(m => m.slot != null).Select(m => (m.w, m.slot!.Value)).ToList();

    /// A click with the tool on: a slot (puts the window you picked there, or picks the slot), a
    /// window (puts it in the slot you picked, or picks it), the frame's edge while it's empty
    /// (moves it), or empty canvas (done).
    void ToolClick(Vec p)
    {
        if (tool is not ScreenTool t) return;
        double k = UiScale;
        var edge = camera.ToView(t.Screen);
        if (edge.Inset(-12 * k, -12 * k).Contains(p) && !edge.Inset(12 * k, 12 * k).Contains(p) && ScreenMembers(t.Screen).Count == 0)
        {
            drag = new Drag(DragKind.ToolScreen, p) { StartFrame = t.Screen };
            SetCapture(overlay.Hwnd);
            return;
        }
        if (Screens.ToolSlot(camera.ToCanvas(p), t.Screen) is Slot slot)
        {
            if (t.Window is CanvasWindow picked) ToolPlace(picked, slot);
            else { t.Slot = slot; Redraw(); }
        }
        else if (WindowAt(p) is CanvasWindow w)
        {
            if (t.Slot is Slot s) ToolPlace(w, s);
            else
            {
                t.Window = w;
                selected.Clear();
                selected.Add(w);
                Redraw();
            }
        }
        else FinishTool(cancel: false);
    }

    /// `w` into `slot` of the tool's screen: a window in the half a quarter is part of moves to its
    /// other quarter, one in its way leaves (see Screens.MakeWay).
    void ToolPlace(CanvasWindow w, Slot slot)
    {
        if (tool is not ScreenTool t) return;
        var there = ScreenMembers(t.Screen).Where(m => m.w != w).ToList();
        var placements = new List<(CanvasWindow w, Slot slot)> { (w, slot) };
        var stay = new List<CanvasWindow>();
        var ways = Screens.MakeWay(slot, there.Select(m => m.slot).ToList());
        for (int i = 0; i < there.Count; i++)
        {
            if (ways[i] == there[i].slot) stay.Add(there[i].w);
            else if (ways[i] is Slot now) placements.Add((there[i].w, now));
        }
        Arrange(placements, t.Screen.Origin, stay, "tool");
        t.Steps++;
        t.Slot = null;
        t.Window = null;
        selected.Clear();
        Redraw();
    }

    /// Return or a click on empty canvas: done. Esc: everything it did undone.
    void FinishTool(bool cancel)
    {
        if (tool is not ScreenTool t) return;
        tool = null;
        if (cancel) for (int i = 0; i < t.Steps; i++) Undo();
        selected.Clear();
        Log.Info($"screen tool: {(cancel ? "cancelled" : "done")} ({t.Steps} placed)");
        Redraw();
    }

    /// The click after "Same size as...": the window clicked gives its size; anywhere else, nothing.
    void FinishSizing(Vec p)
    {
        var w = sizing;
        sizing = null;
        hoverCursor = IDC_ARROW;
        SetCursor(LoadCursor(0, IDC_ARROW));
        if (w != null && WindowAt(p) is CanvasWindow source && source != w)
            ResizeWindow(w, source.Frame.Size, null, $"same size as {source}");
    }

    /// Windows that get a title, bottom-most first: not tiny, in view, and not with their top
    /// under a window in front (the title would sit on that one's).
    IEnumerable<(CanvasWindow w, RectD view)> Labels()
    {
        for (int i = 0; i < windows.Count; i++)
        {
            var r = camera.ToView(windows[i].Frame);
            if (r.W < 80 || !r.Intersects(View)) continue;
            var top = new Vec(r.X + r.W / 2, r.Y + 1);
            if (windows.Skip(i + 1).Any(f => camera.ToView(f.Frame).Contains(top))) continue;
            yield return (windows[i], r);
        }
    }

    /// As on the Mac: the app's name; hovered, "App — window title".
    string LabelText(CanvasWindow w) =>
        w == hovered && w.Title.Length > 0 && w.Title != w.AppName ? $"{w.AppName} — {w.Title}" : w.AppName;

    // MARK: Drawing

    /// The backdrop, plus (zoomed out and still) a label above each window and a ring around
    /// the one under the pointer. Both sit outside the pictures, so DWM doesn't cover them.
    void Paint(nint hdc, int width, int height)
    {
        wallpaper.Draw(hdc, width, height, settings.Wallpaper);
        if (!active || gliding || animation != null) return;
        // DWM thumbnails can't have anything drawn over them: titles, ring and guides go here,
        // under them. Shared visuals draw all that in their own tree (Redraw).
        if (pictures.DrawsDecorations) return;
        double k = GetDpiForWindow(overlay.Hwnd) / 96.0;
        nint font = Gdi32.CreateFont(-(int)(13 * k), 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
        nint pill = Gdi32.CreateSolidBrush(Gdi32.RGB(32, 32, 34));
        nint oldFont = Gdi32.SelectObject(hdc, font);
        nint oldPen = Gdi32.SelectObject(hdc, Gdi32.GetStockObject(Gdi32.NULL_PEN));
        nint oldBrush = Gdi32.SelectObject(hdc, pill);
        Gdi32.SetBkMode(hdc, Gdi32.TRANSPARENT);
        Gdi32.SetTextColor(hdc, Gdi32.RGB(240, 240, 240));
        foreach (var (w, r) in settings.ShowNames ? Labels() : [])
        {
            string label = LabelText(w);
            var measure = new RECT(0, 0, 4000, 100);
            DrawText(hdc, label, -1, ref measure, DT_SINGLELINE | DT_NOPREFIX | DT_CALCRECT);
            int pad = (int)(10 * k), h = (int)(22 * k);
            int lw = (int)Math.Min(measure.Width + pad * 2, r.W);
            int lx = (int)(r.X + (r.W - lw) / 2), ly = (int)(r.Y - h - 6 * k);
            Gdi32.RoundRect(hdc, lx, ly, lx + lw, ly + h, h, h);
            var text = new RECT(lx + pad, ly, lx + lw - pad, ly + h);
            DrawText(hdc, label, -1, ref text, DT_SINGLELINE | DT_VCENTER | DT_CENTER | DT_NOPREFIX | DT_END_ELLIPSIS);
        }
        // Rings, the selection box and the marquee's outline (no × buttons: they'd sit on the
        // pictures, which cover the backdrop; Ctrl+W still closes).
        var marks = CurrentMarks(k);
        nint blue = Gdi32.CreateSolidBrush(Gdi32.RGB(76, 154, 255));
        void Outline(RectD o, int t)
        {
            int x0 = (int)Math.Round(o.X), y0 = (int)Math.Round(o.Y), x1 = (int)Math.Round(o.Right), y1 = (int)Math.Round(o.Bottom);
            foreach (var s in new[] { new RECT(x0, y0, x1, y0 + t), new RECT(x0, y1 - t, x1, y1), new RECT(x0, y0, x0 + t, y1), new RECT(x1 - t, y0, x1, y1) })
            {
                var strip = s;
                FillRect(hdc, ref strip, blue);
            }
        }
        int gap = Math.Max(1, (int)Math.Round(2 * k)), thin = Math.Max(1, (int)Math.Round(k));
        foreach (var (_, r, isSelected) in marks.Rings)
        {
            int t = Math.Max(2, (int)Math.Round((isSelected ? 4 : 3) * k));
            Outline(r.Inset(-(gap + t), -(gap + t)), t);
        }
        if (marks.SelectionBox is RectD box) Outline(box.Inset(-8 * k, -8 * k), thin);
        if (marks.Marquee is RectD m) Outline(m, thin);
        // The minimap, plainly (DWM thumbnails cover anything drawn here, so it's drawn where it
        // mostly won't be under one: the bottom-right corner).
        var map = MinimapNow(k);
        nint panelBrush = Gdi32.CreateSolidBrush(map.Dark ? Gdi32.RGB(31, 31, 33) : Gdi32.RGB(247, 247, 250));
        nint blockBrush = Gdi32.CreateSolidBrush(map.Dark ? Gdi32.RGB(118, 118, 120) : Gdi32.RGB(198, 198, 200));
        RECT R(RectD r) => new((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Right), (int)Math.Round(r.Bottom));
        var panelRect = R(map.Panel);
        FillRect(hdc, ref panelRect, panelBrush);
        foreach (var b in map.Windows) { var br = R(b); FillRect(hdc, ref br, blockBrush); }
        Outline(map.Viewport.Inset(-Minimap.RingOutset * k, -Minimap.RingOutset * k), Math.Max(1, (int)Math.Round((map.FramesAll ? 1 : 2) * k)));
        Gdi32.DeleteObject(panelBrush);
        Gdi32.DeleteObject(blockBrush);
        Gdi32.DeleteObject(blue);
        if (!guidesOverPictures && guides.Count > 0)
        {
            // DWM thumbnails draw over us: guides go underneath, visible between the pictures.
            nint pink = Gdi32.CreateSolidBrush(Gdi32.RGB(255, 56, 94));
            int t = Math.Max(1, (int)k);
            foreach (var g in guides)
            {
                Vec a = camera.ToView(g.From), b = camera.ToView(g.To);
                var line = a.X == b.X
                    ? new RECT((int)a.X - t / 2, (int)Math.Min(a.Y, b.Y), (int)a.X - t / 2 + t, (int)Math.Max(a.Y, b.Y))
                    : new RECT((int)Math.Min(a.X, b.X), (int)a.Y - t / 2, (int)Math.Max(a.X, b.X), (int)a.Y - t / 2 + t);
                FillRect(hdc, ref line, pink);
            }
            Gdi32.DeleteObject(pink);
        }
        Gdi32.SelectObject(hdc, oldBrush);
        Gdi32.SelectObject(hdc, oldPen);
        Gdi32.SelectObject(hdc, oldFont);
        Gdi32.DeleteObject(pill);
        Gdi32.DeleteObject(font);
    }

    // MARK: Commands (from expansectl, over a named pipe)

    void Command(Request request)
    {
        var parts = request.Text.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        string arg = parts.Length > 1 ? parts[1].Trim() : "";
        // Not the arguments of pick and close: they're window titles.
        Log.Info($"command: {(verb is "pick" or "close" && arg.Length > 0 ? verb + " (title)" : request.Text.Trim())}");
        // For testing: any program of yours can reach this pipe, and these fake the screen or say
        // where updates come from.
        if (Updater.IsRelease && verb is "update-source" or "screen" or "monitor" or "pictures")
        {
            request.Reply("not in a release");
            return;
        }
        switch (verb)
        {
            case "state": request.Reply(State()); break;
            case "update": // check now; `update install`: and install what's found (expanse://update?install=1)
                updater.Check((outcome, text) =>
                {
                    request.Reply($"{outcome}: {text}");
                    if (outcome == Updater.Outcome.Ready && arg == "install") InstallUpdate();
                });
                break;
            case "update-source": // testing: ask somewhere else for the latest release (none: GitHub)
                updater.Source = Uri.TryCreate(arg, UriKind.Absolute, out var source) ? source : null;
                request.Reply(updater.Source?.ToString() ?? "GitHub");
                break;
            case "windows": request.Reply(CanvasWindow.Describe()); break;
            case "centre": CentreCurrentWindow(); WhenIdle(request); break;
            case "restoreall": RestoreAll(); request.Reply("done"); break;
            case "fit": // the 0 key, zoomed out: everything in view (at 100%, nothing)
                if (active && !gliding) { CancelAnimation(); Animate(FitCamera(1), 0.22); }
                WhenIdle(request);
                break;
            case "zoom" when double.TryParse(arg, System.Globalization.CultureInfo.InvariantCulture, out double scale) && double.IsFinite(scale):
                if (active && !gliding) ZoomKey(Math.Clamp(scale, Camera.MinScale, Camera.MaxScale));
                WhenIdle(request);
                break;
            case "pan":
            {
                // Two finite numbers, or it does nothing: a bad number mustn't poison the camera.
                var numbers = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var d = numbers.Select(v => double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out double n) && double.IsFinite(n) ? n : (double?)null).ToArray();
                if (active && !gliding && d.Length == 2 && d[0] is double dx && d[1] is double dy) PanBy(new Vec(-dx, -dy));
                request.Reply(State());
                break;
            }
            case "focus": // a window of the app named (its name or exe), as expanse://focus?app=
                if (windows.LastOrDefault(w => w.AppName.Equals(arg, StringComparison.OrdinalIgnoreCase) ||
                                               w.App.Equals(arg, StringComparison.OrdinalIgnoreCase)) is CanvasWindow f)
                {
                    if (active) Exit(f); else Glide(f);
                    WhenIdle(request);
                }
                else request.Reply($"no window of {arg}");
                break;
            case "login": // Open at Login on or off
                if (arg is "on" or "off") LoginItem.Set(arg == "on");
                request.Reply($"open at login {(LoginItem.IsOn ? "on" : "off")}");
                break;
            case "corner": // Hot Corner: off, all, topLeft, topRight, bottomLeft, bottomRight
                if (HotCorner.Choices.Any(c => c.key == arg)) { settings.HotCorner = arg; settings.Save(); }
                request.Reply($"hot corner {settings.HotCorner}");
                break;
            case "welcome": ShowWelcome(); request.Reply("shown"); break;
            case "menu": // the panel, as a click on the tray icon opens it
                panel.Show(tray.IconRect());
                request.Reply(State());
                break;
            case "menuclose":
                panel.Close(restoreFocus: true);
                request.Reply("closed");
                break;
            case "motion" when arg is "follow" or "glide" or "jump":
                settings.Motion = arg;
                settings.Save();
                request.Reply(arg);
                break;
            case "gap" when double.TryParse(arg, out double gap):
                settings.WindowGap = gap;
                settings.Save();
                Layout.Gap = settings.ValidGap;
                request.Reply($"{Layout.Gap}");
                break;
            case "poweroff" when !Updater.IsRelease: // what a sign-out or restart starting does
                WillPowerOff();
                request.Reply("paused");
                break;
            case "names": // Show Window Names on or off
                settings.ShowNames = arg == "on";
                settings.Save();
                request.Reply($"window names {(settings.ShowNames ? "shown" : "hidden")}");
                break;
            case "logging": // Detailed Logging on or off
                if ((arg == "on") != settings.DetailedLogging) ToggleDetailedLogging();
                request.Reply($"detailed logging {(settings.DetailedLogging ? "on" : "off")}");
                break;
            case "copylogs": CopyLogs(); request.Reply("copied"); break;
            case "admin": // as Include admin windows in Settings
                request.Reply(Elevation.IsElevated ? "starting again as you" : "starting again as administrator (Windows asks first)");
                ToggleAdminWindows();
                break;
            case "log": request.Reply(Log.Recent(int.TryParse(arg, out int n) ? n : 60)); break;
            case "toggle": Toggle(); WhenIdle(request); break;
            case "zoomout": Enter(zoomOut: true); WhenIdle(request); break;
            case "back": Exit(null); WhenIdle(request); break;
            case "pick":
                if (Find(arg) is CanvasWindow w) { if (active) Exit(w); else { Sync(); Glide(w); } WhenIdle(request); }
                else request.Reply($"no window matches \"{arg}\"");
                break;
            case "view":
            {
                var v = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(double.Parse).ToArray();
                if (!active || v.Length != 3) { request.Reply("view X Y SCALE, while zoomed out"); break; }
                animation = null;
                camera = new Camera(new Vec(v[0], v[1]), v[2]);
                Relayout();
                request.Reply(State());
                break;
            }
            case "close":
                if (Find(arg) is CanvasWindow c) { PostMessage(c.Hwnd, WM_CLOSE, 0, 0); request.Reply($"closing {c}"); }
                else request.Reply($"no window matches \"{arg}\"");
                break;
            case "pictures":
                if (active) { request.Reply("back to 100% first"); break; }
                pictures.Dispose();
                pictures = Pictures.Create(overlay.Hwnd, arg);
                request.Reply(pictures.Name);
                break;
            case "bench": StartBench(request, double.TryParse(arg, out double secs) ? secs : 5); break;
            case "hop" when Enum.TryParse<Direction>(arg, ignoreCase: true, out var d): Navigate(d); WhenIdle(request); break;
            case "tidy": Tidy(); WhenIdle(request); break;
            case "screen":
            {
                // Pretend the screen is W x H (the Mac's screen?w=&h=), or the real one again.
                var v = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(double.Parse).ToArray();
                screenOverride = v.Length == 2 ? new SizeD(v[0], v[1]) : null;
                DisplaysChanging(100);
                request.Reply(screenOverride is SizeD o ? $"pretending the screen is {o.W:0}x{o.H:0}" : "the real screen");
                break;
            }
            case "monitor":
            {
                // Pretend there's another monitor at X Y W H (testing several monitors), or none.
                var v = arg.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                pretendMonitors.Clear();
                if (v.Length == 4) pretendMonitors.Add(new RECT(v[0], v[1], v[0] + v[2], v[1] + v[3]));
                DisplaysChanging(100);
                request.Reply(v.Length == 4 ? $"pretending there's a monitor at {pretendMonitors[0]}" : "no pretend monitors");
                break;
            }
            case "snapshot":
                Save();
                if (lastLayout != null) Snapshot(lastLayout);
                request.Reply(string.Join("\n", LayoutStore.Snapshots().Select(LayoutStore.Describe)));
                break;
            case "restore" when int.TryParse(arg, out int which):
            {
                var snapshots = LayoutStore.Snapshots();
                if (which < 0 || which >= snapshots.Count || LayoutStore.Load(snapshots[which]) is not SavedLayout layout)
                {
                    request.Reply($"no snapshot {which} (there are {snapshots.Count})");
                    break;
                }
                RestoreLayout(layout);
                WhenIdle(request);
                break;
            }
            case "minimize" or "unminimize":
            {
                // A window off the canvas for now (minimised) is found among the departed.
                nint h = Find(arg)?.Hwnd ?? departed.Keys.FirstOrDefault(d => Title(d).Contains(arg, StringComparison.OrdinalIgnoreCase));
                if (h == 0) { request.Reply($"no window matches \"{arg}\""); break; }
                ShowWindow(h, verb == "minimize" ? SW_MINIMIZE : SW_RESTORE);
                request.Reply($"{verb}d {Title(h)}");
                break;
            }
            case "pause": Pause(); request.Reply(State()); break;
            case "resume": Resume(); request.Reply(State()); break;
            case "autocentre":
                settings.AutoCentre = arg != "off";
                settings.Save();
                request.Reply($"auto-centre {(settings.AutoCentre ? "on" : "off")}");
                break;
            case "quit":
                request.Reply("bye");
                Quit();
                break;
            default:
                request.Reply("commands: state, log [N], toggle, zoomout, back, pick <title|app|0xHWND>, close <same>, view X Y SCALE, pictures shared|dwm, hop left|right|up|down, tidy, screen [W H], snapshot, restore N, minimize|unminimize <same>, pause, resume, autocentre on|off, bench [SECONDS], quit");
                break;
        }
    }

    void WhenIdle(Request request)
    {
        idleWaiters.Add(request);
        if (animation == null && !gliding) CompleteIdleWaiters();
    }

    void CompleteIdleWaiters()
    {
        if (animation != null || gliding) return;
        var state = State();
        foreach (var r in idleWaiters) r.Reply(state);
        idleWaiters.Clear();
    }

    string State()
    {
        nint fg = GetForegroundWindow();
        return JsonSerializer.Serialize(new
        {
            active,
            gliding,
            pictures = pictures.Name,
            picturesLost = pictures.Lost,
            version = Updater.CurrentVersion,
            release = Updater.IsRelease,
            updateReady = updater.Ready?.release.Version,
            paused,
            guides = guides.Select(g => $"{g.From.X:0},{g.From.Y:0} -> {g.To.X:0},{g.To.Y:0}"),
            guidesOverPictures,
            settings = new { settings.AutoCentre, settings.Wallpaper, settings.Motion, gap = Layout.Gap, lowMotion = LowMotion },
            groups = Layout.ScreenGroups(windows.Select(w => w.Frame).ToList(), WorkSize).Select(g => g.Select(i => $"0x{windows[i].Hwnd:X}").ToArray()).ToArray(),
            undoSteps = undoSteps.Count,
            screenTool = tool != null,
            panelShown = panel.IsShown,
            settling = suspendTracking,
            animating = animation != null,
            camera = new { x = camera.Origin.X, y = camera.Origin.Y, scale = camera.Scale },
            screen = monitor.ToString(),
            otherMonitors = otherMonitors.Select(m => m.ToString()),
            dpi,
            elsewhere = elsewhere.Select(h => $"0x{h:X} {Title(h)}"),
            workArea = work.ToString(),
            foreground = new { hwnd = $"0x{fg:X}", title = Title(fg) },
            hovered = hovered?.ToString(),
            selected = windows.Where(selected.Contains).Select(w => w.ToString()),
            marquee = marquee?.ToString(),
            spaceHeld,
            returnCamera = returnCamera?.ToString(),
            lastAnimation,
            lastFocus,
            lastOverlayFocus,
            windows = windows.Select(w => new
            {
                hwnd = $"0x{w.Hwnd:X}",
                app = w.App,
                title = w.Title,
                canvas = w.Frame.ToString(),
                view = camera.ToView(w.Frame).ToString(),
                screen = Dwm.FrameBounds(w.Hwnd).ToRectD().ToString(),
                owned = w.Owned.Select(o => $"{o} canvas {o.Frame} screen {Dwm.FrameBounds(o.Hwnd).ToRectD()}"),
                maximised = w.Maximised ? (w.RestoredByUs ? "restored by Expanse" : "yes") : null,
                dpi = GetDpiForWindow(w.Hwnd),
                original = w.Original?.ToString(),
                home = w.Home?.ToString(),
                preferred = $"{w.Preferred.W:0}x{w.Preferred.H:0}",
            }),
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    /// Puts every window back where it was before Expanse moved it, then quits.
    // MARK: Centring, Restore All

    /// Ctrl+Alt+C: the window you're in, to the middle of the screen at 100% (the Mac's ⌃⌥C).
    public void CentreCurrentWindow()
    {
        if (paused || gliding) return;
        var w = active ? (hovered ?? windows.LastOrDefault()) : CanvasWindowOf(GetForegroundWindow()) ?? CanvasWindowOf(lastFocusedWindow);
        if (w == null) return;
        Log.Info($"centre {w}");
        if (active) Exit(w); else Glide(w);
    }

    /// Ctrl+Alt+Shift+`, or the tray: auto-centring on or off (off suits side-by-side work).
    void ToggleAutoCentre()
    {
        settings.AutoCentre = !settings.AutoCentre;
        settings.Save();
        Log.Info($"auto-centre {(settings.AutoCentre ? "on" : "off")}");
        tray.Notify(settings.AutoCentre ? "Auto-centre on" : "Auto-centre off",
            settings.AutoCentre ? "A window you switch to glides into view." : "Switching windows leaves the view where it is.");
    }

    bool pendingRestoreAll;

    /// The last resort (tray): every window off the screen comes into view, stacked down and to
    /// the right from the top middle, and stays there on the canvas. As on the Mac.
    public void RestoreAll()
    {
        if (paused || gliding) return;
        if (active) { pendingRestoreAll = true; Exit(null); return; }
        var view = new RectD(0, 0, ViewSize.X, ViewSize.Y);
        int i = 0;
        foreach (var w in windows)
        {
            var r = camera.ToView(w.Frame);
            if (view.Inset(-1, -1).Contains(r)) continue;
            var at = new Vec(view.W / 2 - r.W / 2 + i % 8 * 28, work.Top - monitor.Top + 40 + i % 8 * 28);
            var before = w.Frame.Origin;
            var c = camera.ToCanvas(at);
            w.Frame = w.Frame with { X = Layout.Round(c.X), Y = Layout.Round(c.Y) };
            NoteUserMove(w, before);
            Place(w);
            i++;
        }
        Log.Info($"restore all: {i} windows brought into view");
        ScheduleSave();
    }

    // MARK: Welcome

    /// Shortcuts another app holds (Program fills this in), for Welcome & Shortcuts to mention.
    public readonly List<string> ShortcutProblems = new();

    /// Welcome & Shortcuts: an ordinary window, so zoomed out it waits until the canvas has gone,
    /// or it would open underneath (as on the Mac).
    public void ShowWelcome()
    {
        if (active && !gliding) Exit(null);
        // In front: Windows lets a program take the foreground only now and then (see Focus).
        if (Welcome.Show(settings.HotCorner, ShortcutProblems) is var w and not 0) Log.Info($"welcome: focus {Focus(w)}");
        if (!settings.WelcomeShown) { settings.WelcomeShown = true; settings.Save(); }
    }

    /// First launch: Welcome & Shortcuts opens by itself.
    public void WelcomeIfNew()
    {
        if (!settings.WelcomeShown) ShowWelcome();
    }

    // MARK: Troubleshooting

    void ToggleDetailedLogging()
    {
        settings.DetailedLogging = !settings.DetailedLogging;
        settings.Save();
        if (settings.DetailedLogging) Log.StartFresh();
        Log.ToFile = settings.DetailedLogging;
        Log.Info($"detailed logging {(settings.DetailedLogging ? "on" : "off")}");
    }

    void CopyLogs()
    {
        var lines = new[]
        {
            $"Canvas: {windows.Count} windows, {(paused ? "paused" : "running")}, auto-centre {(settings.AutoCentre ? "on" : "off")}, hot corner {settings.HotCorner}",
            $"Desktop picture background {(settings.Wallpaper ? "on" : "off")}, window names {(settings.ShowNames ? "shown" : "hidden")}, pictures {pictures.Name}, detailed logging {(settings.DetailedLogging ? "on" : "off")}",
            $"Glides and zooms: {settings.Motion}{(LowMotion ? " (jumping)" : "")}, gaps between windows {Layout.Gap}",
        };
        bool copied = BugReport.Copy(overlay.Hwnd, lines);
        Log.Info(copied ? "copied logs for a bug report" : "copy logs: the clipboard was busy");
        tray.Notify(copied ? "Logs copied" : "Couldn't copy the logs",
            copied ? (settings.DetailedLogging ? "Paste them into an issue, with a line about what happened."
                                               : "Paste them into an issue. For more, turn on Detailed Logging and try again.")
                   : "The clipboard was busy. Try again in a moment.");
    }

    static void ShowLogFile()
    {
        if (File.Exists(Log.FilePath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{Log.FilePath}\"") { UseShellExecute = false });
    }

    // MARK: Updates

    /// Runs `action` on the UI thread, from a background task.
    void Post(Action action)
    {
        posted.Enqueue(action);
        PostMessage(overlay.Hwnd, WM_RUN, 0, 0);
    }

    /// Found by itself: the tray icon says so, once per version; clicking the note opens the panel,
    /// which has a banner to install it.
    void UpdateReady(Updater.Release release)
    {
        if (settings.UpdateNoted == release.Version) return;
        settings.UpdateNoted = release.Version;
        settings.Save();
        tray.Notify($"Expanse {release.Version} is ready to install",
            "Install it from the tray icon (click here). Expanse restarts, and your windows stay where they are.");
        panel.Refresh();
    }

    /// Check for Updates…: you asked, so you hear how it went.
    void CheckForUpdates() => updater.Check((outcome, text) =>
    {
        switch (outcome)
        {
            case Updater.Outcome.DevelopmentBuild: Tell("Updates come with release builds", text); break;
            case Updater.Outcome.Failed: Tell("Couldn't check for updates", text); break;
            case Updater.Outcome.UpToDate: Tell("You're up to date", text); break;
            case Updater.Outcome.Ready: AskToInstall(); break;
        }
    });

    void AskToInstall()
    {
        if (updater.Ready is not { } ready) return;
        if (Ask($"Expanse {ready.release.Version} is ready to install",
                "Expanse restarts, and your windows stay where they are.\n\nInstall it now?")) InstallUpdate();
    }

    /// Swaps the new Expanse in and hands over to it: windows stay where they are, as when
    /// switching to administrator.
    void InstallUpdate()
    {
        if (active || updater.Ready is not { } ready) return;
        Exception? notStarted = null;
        if (updater.Install(path =>
            {
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = false }); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { notStarted = e; }
            }) is string why)
        {
            Tell($"Couldn't install Expanse {ready.release.Version}", $"{why}\n\nIts page on GitHub is open instead.");
            return;
        }
        if (notStarted != null)
        {
            Log.Info($"couldn't start the new Expanse: {notStarted.Message}");
            Tell($"Expanse {ready.release.Version} is installed", "Start Expanse again to use it.");
        }
        HandOver();
    }

    static void Tell(string title, string text) =>
        MessageBox(0, text, title, MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST);

    static bool Ask(string title, string text) =>
        MessageBox(0, text, title, MB_YESNO | MB_ICONINFORMATION | MB_SETFOREGROUND | MB_TOPMOST) == IDYES;

    // MARK: Admin windows

    /// Admin windows seen, each logged once; the first ever also gets a note from the tray icon.
    readonly HashSet<nint> adminWindows = new();

    void NoteAdminWindows(List<nint> found)
    {
        // Off the canvas, an admin window is wherever you put it: a spot saved from when Expanse
        // ran as administrator is stale, and taking it back later would move it out from under you.
        foreach (var h in found)
        {
            GetWindowThreadProcessId(h, out uint pid);
            savedPool.RemoveAll(e => e.Hwnd == h && e.Pid == pid);
        }
        foreach (var h in found.Where(adminWindows.Add))
        {
            Log.Info($"admin window {CanvasWindow.Describe(h)} stays off the canvas: Expanse isn't running as administrator");
            if (settings.AdminNoteShown) continue;
            string title = Title(h);
            if (title.Length > 40) title = title[..39] + "…";
            tray.Notify("Expanse can't move admin windows",
                $"\"{title}\" runs as administrator. To include such windows, turn on Include admin windows in Expanse's Settings (its tray icon, then the gear).");
            settings.AdminNoteShown = true;
            settings.Save();
        }
        adminWindows.RemoveWhere(h => !IsWindow(h));
    }

    /// Include Admin Windows: Expanse starts again as administrator (Windows asks you), or, ticked
    /// already, as you. The new one takes over where this one is (HandOver).
    void ToggleAdminWindows()
    {
        bool want = !Elevation.IsElevated;
        if (active) return;
        if ((want ? Elevation.StartElevated() : Elevation.StartNormal()) is string why)
        {
            Log.Info($"{(want ? "run as administrator" : "run as you")}: {why}");
            return;
        }
        settings.RunAsAdmin = want;
        settings.Save();
        Log.Info(want ? "handing over to Expanse run as administrator" : "handing over to Expanse run as you");
        // Run as you, the next one can't move admin windows: they go back where they were first,
        // or one parked off screen would be stranded there.
        if (!want && windows.Where(Elevation.AdminWindow).ToList() is { Count: > 0 } admin)
        {
            Originals.Restore(admin);
            Log.Info($"put {admin.Count} admin windows back first: Expanse run as you can't move them");
        }
        HandOver();
    }

    /// Quits leaving everything as it is for the Expanse taking over: windows where they are, the
    /// layout saved, and where they were before Expanse moved them (originals.json) kept for it.
    void HandOver()
    {
        events.Dispose();
        desktopInput.Dispose();
        tray.Dispose();
        Save(handOver: true);
        Originals.Save(windows);
        PostQuitMessage(0);
    }

    public void Quit(string why = "asked")
    {
        Log.Info($"quitting: {why}");
        panel.Close(restoreFocus: false);
        events.Dispose();
        desktopInput.Dispose();
        tray.Dispose();
        if (!paused)
        {
            Save(cleanExit: true);
            Originals.Restore(windows);
        }
        PostQuitMessage(0);
    }

    // MARK: Bench (frame pacing of the pictures while the camera moves)

    sealed class Bench
    {
        public required Request Request;
        public long Start, Deadline;
        public readonly List<double> Gaps = new(), Layouts = new();
        public TimeSpan Cpu;
        public TimeSpan? DwmCpu;
    }

    /// Zoomed out, swings the camera between the overview and 2.5x closer, one second each
    /// way, for `seconds`, and replies with frame timing.
    void StartBench(Request request, double seconds)
    {
        if (!active || gliding) { request.Reply("zoom out first"); return; }
        bench = new Bench
        {
            Request = request, Start = Stopwatch.GetTimestamp(),
            Deadline = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency),
            Cpu = Process.GetCurrentProcess().TotalProcessorTime, DwmCpu = DwmCpuTime(),
        };
        var overview = OverviewCamera();
        var close = Camera.Centered(overview.Center(ViewSize), overview.Scale * 2.5, ViewSize);
        void Swing(bool outward)
        {
            if (Stopwatch.GetTimestamp() >= bench!.Deadline) { FinishBench(); return; }
            Animate(outward ? overview : close, 1.0, () => Swing(!outward));
        }
        Swing(false);
    }

    void FinishBench()
    {
        var b = bench!;
        bench = null;
        double wall = Ms(b.Start);
        var gaps = b.Gaps.Order().ToList();
        double P(double q) => gaps.Count == 0 ? 0 : gaps[Math.Min(gaps.Count - 1, (int)(q * gaps.Count))];
        var dwmCpu = DwmCpuTime();
        b.Request.Reply(JsonSerializer.Serialize(new
        {
            mode = pictures.Name,
            windows = pictures.Count,
            seconds = wall / 1000,
            frames = b.Gaps.Count + 1,
            fps = (b.Gaps.Count + 1) / (wall / 1000),
            gapMs = new { p50 = P(0.5), p95 = P(0.95), p99 = P(0.99), max = gaps.LastOrDefault() },
            layoutMs = new { avg = b.Layouts.DefaultIfEmpty().Average(), max = b.Layouts.DefaultIfEmpty().Max() },
            cpuPercentOneCore = (Process.GetCurrentProcess().TotalProcessorTime - b.Cpu).TotalMilliseconds / wall * 100,
            dwmCpuPercentOneCore = b.DwmCpu is TimeSpan d0 && dwmCpu is TimeSpan d1 ? (d1 - d0).TotalMilliseconds / wall * 100 : (double?)null,
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    static TimeSpan? DwmCpuTime()
    {
        try { return Process.GetProcessesByName("dwm").FirstOrDefault()?.TotalProcessorTime; }
        catch (Exception) { return null; }
    }
}
