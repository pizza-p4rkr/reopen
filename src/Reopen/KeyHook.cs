using System.Runtime.InteropServices;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// The key, watched with a low-level keyboard hook on its own thread (Windows drops hooks that answer
/// slowly, so nothing here waits on the UI). When an app that uses the same key itself is in front
/// (a browser's "reopen tab", a terminal's "new tab"), the key goes to that app untouched.
/// </summary>
internal sealed class KeyHook : IDisposable
{
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8;
    const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C;

    readonly Action _pressed;
    readonly Thread _thread;
    readonly LowLevelKeyboardProc _proc;
    uint _threadId;
    IntPtr _hook;

    // Read by the hook thread; replaced whole from the UI thread.
    volatile Binding? _binding;
    bool _swallowUp;          // the key went down to us: keep its key-up (and repeats) from the app too
    readonly Dictionary<uint, (string name, long at)> _names = new();

    sealed record Binding(uint Mods, uint Vk, bool PassThrough, HashSet<string> Apps);

    // ---- "it's only in front because of a close" ----------------------------------------------------
    // Closing a window puts the next one in front, often a browser; so does Reopen bringing one back. A
    // Ctrl+Shift+T pressed then means "Reopen, again", not "browser, reopen a tab". These track that, on the
    // hook thread: when Reopen last saw a close or brought something back, which window came to the front
    // and when, its title then, and when a key other than the chord was last typed.
    static long _chainAt;
    static volatile bool _chainReopened;
    readonly WinEventProc _fgProc;
    IntPtr _fgHook, _fg;
    long _fgAt, _typedAt;
    string _fgTitle = "";

    /// <summary>A window just closed, or Reopen just brought one back: what comes to the front now is "because of us".</summary>
    public static void NoteChain(bool reopened)
    {
        _chainReopened = reopened;
        Interlocked.Exchange(ref _chainAt, Environment.TickCount64);
    }

    void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero) return;
        _fg = hwnd;
        _fgAt = Environment.TickCount64;
        _fgTitle = WindowText(hwnd);
    }

    /// <summary>The window in front got there through a close or a reopen, and hasn't been used since.</summary>
    bool InFrontBecauseOfUs()
    {
        long chain = Interlocked.Read(ref _chainAt), now = Environment.TickCount64;
        IntPtr fg = GetForegroundWindow();
        return chain > 0 && fg == _fg
            && _fgAt >= chain - 1000 && _fgAt - chain <= 2500    // came to the front right around then
            && now - _fgAt <= 120_000                              // not long ago
            && _typedAt < _fgAt                                    // nothing typed in it since
            // no tab closed or page changed since (a window Reopen just brought back is still loading, so
            // its title changing doesn't count)
            && (_chainReopened || WindowText(fg) == _fgTitle);
    }

    public string Text { get; private set; } = "Off";
    public bool On => _binding is not null;

    public KeyHook(Action pressed)
    {
        _pressed = pressed;
        _proc = Hook;
        _fgProc = OnForeground;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
            if (_hook == IntPtr.Zero) Log.Write($"keyboard hook failed (error {Marshal.GetLastWin32Error()})");
            _fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _fgProc, 0, 0, WINEVENT_OUTOFCONTEXT);
            ready.Set();
            while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref m); DispatchMessage(ref m); }
            if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            if (_fgHook != IntPtr.Zero) UnhookWinEvent(_fgHook);
        }) { IsBackground = true, Name = "Reopen key" };
        _thread.Start();
        ready.Wait(3000);
    }

    /// <summary>Use these settings' key. False (and the reason logged) when it can't be understood.</summary>
    public bool Bind(Settings s)
    {
        Text = s.Key;
        if (!s.Enabled || s.Key.Equals("Off", StringComparison.OrdinalIgnoreCase)) { _binding = null; return true; }
        if (!TryParse(s.Key, out uint mods, out uint vk))
        {
            Log.Write($"\"{s.Key}\" isn't a key Reopen understands");
            _binding = null;
            return false;
        }
        // Only Ctrl+Shift+T is shared with browsers and the like; any other key works everywhere.
        bool pass = mods == (MOD_CONTROL | MOD_SHIFT) && vk == 'T';
        _binding = new Binding(mods, vk, pass, s.PassThroughSet());
        return true;
    }

    IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            var b = _binding;
            if (code >= 0 && b is not null)
            {
                var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                int msg = (int)wParam;
                if (msg is WM_KEYDOWN or WM_SYSKEYDOWN && k.vkCode != b.Vk && !IsModifier(k.vkCode))
                    _typedAt = Environment.TickCount64;
                // Keys typed by a program (Reopen pressing a browser's own Ctrl+Shift+T) are never ours.
                if (k.vkCode == b.Vk && (k.flags & 0x10 /* LLKHF_INJECTED */) == 0)
                {
                    bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
                    if (!down)
                    {
                        if (_swallowUp) { _swallowUp = false; return (IntPtr)1; }
                    }
                    else if (_swallowUp) return (IntPtr)1;       // held: auto-repeat
                    else if (ModsNow() == b.Mods && !(b.PassThrough && ForegroundUsesIt(b.Apps) && !InFrontBecauseOfUs()))
                    {
                        _swallowUp = true;
                        ThreadPool.QueueUserWorkItem(_ => _pressed());
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    static bool IsModifier(uint vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or (>= 0xA0 and <= 0xA5);

    static uint ModsNow()
    {
        static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        uint m = 0;
        if (Down(VK_CONTROL)) m |= MOD_CONTROL;
        if (Down(VK_SHIFT)) m |= MOD_SHIFT;
        if (Down(VK_MENU)) m |= MOD_ALT;
        if (Down(VK_LWIN) || Down(VK_RWIN)) m |= MOD_WIN;
        return m;
    }

    /// <summary>The app in front uses this key itself (it's on the pass-through list).</summary>
    bool ForegroundUsesIt(HashSet<string> apps)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        GetWindowThreadProcessId(fg, out uint pid);
        long now = Environment.TickCount64;
        if (!_names.TryGetValue(pid, out var n) || now - n.at > 60_000)
        {
            string path = ProcessPath(pid);
            n = (Path.GetFileNameWithoutExtension(path), now);
            if (_names.Count > 200) _names.Clear();
            _names[pid] = n;
        }
        return n.name.Length > 0 && apps.Contains(n.name);
    }

    public static bool TryParse(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= MOD_CONTROL; continue;
                case "alt": mods |= MOD_ALT; continue;
                case "shift": mods |= MOD_SHIFT; continue;
                case "win" or "windows": mods |= MOD_WIN; continue;
            }
            if (vk != 0) return false;
            string t = raw.ToLowerInvariant();
            vk = t.Length == 1 && char.IsLetterOrDigit(t[0]) ? char.ToUpperInvariant(t[0])
                : t.Length >= 2 && t[0] == 'f' && int.TryParse(t[1..], out int f) && f is >= 1 and <= 24 ? (uint)(0x6F + f)
                : t switch { "home" => 0x24u, "end" => 0x23u, "insert" => 0x2Du, "backspace" => 0x08u, "pause" => 0x13u, _ => 0u };
            if (vk == 0) return false;
        }
        return vk != 0 && mods != 0;
    }

    public void Dispose()
    {
        _binding = null;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
    }
}
