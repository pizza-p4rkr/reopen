using System.Drawing.Drawing2D;
using System.IO.Pipes;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// Reopen: Ctrl+Shift+T for everything. Press the key and the last app, folder or window you closed comes
/// back where it was; press again for the one before. A tray app; a second launch (or Reopen.exe --quit /
/// --reload / --reopen / --forget / --report) talks to the running copy over the "Reopen" pipe, which only
/// this Windows user can reach.
/// </summary>
internal static class Program
{
    public const string PipeName = "Reopen";
    public const string Website = "https://p4rkr.online/tools/reopen/";
    public static SynchronizationContext Ui { get; private set; } = new();

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--export-icon")
        {
            AppIcon.Export(args[1]);
            return;
        }
        if (args.Length == 1 && args[0] is "--quit" or "--reload" or "--reopen" or "--forget" or "--report")
        {
            Send(args[0][2..]);
            return;
        }

        using var single = new Mutex(true, @"Local\Reopen.SingleInstance", out bool first);
        if (!first)
        {
            // Already running: say so (people double-click again when nothing seems to happen).
            Send("hello");
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => Log.Write($"error: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"crash: {e.ExceptionObject}");
        using var app = new ReopenApp(atStartup: args.Contains("--startup"));
        Application.Run(app);
    }

    static void Send(string command)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(1000);
            using var w = new StreamWriter(pipe);
            w.Write(command);
        }
        catch { /* not running */ }
    }

    public static void SetUi(SynchronizationContext ui) => Ui = ui;
}

internal sealed class ReopenApp : ApplicationContext
{
    readonly NotifyIcon _tray;
    readonly Sink _sink;
    readonly Card _card = new();
    readonly Tracker _tracker;
    readonly Launcher _launcher = new();
    readonly KeyHook _key;
    readonly ClosedList _list = ClosedList.Load();

    static readonly string[] KeyChoices = { "Ctrl+Shift+T", "Ctrl+Alt+T", "Ctrl+Alt+R", "Ctrl+Alt+F6", "Off" };

