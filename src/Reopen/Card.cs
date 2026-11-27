using System.Diagnostics;
using System.Drawing.Drawing2D;
using static Reopen.Native;

namespace Reopen;

/// <summary>
/// The little house-style card in the bottom corner: "Reopened Notepad · report.txt". It never takes focus,
/// waits while the mouse is on it, and slides away after a few seconds. Clicking it dismisses it.
/// (Copied from Homing; the Undo button is kept but Reopen doesn't use it.)
/// </summary>
internal sealed class Card : LayeredWindow
{
    const float W = 360, H = 64, Margin = 14;   // DIPs; margin leaves room for the shadow

    readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    readonly Stopwatch _shown = new();
    string _title = "", _sub = "";
    Action? _undo;
    bool _quiet;
    RECT _work;
    float _k = 1;
    double _lifeMs, _usedMs;
    DateTime _lastTick;
    bool _hover, _hoverUndo, _pressUndo, _closing, _tracking;
    double _closeAt;

    public Card() : base("Reopen card", clickThrough: false)
    {
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>Show a message. <paramref name="undo"/> adds an Undo button; <paramref name="quiet"/> uses a grey badge.</summary>
    public void Show(string title, string sub, Action? undo = null, bool quiet = false, RECT? near = null, double seconds = 0)
    {
        bool wasUp = Visible && !_closing;
        _title = title; _sub = sub; _undo = undo; _quiet = quiet;
        GetCursorPos(out var pt);
        var mon = MonitorFromPoint(pt, 2);
        if (near is { } r && r.Width > 0) mon = MonitorFromRect(ref r, 2);
        var mi = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
        GetMonitorInfo(mon, ref mi);
        _work = mi.rcWork;
        _k = GetDpiForMonitor(mon, 0, out uint dx, out _) == 0 && dx > 0 ? dx / 96f : 1f;
        _lifeMs = (seconds > 0 ? seconds : undo is null ? 3.5 : 7) * 1000; _usedMs = 0;
        _closing = false; _pressUndo = false;
        if (!wasUp) _shown.Restart();
        _lastTick = DateTime.Now;
        Redraw();
        Show();
        _timer.Start();
    }

    public void Close()
    {
        if (!Visible || _closing) return;
        _closing = true;
        _closeAt = _shown.Elapsed.TotalMilliseconds;
    }

    int PxW => (int)((W + Margin * 2) * _k);
    int PxH => (int)((H + Margin * 2) * _k);

    (int x, int y) Place()
    {
        int inset = (int)(20 * _k), m = (int)(Margin * _k);
        return (_work.Right - inset - PxW + m, _work.Bottom - inset - PxH + m);
    }

    RectangleF CardRect => new(Margin * _k, Margin * _k, W * _k, H * _k);
    RectangleF UndoRect
    {
        get
        {
            var c = CardRect;
            float bw = 74 * _k, bh = 34 * _k;
            return new RectangleF(c.Right - 15 * _k - bw, c.Top + (c.Height - bh) / 2, bw, bh);
        }
    }

    void Tick()
    {
        double dt = (DateTime.Now - _lastTick).TotalMilliseconds;
        _lastTick = DateTime.Now;
        // Paused while the mouse is really on the card. Asked fresh each frame rather than trusting
        // WM_MOUSELEAVE, which doesn't always arrive (remote sessions, Windows Sandbox); and never paused
        // for more than half a minute in all.
        var (x, y) = Place();
        var c = CardRect;
        bool over = GetCursorPos(out var pt) && pt.X >= x + c.Left && pt.X < x + c.Right && pt.Y >= y + c.Top && pt.Y < y + c.Bottom;
        if (!over && _hover) { _hover = _hoverUndo = false; _tracking = false; }
        if (!over || _shown.Elapsed.TotalMilliseconds > _lifeMs + 30_000) _usedMs += dt;
        if (!_closing && _usedMs >= _lifeMs) Close();
        if (_closing && _shown.Elapsed.TotalMilliseconds - _closeAt > 220)
        {
            _timer.Stop();
            Hide();
            _closing = false;
            return;
        }
        Redraw();
    }

    void Redraw()
    {
        double t = _shown.Elapsed.TotalMilliseconds;
        double rise = Style.EaseOutCubic(Style.Seg(t, 0, 380));
        double fade = _closing ? 1 - Style.Seg(t - _closeAt, 0, 220) : 1;
        var (x, y) = Place();
        int dy = (int)((1 - rise) * 8 * _k) + (int)((1 - fade) * 4 * _k);
        Paint(x, y + dy, PxW, PxH, Draw, Math.Min(rise * 1.4, 1) * fade);
    }

    void Draw(Graphics g)
    {
        float k = _k;
        var card = CardRect;

        for (int i = 1; i <= 6; i++)
        {
            using var sp = Style.Round(RectangleF.Inflate(card, i * 1.6f * k, i * 1.6f * k), (16 + i * 1.6f) * k);
            using var sb = new SolidBrush(Color.FromArgb(10, 0, 0, 0));
            g.FillPath(sb, sp);
        }
        using (var body = Style.Round(card, 16 * k))
        {
            using var fill = new SolidBrush(Style.Surface);
            g.FillPath(fill, body);
            using var border = new Pen(Style.Border, Math.Max(1, k));
            g.DrawPath(border, body);
        }

        // Badge: an arrow curling back.
        var badge = new RectangleF(card.Left + 14 * k, card.Top + (card.Height - 36 * k) / 2, 36 * k, 36 * k);
        using (var bb = new SolidBrush(_quiet ? Style.Surface2 : Style.A(Style.Accent, 0.16)))
            g.FillEllipse(bb, badge);
        var mid = new PointF(badge.X + badge.Width / 2, badge.Y + badge.Height / 2);
        DrawBack(g, mid, k, _quiet ? Style.Muted : Style.Accent);

        bool undo = _undo is not null;
        float textLeft = badge.Right + 12 * k;
        float textRight = undo ? UndoRect.Left - 12 * k : card.Right - 16 * k;
        using var fmt = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };
        using (var titleFont = new Font(Style.FontName, 14.5f * k, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var tb = new SolidBrush(Style.Text))
            g.DrawString(_title, titleFont, tb, new RectangleF(textLeft, card.Top + 11 * k, textRight - textLeft, 22 * k), fmt);
        using (var subFont = new Font(Style.FontName, 12.5f * k, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var sb = new SolidBrush(Style.Muted))
            g.DrawString(_sub, subFont, sb, new RectangleF(textLeft, card.Top + 32 * k, textRight - textLeft, 20 * k), fmt);

        if (undo)
        {
            var r = UndoRect;
            if (_pressUndo) r.Offset(0, 1 * k);
            using var path = Style.Round(r, 10 * k);
            using var fill = new SolidBrush(_hoverUndo ? Style.AccentHover : Style.Accent);
            g.FillPath(fill, path);
            using var font = new Font(Style.FontName, 13.5f * k, FontStyle.Bold, GraphicsUnit.Pixel);
            using var ink = new SolidBrush(Style.AccentInk);
            using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("Undo", font, ink, r, center);

            if (!_closing)
            {
                double left = 1 - Math.Clamp(_usedMs / _lifeMs, 0, 1);
                float x0 = card.Left + 16 * k, x1 = card.Right - 16 * k;
                using var pen = new Pen(Style.A(Style.Accent, 0.6), 2 * k) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (left > 0.01) g.DrawLine(pen, x0, card.Bottom - 2.5f * k, x0 + (float)((x1 - x0) * left), card.Bottom - 2.5f * k);
            }
        }
    }

    /// <summary>An arrow curling back round (↺: open at the top, head on the right pointing back up-left).</summary>
    public static void DrawBack(Graphics g, PointF c, float k, Color color)
    {
        float r = 7f * k;
        c = new PointF(c.X, c.Y + 0.8f * k);
        using var pen = new Pen(color, 2.3f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        // From the upper left, anticlockwise down and round to the upper right.
        g.DrawArc(pen, c.X - r, c.Y - r, r * 2, r * 2, -125, -290);
        double a = -55 * Math.PI / 180;                                   // where the arc ends
        var tip = new PointF(c.X + r * (float)Math.Cos(a), c.Y + r * (float)Math.Sin(a));
        float dx = (float)Math.Sin(a), dy = (float)-Math.Cos(a);         // anticlockwise travel there
        float px = -dy, py = dx;
        float back = 4.2f * k, wide = 3.6f * k;
        g.DrawLines(pen, new[]
        {
            new PointF(tip.X - dx * back + px * wide, tip.Y - dy * back + py * wide),
            new PointF(tip.X + dx * 0.8f * k, tip.Y + dy * 0.8f * k),
            new PointF(tip.X - dx * back - px * wide, tip.Y - dy * back - py * wide),
        });
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_MOUSEMOVE:
            {
                var p = Local(m.LParam);
                if (!_tracking)
                {
                    var tme = new TRACKMOUSEEVENT { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = Handle };
                    _tracking = TrackMouseEvent(ref tme);
                }
                bool onCard = CardRect.Contains(p), onUndo = _undo is not null && UndoRect.Contains(p);
                if (onCard != _hover || onUndo != _hoverUndo) { _hover = onCard; _hoverUndo = onUndo; Redraw(); }
                break;
            }
            case WM_MOUSELEAVE:
                _tracking = false;
                _hover = _hoverUndo = _pressUndo = false;
                Redraw();
                break;
            case WM_SETCURSOR:
                SetCursor(LoadCursor(IntPtr.Zero, _hoverUndo ? IDC_HAND : IDC_ARROW));
                m.Result = (IntPtr)1;
                return;
            case WM_LBUTTONDOWN:
                _pressUndo = _undo is not null && UndoRect.Contains(Local(m.LParam));
                Redraw();
                break;
            case WM_LBUTTONUP:
            {
                var p = Local(m.LParam);
                bool undo = _pressUndo && UndoRect.Contains(p);
                _pressUndo = false;
                if (undo && _undo is { } act && !_closing) { _undo = null; act(); }
                else if (CardRect.Contains(p)) Close();
                break;
            }
        }
        base.WndProc(ref m);
    }

    static PointF Local(IntPtr l) => new((short)((long)l & 0xFFFF), (short)(((long)l >> 16) & 0xFFFF));

    public override void Dispose()
    {
        _timer.Dispose();
        base.Dispose();
    }
}
