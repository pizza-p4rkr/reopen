using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// A borderless, never-focused, topmost window painted with per-pixel alpha (UpdateLayeredWindow).
/// Fully transparent pixels let the mouse and drags through; everything else catches them, unless
/// the window is click-through altogether.
/// </summary>
internal class LayeredWindow : NativeWindow, IDisposable
{
    IntPtr _dib, _bits, _memDc;
    int _dibW, _dibH;

    public int X { get; private set; }
    public int Y { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public LayeredWindow(string title, bool clickThrough)
    {
        CreateHandle(new CreateParams
        {
            Caption = title,
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE
                      | (clickThrough ? WS_EX_TRANSPARENT : 0),
        });
    }

    public bool Visible => IsWindowVisible(Handle);

    /// <summary>Draw a frame of the given physical-pixel size and put it at (x, y).</summary>
    public void Paint(int x, int y, int w, int h, Action<Graphics> draw, double opacity = 1)
    {
        w = Math.Max(1, w); h = Math.Max(1, h);
        if (_dib == IntPtr.Zero || w != _dibW || h != _dibH) MakeDib(w, h);
        using (var bmp = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _bits))
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.CompositingQuality = CompositingQuality.HighQuality;
            draw(g);
        }
        var screen = GetDC(IntPtr.Zero);
        try
        {
            var dst = new POINT(x, y);
            var size = new SIZE(w, h);
            var src = new POINT(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = (byte)Math.Clamp((int)(opacity * 255), 0, 255), AlphaFormat = 1 /* AC_SRC_ALPHA */ };
            UpdateLayeredWindow(Handle, screen, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
        X = x; Y = y; Width = w; Height = h;
    }

    void MakeDib(int w, int h)
    {
        FreeDib();
        var screen = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(screen);
        ReleaseDC(IntPtr.Zero, screen);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = System.Runtime.InteropServices.Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32,
        };
        _dib = CreateDIBSection(_memDc, ref bmi, 0, out _bits, IntPtr.Zero, 0);
        SelectObject(_memDc, _dib);
        _dibW = w; _dibH = h;
    }

    void FreeDib()
    {
        if (_memDc != IntPtr.Zero) { DeleteDC(_memDc); _memDc = IntPtr.Zero; }
        if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; }
    }

    /// <summary>Show on top of everything (including the taskbar) without taking focus.</summary>
    public void Show() => SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

    public void Hide() => ShowWindow(Handle, SW_HIDE);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_MOUSEACTIVATE) { m.Result = (IntPtr)MA_NOACTIVATE; return; }
        base.WndProc(ref m);
    }

    public virtual void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
        FreeDib();
    }
}

/// <summary>House-style colours and a few drawing helpers.</summary>
internal static class Style
{
    public static readonly Color Bg = Color.FromArgb(0x0D, 0x0D, 0x0D);
    public static readonly Color Surface = Color.FromArgb(0x17, 0x17, 0x17);
    public static readonly Color Surface2 = Color.FromArgb(0x1F, 0x1F, 0x1F);
    public static readonly Color Border = Color.FromArgb(0x29, 0x29, 0x29);
    public static readonly Color BorderStrong = Color.FromArgb(0x38, 0x38, 0x38);
    public static readonly Color Text = Color.FromArgb(0xEE, 0xEE, 0xEE);
    public static readonly Color Muted = Color.FromArgb(0x98, 0x98, 0x98);
    public static readonly Color Accent = Color.FromArgb(0x87, 0x55, 0xE6);
    public static readonly Color AccentHover = Color.FromArgb(0x76, 0x40, 0xD2);
    public static readonly Color AccentInk = Color.FromArgb(0xF8, 0xF8, 0xF8);
    public static readonly Color Online = Color.FromArgb(0x25, 0xA3, 0x51);
    public static readonly Color Danger = Color.FromArgb(0xDB, 0x42, 0x41);

    public static readonly string FontName =
        FontFamily.Families.Any(f => f.Name == "Geist") ? "Geist" : "Segoe UI";

    public static Color A(Color c, double alpha) => Color.FromArgb(Math.Clamp((int)(alpha * 255), 0, 255), c);

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static double EaseOutCubic(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
    public static double EaseInOutCubic(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }
    public static double EaseOutBack(double t, double s = 1.7)
    {
        t = Math.Clamp(t, 0, 1) - 1;
        return t * t * ((s + 1) * t + s) + 1;
    }
    public static double EaseInBack(double t, double s = 1.4)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * ((s + 1) * t - s);
    }
    public static double Lerp(double a, double b, double t) => a + (b - a) * t;
    public static double Seg(double t, double from, double to) => Math.Clamp((t - from) / (to - from), 0, 1);
}