    public ReopenApp(bool atStartup)
    {
        Program.SetUi(SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext());
        _sink = new Sink(this);
        _tracker = new Tracker();
        _tracker.Closed += e => { if (Settings.Current.Enabled) { _list.Push(e); KeyHook.NoteChain(reopened: false); } };
        _tracker.Appeared += w => _launcher.Appeared(w);
        _launcher.NoWindow += e => Card($"{e.Name} didn't open", "It may still be closing: try again in a moment", quiet: true);
        _tracker.Reshown += w =>
        {
            _launcher.Appeared(w);
            // Back by itself (its tray icon) or by us: it's not closed anymore.
            foreach (var e in _list.Items.Where(e => e.Hwnd == w.Hwnd.ToInt64()).ToList()) _list.Remove(e);
        };
        _key = new KeyHook(() => Program.Ui.Post(_ => ReopenLast(), null));
        _key.Bind(Settings.Current);

        _tray = new NotifyIcon { Icon = AppIcon.Tray(), Text = "Reopen", Visible = true };
        RefreshTray();
        _tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) RefreshTray(); };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            RefreshTray();
            typeof(NotifyIcon).GetMethod("ShowContextMenu",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(_tray, null);
        };

        ListenForCommands();
        Startup.Repair();
        Log.Write($"Reopen {AppIcon.Version} started{(ProcessFacts.SelfElevated ? " as administrator" : "")}: key {Settings.Current.Key}, watching {_tracker.All.Count} windows, {_list.Items.Count} remembered as closed" +
                  (Settings.Current.OnlyTitlesStartingWith.Length > 0 ? $", test filter \"{Settings.Current.OnlyTitlesStartingWith}\"" : ""));

        if (!Settings.Current.Welcomed)
        {
            // Reopen can only bring back what closes while it's running, so it starts with Windows from the
            // first run (one switch in the tray turns that off).
            Settings.Current.Welcomed = true;
            Settings.Save(Settings.Current);
            if (!Startup.Enabled) Startup.Set(true);
            Program.Ui.Post(_ => _card.Show("Reopen is running in the tray",
                $"{KeyHint()} brings back what you close · starts with Windows", seconds: 5), null);
        }
        else if (!atStartup)
            Program.Ui.Post(_ => Hello(), null);
    }

    string KeyHint() => _key.On ? $"{_key.Text}" : "The tray menu";

    void Hello() => _card.Show("Reopen is running in the tray", $"{KeyHint()} brings back what you close", seconds: 5);

    // ---- bringing things back ---------------------------------------------------------------------------

    void ReopenLast()
    {
        if (!Settings.Current.Enabled) return;
        _tracker.ReportHidden(0);      // closed to the tray a moment ago: counts now
        if (_list.Items.Count == 0)
        {
            Card("Nothing closed to bring back", "Reopen remembers what closes while it's running", quiet: true);
            return;
        }
        Bring(_list.Items[0]);
    }

    void Bring(ClosedWindow e)
    {
        _list.Remove(e);
        if (_launcher.Start(e, out string why))
        {
            Log.Write($"reopening {e.Name} \"{Tracker.Trim(e.Title)}\"");
            string sub = e.Detail;
            if (_list.Items.Count > 0) sub += (sub.Length > 0 ? " · " : "") + $"again for {_list.Items[0].Name}";
            Card($"Reopened {e.Name}", sub.Length > 0 ? sub : "Where it was", near: new RECT(e.Normal[0], e.Normal[1], e.Normal[2], e.Normal[3]));
        }
        else
        {
            Log.Write($"couldn't reopen {e.Name} \"{Tracker.Trim(e.Title)}\": {why}");
            Card($"Couldn't reopen {e.Name}", why, quiet: true);
        }
    }

    void Card(string title, string sub, bool quiet = false, RECT? near = null)
    {
        if (Settings.Current.ShowCard) _card.Show(title, sub, quiet: quiet, near: near);
    }

    void Forget()
    {
        int n = _list.Items.Count;
        _list.Clear();
        Log.Write($"forgot {n} closed windows");
        Card(n == 1 ? "Forgot 1 closed window" : $"Forgot {n} closed windows", "The list starts fresh from now", quiet: true);
    }

    void Report()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  key {_key.Text} (hook {(_key.On ? "on" : "off")}), enabled {Settings.Current.Enabled}, filter \"{Settings.Current.OnlyTitlesStartingWith}\"");
        sb.AppendLine($"watching {_tracker.All.Count} windows:");
        foreach (var w in _tracker.All)
            sb.AppendLine($"  {w.Hwnd.ToInt64()} {w.Name} \"{Tracker.Trim(w.Title)}\" {w.Class} {w.State} {string.Join(",", w.Normal)}" +
                          (w.Folder.Length > 0 ? $" folder {w.Folder}" : "") + (w.Proc.AppId.Length > 0 ? " packaged" : ""));
        sb.AppendLine($"recently closed ({_list.Items.Count}), newest first:");
        foreach (var e in _list.Items) sb.AppendLine($"  {e.Label} · {e.State} {string.Join(",", e.Normal)} · {ClosedWindow.Ago(e.ClosedAt)}");
        File.WriteAllText(Path.Combine(Settings.Dir, "report.txt"), sb.ToString());
    }

    // ---- commands from Switchboard (and tests) ----------------------------------------------------------

    void ListenForCommands()
    {
        Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Program.PipeName, PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await server.WaitForConnectionAsync();
                    using var reader = new StreamReader(server);
                    string command = (await reader.ReadToEndAsync()).Trim().ToLowerInvariant();
                    Log.Write($"pipe command: {command}");
                    Program.Ui.Post(_ => Command(command), null);
                }
                catch (Exception ex)
                {
                    Log.Write($"pipe: {ex.Message}");
                    await Task.Delay(500);
                }
            }
        });
    }

    void Command(string command)
    {
        switch (command)
        {
            case "quit": ExitThread(); break;
            case "hello": Hello(); break;
            case "reload":
                Settings.Reload();
                _key.Bind(Settings.Current);
                RefreshTray();
                Log.Write($"settings reloaded: key {Settings.Current.Key}, enabled {Settings.Current.Enabled}" +
                          (Settings.Current.OnlyTitlesStartingWith.Length > 0 ? $", test filter \"{Settings.Current.OnlyTitlesStartingWith}\"" : ""));
                break;
            case "reopen": ReopenLast(); break;
            case "forget": Forget(); break;
            case "report": Report(); break;
        }
    }

    // ---- tray -------------------------------------------------------------------------------------------

    void RefreshTray()
    {
        var s = Settings.Current;
        _tray.Text = !s.Enabled ? "Reopen (off)" : _key.On ? $"Reopen: {_key.Text} brings back what you closed" : "Reopen";
        if (_tray.Text.Length > 63) _tray.Text = "Reopen";
        var old = _tray.ContextMenuStrip;
        _tray.ContextMenuStrip = BuildMenu();
        old?.Dispose();
    }

    ContextMenuStrip BuildMenu()
    {
        var s = Settings.Current;
        var menu = new ContextMenuStrip { Renderer = new DarkRenderer(), ShowImageMargin = false, ShowCheckMargin = true, Font = new Font("Segoe UI", 9.5f) };
        int n = _list.Items.Count;
        menu.Items.Add(new ToolStripLabel(!s.Enabled ? "Off: not remembering closed windows"
            : n == 0 ? "Nothing closed yet" : n == 1 ? "1 closed window remembered" : $"{n} closed windows remembered") { ForeColor = DarkRenderer.Muted });
        menu.Items.Add(new ToolStripMenuItem("Bring back the last one", null, (_, _) => ReopenLast())
        { ShortcutKeyDisplayString = _key.On ? _key.Text : null, Enabled = s.Enabled && n > 0 });

        var recent = new ToolStripMenuItem("Recently closed") { Enabled = n > 0 };
        recent.DropDown.BackColor = DarkRenderer.Bg;
        if (recent.DropDown is ToolStripDropDownMenu dd) { dd.ShowImageMargin = false; dd.Renderer = new DarkRenderer(); }
        foreach (var e in _list.Items)
        {
            var item = new ToolStripMenuItem(e.Label.Replace("&", "&&"), null, (_, _) => Bring(e)) { ShortcutKeyDisplayString = ClosedWindow.Ago(e.ClosedAt) };
            recent.DropDownItems.Add(item);
        }
        menu.Items.Add(recent);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("On", null, (_, _) =>
        {
            Settings.Current.Enabled = !Settings.Current.Enabled;
            Settings.Save(Settings.Current);
            _key.Bind(Settings.Current);
            Log.Write(Settings.Current.Enabled ? "turned on" : "turned off");
            RefreshTray();
        }) { Checked = s.Enabled });

        var keys = new ToolStripMenuItem("Key");
        foreach (var choice in KeyChoices)
            keys.DropDownItems.Add(new ToolStripMenuItem(choice, null, (_, _) =>
            {
                Settings.Current.Key = choice;
                Settings.Save(Settings.Current);
                _key.Bind(Settings.Current);
                Log.Write($"key: {choice}");
                RefreshTray();
            }) { Checked = s.Key.Equals(choice, StringComparison.OrdinalIgnoreCase), ForeColor = DarkRenderer.Text });
        if (keys.DropDown is ToolStripDropDownMenu kd) { kd.ShowImageMargin = false; kd.ShowCheckMargin = true; kd.Renderer = new DarkRenderer(); }
        menu.Items.Add(keys);
        menu.Items.Add(new ToolStripMenuItem("Start with Windows", null, (_, _) => { Startup.Set(!Startup.Enabled); RefreshTray(); })
        { Checked = Startup.Enabled });
        menu.Items.Add(new ToolStripMenuItem("Forget closed list", null, (_, _) => Forget()) { Enabled = n > 0 });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add($"About Reopen {AppIcon.Version}", null, (_, _) => Open(Program.Website));
        menu.Items.Add("Quit Reopen", null, (_, _) => ExitThread());
        return menu;
    }

    static void Open(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"open {url}: {ex.Message}"); }
    }

    protected override void ExitThreadCore()
    {
        _key.Dispose();
        _tracker.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _card.Dispose();
        _sink.DestroyHandle();
        Log.Write("Reopen quit");
        base.ExitThreadCore();
    }

    /// <summary>A hidden top-level window that hears the session ending (logoff, restart, shutdown).</summary>
    sealed class Sink : NativeWindow
    {
        readonly ReopenApp _app;
        public Sink(ReopenApp app)
        {
            _app = app;
            CreateHandle(new CreateParams { Caption = "Reopen", Style = WS_POPUP, ExStyle = WS_EX_TOOLWINDOW });
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_QUERYENDSESSION:
                    // Everything closing from here on is Windows shutting apps down, not you closing them.
                    if (!_app._tracker.SessionEnding) Log.Write("session is ending: not remembering closes now");
                    _app._tracker.SessionEnding = true;
                    m.Result = (IntPtr)1;
                    return;
                case WM_ENDSESSION:
                    if (m.WParam == IntPtr.Zero && _app._tracker.SessionEnding)
                    {
                        _app._tracker.SessionEnding = false;
                        Log.Write("session end was cancelled: remembering again");
                    }
                    break;
            }
            base.WndProc(ref m);
        }
    }
}

