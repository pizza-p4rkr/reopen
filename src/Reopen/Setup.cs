using static Reopen.Native;

namespace Reopen;

internal sealed record Monitor(string Device, RECT Bounds, RECT Work, int Dpi, bool Primary);

/// <summary>
/// One monitor setup: which screens exist, where they sit, how big they are and how they're scaled, and
/// whether this is a Remote Desktop session. Its <see cref="Key"/> is what layouts are filed under.
/// Device names (\\.\DISPLAY1…) are left out of the key on purpose: Windows renumbers them after RDP or a
/// replug, while position, size and scaling are what actually decide where windows can go.
/// </summary>
internal sealed class Setup
{
    public List<Monitor> Monitors { get; } = new();
    public bool Remote { get; init; }
    public string Key { get; private set; } = "";

    public static Setup Now()
    {
        var s = new Setup { Remote = GetSystemMetrics(SM_REMOTESESSION) != 0 };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr mon, IntPtr dc, ref RECT r, IntPtr l) =>
        {
            var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(mon, ref mi))
            {
                int dpi = GetDpiForMonitor(mon, 0, out uint dx, out _) == 0 && dx > 0 ? (int)dx : 96;
                s.Monitors.Add(new Monitor(mi.szDevice, mi.rcMonitor, mi.rcWork, dpi, (mi.dwFlags & MONITORINFOF_PRIMARY) != 0));
            }
            return true;
        }, IntPtr.Zero);
        s.Monitors.Sort((a, b) => a.Bounds.Left != b.Bounds.Left ? a.Bounds.Left.CompareTo(b.Bounds.Left) : a.Bounds.Top.CompareTo(b.Bounds.Top));
        s.Key = (s.Remote ? "rdp " : "") + string.Join(" | ", s.Monitors.Select(m =>
            $"{m.Bounds.Left},{m.Bounds.Top} {m.Bounds.Width}x{m.Bounds.Height} @{m.Dpi}{(m.Primary ? " main" : "")}"));
        return s;
    }

    /// <summary>"3 screens" / "Remote Desktop, 1 screen", for the card and tray.</summary>
    public string Label =>
        (Remote ? "Remote Desktop, " : "") + (Monitors.Count == 1 ? "1 screen" : $"{Monitors.Count} screens");

    public Monitor? Primary => Monitors.FirstOrDefault(m => m.Primary) ?? Monitors.FirstOrDefault();

    /// <summary>How much of <paramref name="r"/> (in pixels²) lies on any screen.</summary>
    public long VisibleArea(RECT r)
    {
        long sum = 0;
        foreach (var m in Monitors)
        {
            int w = Math.Min(r.Right, m.Bounds.Right) - Math.Max(r.Left, m.Bounds.Left);
            int h = Math.Min(r.Bottom, m.Bounds.Bottom) - Math.Max(r.Top, m.Bounds.Top);
            if (w > 0 && h > 0) sum += (long)w * h;
        }
        return sum;
    }

    /// <summary>The screen closest to <paramref name="r"/>'s middle.</summary>
    public Monitor Nearest(RECT r)
    {
        int cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
        return Monitors.MinBy(m =>
        {
            long dx = cx < m.Bounds.Left ? m.Bounds.Left - cx : cx > m.Bounds.Right ? cx - m.Bounds.Right : 0;
            long dy = cy < m.Bounds.Top ? m.Bounds.Top - cy : cy > m.Bounds.Bottom ? cy - m.Bounds.Bottom : 0;
            return dx * dx + dy * dy;
        }) ?? Monitors[0];
    }

    /// <summary>
    /// GetWindowPlacement's "workspace" coordinates are relative to the main screen's work area; this is the
    /// offset that turns them into screen coordinates (zero unless the taskbar sits at the top or left).
    /// </summary>
    public (int dx, int dy) WorkspaceOffset
    {
        get
        {
            var p = Primary;
            return p is null ? (0, 0) : (p.Work.Left - p.Bounds.Left, p.Work.Top - p.Bounds.Top);
        }
    }

    /// <summary>The title strip at the top of a window can be grabbed somewhere (≥ 48 px of it on a screen).</summary>
    public bool TitleBarReachable(RECT r)
    {
        var strip = new RECT(r.Left, r.Top, r.Right, r.Top + Math.Min(32, Math.Max(1, r.Height)));
        foreach (var m in Monitors)
        {
            int w = Math.Min(strip.Right, m.Work.Right) - Math.Max(strip.Left, m.Work.Left);
            int h = Math.Min(strip.Bottom, m.Work.Bottom) - Math.Max(strip.Top, m.Work.Top);
            if (w >= 48 && h > 0) return true;
        }
        return false;
    }
}
