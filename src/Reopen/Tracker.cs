using System.Diagnostics;
using static Reopen.Native;

namespace Reopen;

/// <summary>An app window Reopen is watching, with the facts it'll need once the window is gone.</summary>
internal sealed class Watched
{
    public IntPtr Hwnd;
    public uint Pid;
    public string Class = "", Title = "", Name = "", Folder = "";
    public ProcessFacts Proc = new();
    public DateTime Born;
    public DateTime? HiddenAt;
    public bool ReportedHidden;        // hidden long enough to count as closed (an app closing to the tray)
    public string State = "normal";
    public int[] Normal = new int[4];
    public int[] Frame = { -32000, -32000, -32000, -32000 };
    public bool IsExplorer => Class == "CabinetWClass";

    public ClosedWindow ToClosed() => new()
    {
        Name = Name, Title = Title, Class = Class, Exe = Proc.Exe, CommandLine = Proc.CommandLine,
        WorkingDir = Proc.WorkingDir, AppId = Proc.AppId, Folder = Folder, State = State,
        Normal = (int[])Normal.Clone(), Frame = (int[])Frame.Clone(), ClosedAt = DateTime.Now,
        Hwnd = ReportedHidden ? Hwnd.ToInt64() : 0,
    };
}

/// <summary>
/// Keeps facts about every ordinary app window while it's alive (a process that's gone can't be asked
/// anymore), and reports when one closes. Leaves out tool windows, dialogs and popups (owned windows),
/// cloaked windows, the shell, the other p4rkr tools' windows, elevated apps it
/// can't read, and anything that closes while the session is logging off.
/// </summary>
internal sealed class Tracker : IDisposable
{
    static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow",
        "MultitaskingViewFrame", "ForegroundStaging", "Shell_InputSwitchTopLevelWindow",
    };

    /// <summary>Never remembered: the shell's own parts, and the other p4rkr tools.</summary>
    static readonly HashSet<string> SkipProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Reopen", "Crumple", "Glow", "Lasso", "PasteWheel", "Stamp", "Switchboard", "HaloDesk", "Homing", "Loupe", "Inline", "Morph", "Handpad",
        "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "TextInputHost", "LockApp",
        "SystemSettingsAdminFlows", "consent", "LogonUI", "Taskmgr", "dwm", "csrss", "winlogon", "OpenWith", "PickerHost",
    };

    static readonly uint OwnPid = (uint)Environment.ProcessId;

    readonly Dictionary<IntPtr, Watched> _watched = new();
    readonly Dictionary<IntPtr, DateTime> _maybe = new();      // shown, not yet ready (no title yet…)
    readonly HashSet<IntPtr> _dirty = new();
    readonly Dictionary<uint, (ProcessFacts facts, DateTime read)> _procs = new();
    readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 300 };
    readonly WinEventProc _proc;
    readonly List<IntPtr> _hooks = new();
    DateTime _lastScan;
    object? _shell;

    /// <summary>A window closed for real (not during logoff, not a flash of a splash screen).</summary>
    public event Action<ClosedWindow>? Closed;
    /// <summary>A new app window is ready (has a title and a process we can read).</summary>
    public event Action<Watched>? Appeared;
    /// <summary>A window that had closed to the tray is showing again.</summary>
    public event Action<Watched>? Reshown;

    public bool SessionEnding { get; set; }
    public IReadOnlyCollection<Watched> All => _watched.Values;

    public Tracker()
    {
        _proc = OnEvent;
        foreach (var (a, b) in new[] { (EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND),
                                       (EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND),
                                       (EVENT_OBJECT_DESTROY, EVENT_OBJECT_HIDE),
                                       (EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_NAMECHANGE) })
            _hooks.Add(SetWinEventHook(a, b, IntPtr.Zero, _proc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS));
        _timer.Tick += (_, _) => Tick();
        Scan(startup: true);
        _timer.Start();
    }

    // ---- events -------------------------------------------------------------------------------------

    void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
        try
        {
            switch (evt)
            {
                case EVENT_OBJECT_DESTROY:
                    if (_watched.Remove(hwnd, out var gone)) Gone(gone);
                    _maybe.Remove(hwnd);
                    break;
                case EVENT_OBJECT_SHOW:
                    if (_watched.TryGetValue(hwnd, out var back))
                    {
                        back.HiddenAt = null;
                        _dirty.Add(hwnd);
                        if (back.ReportedHidden)
                        {
                            back.ReportedHidden = false;
                            Log.Write($"showing again: {back.Name} \"{Trim(back.Title)}\"");
                            Reshown?.Invoke(back);
                        }
                    }
                    else _maybe[hwnd] = DateTime.Now;
                    break;
                case EVENT_OBJECT_HIDE:
                    if (_watched.TryGetValue(hwnd, out var hid))
                    {
                        Capture(hid);          // last good look while it still exists
                        hid.HiddenAt ??= DateTime.Now;
                    }
                    break;
                case EVENT_OBJECT_NAMECHANGE:
                    if (_watched.ContainsKey(hwnd)) _dirty.Add(hwnd);
                    else if (!_maybe.ContainsKey(hwnd) && GetWindow(hwnd, GW_OWNER) == IntPtr.Zero && IsWindowVisible(hwnd))
                        _maybe[hwnd] = DateTime.Now;   // got its title just now
                    break;
                default:
                    if (_watched.ContainsKey(hwnd)) _dirty.Add(hwnd);
                    break;
            }
        }
        catch (Exception ex) { Log.Write($"event: {ex.Message}"); }
    }

    void Tick()
    {
        try
        {
            foreach (var (h, since) in _maybe.ToList())
            {
                if (!IsWindow(h)) { _maybe.Remove(h); continue; }
                if (TryWatch(h, DateTime.Now) is { } w) { _maybe.Remove(h); Appeared?.Invoke(w); }
                else if ((DateTime.Now - since).TotalSeconds > 4) _maybe.Remove(h);
            }
            ReportHidden(1.5);
            foreach (var h in _dirty.ToList())
            {
                _dirty.Remove(h);
                if (_watched.TryGetValue(h, out var w)) Refresh(w);
            }
            if ((DateTime.Now - _lastScan).TotalSeconds >= 3) Scan(startup: false);
        }
        catch (Exception ex) { Log.Write($"tick: {ex.Message}"); }
    }

    /// <summary>
    /// App windows hidden for <paramref name="seconds"/> and still there closed to the tray (Steam, Discord…).
    /// The wait keeps a window that's hidden only for a blink off the list; the key calls this with 0, so
    /// closing something and pressing straight away brings it back.
    /// </summary>
    public void ReportHidden(double seconds)
    {
        foreach (var w in _watched.Values.Where(w => w.HiddenAt is { } at && !w.ReportedHidden &&
                                                     (DateTime.Now - at).TotalSeconds >= seconds)
                                         .OrderBy(w => w.HiddenAt).ToList())
        {
            if (!IsWindow(w.Hwnd) || IsWindowVisible(w.Hwnd)) { w.HiddenAt = null; continue; }
            w.ReportedHidden = true;
            Remember(w, "closed to the tray");
        }
    }

    /// <summary>Look at every top-level window: watch new ones, refresh the rest, notice any that vanished unseen.</summary>
    void Scan(bool startup)
    {
        _lastScan = DateTime.Now;
        var seen = new HashSet<IntPtr>();
        var fresh = new List<Watched>();
        EnumWindows((h, _) =>
        {
            seen.Add(h);
            try
            {
                if (_watched.TryGetValue(h, out var w)) { if (IsWindowVisible(h)) Capture(w); }
                else if (TryWatch(h, startup ? DateTime.MinValue : DateTime.Now) is { } nw) fresh.Add(nw);
            }
            catch { }
            return true;
        }, IntPtr.Zero);
        foreach (var h in _watched.Keys.Where(h => !seen.Contains(h) && !IsWindow(h)).ToList())
            if (_watched.Remove(h, out var gone)) Gone(gone);
        // Working folders can change (a console that cd'd somewhere): read them again now and then.
        foreach (var pid in _procs.Keys.ToList())
            if ((DateTime.Now - _procs[pid].read).TotalSeconds > 20 && _watched.Values.Any(w => w.Pid == pid))
            {
                var again = ProcessFacts.Read(pid);
                if (again.Readable)
                {
                    _procs[pid] = (again, DateTime.Now);
                    foreach (var w in _watched.Values.Where(w => w.Pid == pid)) w.Proc = again;
                }
            }
            else if (!_watched.Values.Any(w => w.Pid == pid)) _procs.Remove(pid);
        if (!startup) foreach (var w in fresh) Appeared?.Invoke(w);
    }

    // ---- which windows ------------------------------------------------------------------------------

    Watched? TryWatch(IntPtr h, DateTime born)
    {
        if (!IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return null;
        int style = Native.Style(h), ex = ExStyle(h);
        if ((style & WS_CHILD) != 0) return null;
        if ((ex & WS_EX_TOOLWINDOW) != 0 || (ex & WS_EX_NOACTIVATE) != 0) return null;
        string title = WindowText(h);
        if (string.IsNullOrWhiteSpace(title)) return null;
        string only = Settings.Current.OnlyTitlesStartingWith;
        if (only.Length > 0 && !title.StartsWith(only, StringComparison.Ordinal)) return null;
        string cls = ClassOf(h);
        if (ShellClasses.Contains(cls)) return null;
        if (Cloaked(h)) return null;

        GetWindowThreadProcessId(h, out uint pid);
        if (pid == OwnPid || pid == 0) return null;
        if (cls == "ApplicationFrameWindow")
        {
            // A Store app's frame belongs to ApplicationFrameHost; the app itself is in the frame's core window.
            IntPtr core = FindWindowEx(h, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
            if (core == IntPtr.Zero) return null;
            GetWindowThreadProcessId(core, out pid);
        }
        var proc = Facts(pid);
        if (!proc.Readable || (proc.Elevated && !ProcessFacts.SelfElevated)) return null;
        string exeName = Path.GetFileNameWithoutExtension(proc.Exe);
        if (SkipProcesses.Contains(exeName)) return null;
        if (exeName.Equals("explorer", StringComparison.OrdinalIgnoreCase) && cls != "CabinetWClass") return null;
        if (exeName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) return null;

        var w = new Watched { Hwnd = h, Pid = pid, Class = cls, Title = title, Proc = proc, Born = born, Name = NameOf(proc.Exe, cls) };
        Capture(w);
        if (w.IsExplorer) w.Folder = ExplorerFolder(h, title);
        _watched[h] = w;
        return w;
    }

    ProcessFacts Facts(uint pid)
    {
        if (_procs.TryGetValue(pid, out var f)) return f.facts;
        var facts = ProcessFacts.Read(pid);
        // A helper process that owns the window (Steam's steamwebhelper.exe): start the app it belongs to.
        for (int up = 0; up < 3 && facts.Readable; up++)
        {
            var parent = ProcessFacts.AppParent(pid, facts.Exe);
            if (parent is null) break;
            (pid, facts) = parent.Value;
        }
        _procs[pid] = (facts, DateTime.Now);
        return facts;
    }

    string NameOf(string exe, string cls)
    {
        if (cls == "CabinetWClass") return "File Explorer";
        if (_names.TryGetValue(exe, out var n)) return n;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exe);
            n = !string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription.Trim()
              : !string.IsNullOrWhiteSpace(vi.ProductName) ? vi.ProductName.Trim() : "";
        }
        catch { n = ""; }
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        if (n.Length == 0 || n.Length > 40) n = Path.GetFileNameWithoutExtension(exe);
        _names[exe] = n;
        return n;
    }

    // ---- keeping facts fresh --------------------------------------------------------------------------

    void Refresh(Watched w)
    {
        if (!IsWindow(w.Hwnd)) return;
        string title = WindowText(w.Hwnd);
        bool renamed = title.Length > 0 && title != w.Title;
        if (title.Length > 0) w.Title = title;
        Capture(w);
        if (w.IsExplorer && (renamed || w.Folder.Length == 0)) w.Folder = ExplorerFolder(w.Hwnd, w.Title) is { Length: > 0 } f ? f : w.Folder;
    }

    /// <summary>Where the window is: its restored rectangle (screen pixels), how it shows, and its visible frame.</summary>
    static void Capture(Watched w)
    {
        var wp = Placement(w.Hwnd);
        if (wp.rcNormalPosition.Width <= 0 || wp.rcNormalPosition.Height <= 0) return;
        var (dx, dy) = Setup.Now().WorkspaceOffset;
        var n = wp.rcNormalPosition;
        w.Normal = new[] { n.Left + dx, n.Top + dy, n.Right + dx, n.Bottom + dy };
        if (wp.showCmd == SW_SHOWMINIMIZED)
        {
            // Closed from the taskbar while minimized: it comes back the way it would have restored.
            w.State = (wp.flags & WPF_RESTORETOMAXIMIZED) != 0 ? "max" : "normal";
            w.Frame = new[] { -32000, -32000, -32000, -32000 };
            return;
        }
        if (!IsWindowVisible(w.Hwnd)) return;     // hidden: keep the last look
        var fr = VisibleRect(w.Hwnd);
        w.State = wp.showCmd == SW_SHOWMAXIMIZED ? "max" : "normal";
        w.Frame = new[] { fr.Left, fr.Top, fr.Right, fr.Bottom };
    }

    /// <summary>The folder a File Explorer window shows (the tab whose name is in the title, with tabs).</summary>
    public string ExplorerFolder(IntPtr hwnd, string title)
    {
        try
        {
            _shell ??= Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            dynamic shell = _shell!;
            dynamic wins = shell.Windows();
            string first = "";
            int count = wins.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic? item = wins.Item(i);
                if (item is null) continue;
                long h;
                try { h = Convert.ToInt64(item.HWND); } catch { continue; }
                if (h != hwnd.ToInt64()) continue;
                string path = "", name = "";
                try { path = (string)item.Document.Folder.Self.Path; } catch { }
                try { name = (string)item.LocationName; } catch { }
                if (path.Length == 0) continue;
                if (first.Length == 0) first = path;
                if (name.Length > 0 && title.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return path;
            }
            return first;
        }
        catch (Exception ex)
        {
            Log.Write($"couldn't ask File Explorer for its folder: {ex.Message}");
            _shell = null;
            return "";
        }
    }

    // ---- closing --------------------------------------------------------------------------------------

    void Gone(Watched w)
    {
        if (w.ReportedHidden) return;            // already remembered when it closed to the tray
        Remember(w, "closed");
    }

    void Remember(Watched w, string how)
    {
        string what = $"{w.Name} \"{Trim(w.Title)}\"";
        if (SessionEnding) { Log.Write($"{how} during logoff, not kept: {what}"); return; }
        if (!Settings.Current.Enabled) return;
        if ((DateTime.Now - w.Born).TotalSeconds < 1.5) return;                 // a flash (splash screen)
        if (Launcher.ClosedByUs.Remove(w.Hwnd)) { Log.Write($"{how} by Reopen itself, not kept: {what}"); return; }
        var e = w.ToClosed();
        e.File = Files.Guess(e);
        Log.Write($"{how}: {what} {w.State} {w.Normal[0]},{w.Normal[1]} {w.Normal[2] - w.Normal[0]}x{w.Normal[3] - w.Normal[1]}" +
                  (e.File.Length > 0 ? " (found its file)" : ""));
        Closed?.Invoke(e);
    }

    public static string Trim(string s) => s.Length > 50 ? s[..50] + "…" : s;

    public void Dispose()
    {
        _timer.Stop();
        _timer.Dispose();
        foreach (var h in _hooks) UnhookWinEvent(h);
    }
}
