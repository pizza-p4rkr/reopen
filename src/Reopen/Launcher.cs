using System.Diagnostics;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// Starts a closed window's app again (or opens its folder) and, when the new window shows up, puts it back
/// where the old one was and brings it forward.
/// </summary>
internal sealed class Launcher
{
    sealed class Pending
    {
        public required ClosedWindow Entry;
        public uint Pid;
        public DateTime Started;
        public required HashSet<IntPtr> Before;
        public bool ShownDirectly;
        public Process? Launched;          // a browser we started: to notice when its start got lost
        public bool Retried, SaidWaiting;
        /// <summary>The browser was still running in the background: its first window is a fresh one to press
        /// the browser's own restore in. Then the restored window is the one to place, and the fresh one goes.</summary>
        public bool RestoreInto;
        public IntPtr Blank;
        public string BlankTitle = "";
        public DateTime BlankAt;
        public IntPtr Hidden;              // the helper window, made see-through the moment it showed
    }

    /// <summary>How long to wait for a browser's old copy to finish shutting down before starting it anyway.</summary>
    const double BrowserWait = 20;

    /// <summary>Windows Reopen closed itself (a browser's blank helper window): never remembered as closed.</summary>
    public static readonly HashSet<IntPtr> ClosedByUs = new();

    /// <summary>Some of this browser's processes are still running (closing, or kept in the background).</summary>
    static bool BrowserAlive(string exe, int except = 0) =>
        Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)).Any(x => x.Id != except);

    /// <summary>
    /// Chromium browsers remember their own closed windows, tabs and all. Rather than start a blank window,
    /// Reopen lets the browser restore: Ctrl+Shift+T in a running one, "restore last session" in a fresh one.
    /// </summary>
    static readonly HashSet<string> Chromium = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "vivaldi", "opera", "opera_gx", "thorium", "chromium", "arc",
    };

    static bool IsChromium(ClosedWindow e) => e.AppId.Length == 0 && e.Exe.Length > 0 &&
        Chromium.Contains(Path.GetFileNameWithoutExtension(e.Exe)) && e.Class.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal);

    readonly List<Pending> _pending = new();

    /// <summary>A browser never opened a window, even after waiting for it and trying again.</summary>
    public event Action<ClosedWindow>? NoWindow;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };

    readonly WinEventProc _showProc;
    IntPtr _showHook;

    public Launcher()
    {
        _showProc = OnShow;
        _timer.Tick += (_, _) =>
        {
            // An app that closed to the tray and didn't show itself when started again: show its window.
            foreach (var p in _pending.Where(p => p.Entry.Hwnd != 0 && !p.ShownDirectly && (DateTime.Now - p.Started).TotalSeconds > 3))
            {
                p.ShownDirectly = true;
                var h = (IntPtr)p.Entry.Hwnd;
                if (StillHidden(p.Entry)) { Log.Write("  showing its hidden window directly"); ShowWindow(h, 5 /* SW_SHOW */); }
            }
            // (A browser we're still waiting on to finish shutting down gets longer: see below.)
            foreach (var p in _pending.Where(p => (DateTime.Now - p.Started).TotalSeconds >
                                                  (p.Launched is not null && !p.Retried ? BrowserWait + 3 : Settings.Current.WaitSeconds)).ToList())
            {
                _pending.Remove(p);
                if (p.Blank != IntPtr.Zero && IsWindow(p.Blank))
                {
                    // The browser restored into its fresh window (or had nothing to restore): that's the one.
                    Log.Write($"  {p.Entry.Name} restored into the window it opened; putting that one back");
                    if (p.Hidden == p.Blank) Unhide(p.Blank);
                    if (Settings.Current.PutBackWhereItWas) Place(p.Blank, p.Entry);
                    continue;
                }
                Log.Write($"  no window from {p.Entry.Name} within {Settings.Current.WaitSeconds} s; left it where the app put it");
                if (p.Launched is not null || p.Retried) NoWindow?.Invoke(p.Entry);
            }
            // A browser whose start was handed to its own copy that was still shutting down (closing the last
            // window keeps it busy for a few seconds): no window, and the process we started is gone. Once
            // the old copy has finished closing, start it once more.
            foreach (var p in _pending.Where(p => p.Launched is not null && !p.Retried && (DateTime.Now - p.Started).TotalSeconds > 2.5).ToList())
            {
                bool exited;
                try { exited = p.Launched!.HasExited; } catch { exited = true; }
                if (!exited || RunningWindowOf(p.Entry.Exe) != IntPtr.Zero) continue;
                // Its old copy is still shutting down: wait for it to finish (a fresh start then restores the last
                // session, tabs and all), unless it keeps running in the background and never does.
                int old = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(p.Entry.Exe))
                                 .Count(x => { try { return x.StartTime < p.Started; } catch { return false; } });
                double waited = (DateTime.Now - p.Started).TotalSeconds;
                if (old > 0 && waited < BrowserWait)
                {
                    if (!p.SaidWaiting) { p.SaidWaiting = true; Log.Write($"  {p.Entry.Name} is still shutting down ({old} processes): waiting for it"); }
                    continue;
                }
                p.Retried = true;
                p.RestoreInto = BrowserAlive(p.Entry.Exe);
                if (p.RestoreInto) WatchForHelper();
                Log.Write($"  starting {p.Entry.Name} again after {waited:0} s" +
                          (p.RestoreInto ? $" (it's still running in the background, {old} processes)" : " (it has finished closing)"));
                try
                {
                    p.Launched = Process.Start(BrowserStart(p.Entry, restore: !p.RestoreInto));
                    p.Started = DateTime.Now;
                    if (p.Launched is { } np) { p.Pid = (uint)np.Id; AllowSetForegroundWindow(np.Id); }
                }
                catch (Exception ex) { Log.Write($"  couldn't start it again: {ex.Message}"); }
            }
            if (_pending.Count == 0) _timer.Stop();
            if (!_pending.Any(p => p.RestoreInto && p.Blank == IntPtr.Zero) && _showHook != IntPtr.Zero)
            {
                UnhookWinEvent(_showHook);
                _showHook = IntPtr.Zero;
            }
        };
    }

    // ---- the browser's helper window, never seen ------------------------------------------------------

    /// <summary>Watch windows appearing while a browser's helper window is due (only then).</summary>
    void WatchForHelper()
    {
        if (_showHook == IntPtr.Zero)
            _showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, _showProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    /// <summary>
    /// A window just showed. If it's the helper window of a browser we're restoring, make it see-through
    /// straight away, before it's had a chance to paint (the tracker only notices new windows a moment later).
    /// </summary>
    void OnShow(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        try
        {
            var p = _pending.FirstOrDefault(p => p.RestoreInto && p.Blank == IntPtr.Zero && p.Hidden == IntPtr.Zero);
            if (p is null || p.Before.Contains(hwnd) || GetAncestor(hwnd, 2 /* GA_ROOT */) != hwnd) return;
            if (!ClassOf(hwnd).StartsWith("Chrome_WidgetWin", StringComparison.Ordinal)) return;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!string.Equals(ProcessPath(pid), p.Entry.Exe, StringComparison.OrdinalIgnoreCase)) return;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)(ExStyle(hwnd) | WS_EX_LAYERED));
            SetLayeredWindowAttributes(hwnd, 0, 0, 2 /* LWA_ALPHA */);
            p.Hidden = hwnd;
        }
        catch { }
    }

    /// <summary>Make a helper window that turned out to be the restored one visible again.</summary>
    static void Unhide(IntPtr h)
    {
        SetLayeredWindowAttributes(h, 0, 255, 2);
        SetWindowLongPtr(h, GWL_EXSTYLE, (IntPtr)(ExStyle(h) & ~WS_EX_LAYERED));
    }

    /// <summary>A visible window of this program (a browser window that's still open), or zero.</summary>
    static IntPtr RunningWindowOf(string exe)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || Cloaked(h) || WindowText(h).Length == 0) return true;
            GetWindowThreadProcessId(h, out uint pid);
            if (string.Equals(ProcessPath(pid), exe, StringComparison.OrdinalIgnoreCase)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// Only which profile it was: its other switches can stop a window from opening at all (a copy Windows
    /// started in the background has --no-startup-window), and its pages would open again as extra tabs
    /// next to the restored ones.
    /// </summary>
    static string ChromiumArgs(string commandLine)
    {
        var keep = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     ProcessFacts.ArgumentsOf(commandLine), @"--(profile-directory|user-data-dir)=(""[^""]*""|\S+)",
                     System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            keep.Add(m.Value);
        return string.Join(" ", keep);
    }

    static ProcessStartInfo BrowserStart(ClosedWindow e, bool restore)
    {
        string args = ChromiumArgs(e.CommandLine);
        // A fresh copy restores its last session itself. A running one opens a helper window to press its
        // restore key in (made see-through as it shows: see OnShow).
        if (restore) args = (args + " --restore-last-session").Trim();
        string dir = e.WorkingDir.Length > 0 && Directory.Exists(e.WorkingDir) ? e.WorkingDir : Path.GetDirectoryName(e.Exe) ?? "";
        return new ProcessStartInfo(e.Exe, args) { WorkingDirectory = dir, UseShellExecute = false };
    }

    /// <summary>Bring the browser's window forward and press its own Ctrl+Shift+T (it restores the closed window).</summary>
    static void PressBrowserRestore(IntPtr win)
    {
        Front(win);
        Task.Delay(150).ContinueWith(_ =>
        {
            const byte CTRL = 0x11, SHIFT = 0x10, T = 0x54;
            const uint UP = 2;
            // Let go of anything still held from the user's own press first, so the browser sees a clean chord.
            keybd_event(T, 0, UP, UIntPtr.Zero);
            keybd_event(CTRL, 0, 0, UIntPtr.Zero); keybd_event(SHIFT, 0, 0, UIntPtr.Zero);
            keybd_event(T, 0, 0, UIntPtr.Zero); keybd_event(T, 0, UP, UIntPtr.Zero);
            keybd_event(SHIFT, 0, UP, UIntPtr.Zero); keybd_event(CTRL, 0, UP, UIntPtr.Zero);
        });
    }

    /// <summary>Start it. False (and why) when it can't be started at all.</summary>
    public bool Start(ClosedWindow e, out string why)
    {
        why = "";
        var before = new HashSet<IntPtr>();
        EnumWindows((h, _) => { before.Add(h); return true; }, IntPtr.Zero);
        uint pid = 0;
        Process? launched = null;
        bool restoreInto = false;
        try
        {
            if (IsChromium(e))
            {
                if (!File.Exists(e.Exe)) { why = "Its program isn't there anymore"; return false; }
                if (RunningWindowOf(e.Exe) is var win && win != IntPtr.Zero)
                {
                    Log.Write($"  {e.Name} is still open: asking it to restore its closed window");
                    PressBrowserRestore(win);
                }
                else
                {
                    // Fully closed: start it with "restore last session". Still running in the background (it
                    // keeps itself around, or is still closing): that flag does nothing there, so start a plain
                    // window and press the browser's own restore in it once it shows.
                    restoreInto = BrowserAlive(e.Exe);
                    launched = Process.Start(BrowserStart(e, restore: !restoreInto));
                    pid = (uint)(launched?.Id ?? 0);
                }
            }
            else if (e.Class == "CabinetWClass")
            {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                if (e.Folder.Length > 0 && !e.Folder.StartsWith("::") && !Directory.Exists(e.Folder))
                {
                    why = "That folder isn't there anymore";
                    return false;
                }
                var p = Process.Start(new ProcessStartInfo(explorer, e.Folder.Length > 0 ? Quote(e.Folder) : "") { UseShellExecute = false });
                pid = (uint)(p?.Id ?? 0);
            }
            else if (e.AppId.Length > 0)
            {
                var mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                int hr = mgr.ActivateApplication(e.AppId, Args(e) is { Length: > 0 } a ? a : null, 0, out pid);
                if (hr < 0)
                {
                    why = $"Windows wouldn't start it (0x{hr:X8})";
                    return false;
                }
            }
            else
            {
                if (!File.Exists(e.Exe)) { why = "Its program isn't there anymore"; return false; }
                string dir = e.WorkingDir.Length > 0 && Directory.Exists(e.WorkingDir) ? e.WorkingDir : Path.GetDirectoryName(e.Exe) ?? "";
                var psi = new ProcessStartInfo(e.Exe, Args(e)) { WorkingDirectory = dir, UseShellExecute = false };
                Process? p;
                try { p = Process.Start(psi); }
                catch (System.ComponentModel.Win32Exception wx) when (wx.NativeErrorCode == 740)
                {
                    why = "It needs administrator rights";
                    return false;
                }
                pid = (uint)(p?.Id ?? 0);
            }
        }
        catch (Exception ex)
        {
            why = ex.Message;
            return false;
        }
        if (pid != 0) AllowSetForegroundWindow((int)pid);
        _pending.Add(new Pending { Entry = e, Pid = pid, Started = DateTime.Now, Before = before, Launched = launched, RestoreInto = restoreInto });
        if (restoreInto) WatchForHelper();
        _timer.Start();
        return true;
    }

    /// <summary>A new app window showed up: if it's one we're waiting for, put it in place.</summary>
    public void Appeared(Watched w)
    {
        if (_pending.Count == 0) return;
        var p = _pending.FirstOrDefault(p => (p.Entry.Hwnd == w.Hwnd.ToInt64() || !p.Before.Contains(w.Hwnd)) && IsTheOne(p, w));
        if (p is null) return;
        var e = p.Entry;
        if (p.RestoreInto && p.Blank == IntPtr.Zero)
        {
            // The plain window of a browser that was running in the background: ask it to restore the closed
            // window, and keep waiting for that one.
            p.Blank = w.Hwnd;
            p.BlankTitle = w.Title;
            p.BlankAt = DateTime.Now;
            p.Before.Add(w.Hwnd);
            p.Launched = null;
            p.Started = DateTime.Now;
            Log.Write($"  {e.Name} is up: asking it to restore its closed window");
            if (p.Hidden == w.Hwnd) Log.Write("  (its helper window is see-through)");
            PressBrowserRestore(w.Hwnd);
            return;
        }
        _pending.Remove(p);
        if (p.Hidden == w.Hwnd) Unhide(w.Hwnd);      // the helper became the restored window after all
        Log.Write($"  its window is back after {(DateTime.Now - p.Started).TotalSeconds:0.0} s: \"{Tracker.Trim(w.Title)}\"");
        // The blank window is only seconds old, so it's still ours (its title may have changed as it loaded).
        if (p.Blank != IntPtr.Zero && p.Blank != w.Hwnd && IsWindow(p.Blank) && (DateTime.Now - p.BlankAt).TotalSeconds < 10)
        {
            Log.Write("  closing the blank window it started with");
            ClosedByUs.Add(p.Blank);
            PostMessage(p.Blank, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        }
        if (Settings.Current.PutBackWhereItWas)
        {
            Place(w.Hwnd, e);
            // Some apps put themselves where they like right after showing: look again a couple of times.
            foreach (int ms in new[] { 400, 1200 })
                Task.Delay(ms).ContinueWith(_ => Program.Ui.Post(_ => { if (IsWindow(w.Hwnd) && !IsAt(w.Hwnd, e)) Place(w.Hwnd, e); }, null));
        }
        Front(w.Hwnd);
        Task.Delay(1300).ContinueWith(_ => Program.Ui.Post(_ => { if (IsWindow(w.Hwnd)) Front(w.Hwnd); }, null));
    }

    static bool IsTheOne(Pending p, Watched w)
    {
        var e = p.Entry;
        if (e.Hwnd != 0 && e.Hwnd == w.Hwnd.ToInt64()) return true;      // the tray app's own window, back
        if (e.Class == "CabinetWClass")
            return w.IsExplorer && (e.Folder.Length == 0 || w.Folder.Length == 0 || string.Equals(w.Folder, e.Folder, StringComparison.OrdinalIgnoreCase));
        if (p.Pid != 0 && w.Pid == p.Pid) return true;
        if (e.AppId.Length > 0 && w.Proc.AppId == e.AppId) return true;
        return e.Exe.Length > 0 && string.Equals(w.Proc.Exe, e.Exe, StringComparison.OrdinalIgnoreCase);
    }

    // ---- placing --------------------------------------------------------------------------------------

    /// <summary>The saved spot, moved onto a screen if the screen it was on is gone.</summary>
    static (RECT normal, RECT? frame) Target(ClosedWindow e, Setup setup)
    {
        var normal = new RECT(e.Normal[0], e.Normal[1], e.Normal[2], e.Normal[3]);
        RECT? frame = e.Frame[0] > -30000 ? new RECT(e.Frame[0], e.Frame[1], e.Frame[2], e.Frame[3]) : null;
        long area = (long)normal.Width * normal.Height;
        if (area > 0 && setup.VisibleArea(normal) < area * 0.3)
        {
            var work = setup.Nearest(normal).Work;
            normal = Fit(normal, work);
            frame = null;
        }
        return (normal, frame);
    }

    public static void Place(IntPtr h, ClosedWindow e)
    {
        if (e.Normal[2] - e.Normal[0] <= 0) return;
        var setup = Setup.Now();
        var (normal, frame) = Target(e, setup);
        var (dx, dy) = setup.WorkspaceOffset;
        var wp = Placement(h);
        wp.length = System.Runtime.InteropServices.Marshal.SizeOf<WINDOWPLACEMENT>();
        wp.flags = 0;
        wp.rcNormalPosition = new RECT(normal.Left - dx, normal.Top - dy, normal.Right - dx, normal.Bottom - dy);
        if (e.State == "max" && IsZoomed(h) && setup.Nearest(VisibleRect(h)).Device != setup.Nearest(normal).Device)
        {
            // Windows won't move a maximized window to another screen by maximizing it again: step it out first.
            var step = wp;
            step.showCmd = SW_SHOWNOACTIVATE;
            SetWindowPlacement(h, ref step);
        }
        wp.showCmd = e.State == "max" ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL;
        if (!SetWindowPlacement(h, ref wp))
        {
            Log.Write($"  couldn't move it (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");
            return;
        }
        if (e.State == "normal" && frame is { } f)
        {
            // A snapped window's restored rectangle isn't where it showed: put the visible frame back too.
            GetWindowRect(h, out var outer);
            var vis = VisibleRect(h);
            int l = vis.Left - outer.Left, t = vis.Top - outer.Top, r = outer.Right - vis.Right, b = outer.Bottom - vis.Bottom;
            SetWindowPos(h, IntPtr.Zero, f.Left - l, f.Top - t, f.Width + l + r, f.Height + t + b,
                SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
    }

    /// <summary>Already where it should be (same state, same screen, same rectangle within a couple of pixels).</summary>
    public static bool IsAt(IntPtr h, ClosedWindow e)
    {
        var setup = Setup.Now();
        var (normal, frame) = Target(e, setup);
        if (e.State == "max")
            return IsZoomed(h) && setup.Nearest(VisibleRect(h)).Device == setup.Nearest(normal).Device;
        if (IsZoomed(h) || IsIconic(h)) return false;
        var want = frame ?? normal;
        var vis = frame is null ? Normalized(h, setup) : VisibleRect(h);
        return Math.Abs(vis.Left - want.Left) <= 2 && Math.Abs(vis.Top - want.Top) <= 2 &&
               Math.Abs(vis.Right - want.Right) <= 2 && Math.Abs(vis.Bottom - want.Bottom) <= 2;
    }

    static RECT Normalized(IntPtr h, Setup setup)
    {
        var (dx, dy) = setup.WorkspaceOffset;
        var n = Placement(h).rcNormalPosition;
        return new RECT(n.Left + dx, n.Top + dy, n.Right + dx, n.Bottom + dy);
    }

    static RECT Fit(RECT r, RECT work)
    {
        int w = Math.Min(r.Width, work.Width), h = Math.Min(r.Height, work.Height);
        int x = Math.Clamp(r.Left, work.Left, work.Right - w), y = Math.Clamp(r.Top, work.Top, work.Bottom - h);
        return new RECT(x, y, x + w, y + h);
    }

    /// <summary>Bring the reopened window to the front (the one time Reopen moves focus).</summary>
    public static void Front(IntPtr h)
    {
        KeyHook.NoteChain(reopened: true);
        if (GetForegroundWindow() == h) return;
        if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
        if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;
        IntPtr fg = GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        BringWindowToTop(h);
        SetForegroundWindow(h);
        if (attached) AttachThreadInput(me, fgThread, false);
    }

    /// <summary>The hidden window of an app that closed to the tray is still there (and still that app's).</summary>
    public static bool StillHidden(ClosedWindow e)
    {
        var h = (IntPtr)e.Hwnd;
        return e.Hwnd != 0 && IsWindow(h) && !IsWindowVisible(h) && ClassOf(h) == e.Class;
    }

    static string Quote(string s) => s.Contains(' ') || s.Contains(',') ? $"\"{s}\"" : s;

    /// <summary>The old arguments, or the file it had open when its command line didn't say.</summary>
    static string Args(ClosedWindow e)
    {
        string a = ProcessFacts.ArgumentsOf(e.CommandLine);
        return a.Length == 0 && e.File.Length > 0 && File.Exists(e.File) ? $"\"{e.File}\"" : a;
    }
}