/// <summary>
/// Reopen's icon: a purple rounded tile with a white arrow curling back, drawn in code. The exe's .ico is
/// made from the same drawing (Reopen.exe --export-icon Reopen.ico) so the two can't drift apart.
/// </summary>
internal static class AppIcon
{
    public static string Version =>
        typeof(AppIcon).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "";

    public static Bitmap Draw(int size)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float k = size / 32f;
        using var tile = Style.Round(new RectangleF(1 * k, 1 * k, 30 * k, 30 * k), 8 * k);
        using var purple = new SolidBrush(Style.Accent);
        g.FillPath(purple, tile);
        Card.DrawBack(g, new PointF(16 * k, 16 * k), 1.2f * k, Color.FromArgb(0xF8, 0xF8, 0xF8));
        return bmp;
    }

    /// <summary>The tray icon at the size Windows wants for this screen's scaling.</summary>
    public static Icon Tray()
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using var bmp = Draw(size);
        var handle = bmp.GetHicon();
        using var temp = Icon.FromHandle(handle);
        var icon = (Icon)temp.Clone();
        DestroyIcon(handle);
        return icon;
    }

    /// <summary>Writes a multi-size .ico (PNG-compressed entries, Vista and later).</summary>
    public static void Export(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 128, 256 };
        var pngs = sizes.Select(s =>
        {
            using var bmp = Draw(s);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }).ToArray();
        using var f = File.Create(path);
        using var w = new BinaryWriter(f);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(pngs[i].Length); w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }
}
