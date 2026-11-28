using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Chop;

static class Th
{
    public static readonly Color Bg = Color.FromArgb(14, 15, 18);
    public static readonly Color Panel = Color.FromArgb(21, 23, 27);
    public static readonly Color Ctl = Color.FromArgb(34, 37, 44);
    public static readonly Color CtlHot = Color.FromArgb(44, 48, 57);
    public static readonly Color Text = Color.FromArgb(205, 209, 217);
    public static readonly Color Dim = Color.FromArgb(110, 117, 130);
    public static readonly Color Wave = Color.FromArgb(86, 94, 110);
    public static readonly Color Accent = Color.FromArgb(255, 92, 147);
    public static readonly Font Font = new("Segoe UI", 9f);
    public static readonly Font Small = new("Segoe UI", 8f);

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Setup(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    }

    public static readonly StringFormat Center = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

    public static string Time(double sec, int dec = 3)
    {
        if (sec < 0) sec = 0;
        int m = (int)(sec / 60);
        double s = sec - m * 60;
        string f = dec == 0 ? "00" : "00." + new string('0', dec);
        // Avoid "0:60.000" from rounding.
        if (Math.Round(s, dec) >= 60) { m++; s = 0; }
        return m + ":" + s.ToString(f);
    }
}

enum Glyph { None, Play }

/// <summary>Flat button / toggle. Never takes focus so Space stays a global hotkey.</summary>
sealed class Chip : Control
{
    public bool Toggle; public Glyph Glyph;
    bool chk, hot, down, dragged; Point downAt;
    public event Action Clicked, Dragged;

    public bool Checked { get => chk; set { if (chk != value) { chk = value; Invalidate(); } } }

    public Chip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        Font = Th.Font;
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        down = true; dragged = false; downAt = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!down || dragged || Dragged == null) return;
        var ds = SystemInformation.DragSize;
        if (Math.Abs(e.X - downAt.X) < ds.Width / 2 && Math.Abs(e.Y - downAt.Y) < ds.Height / 2) return;
        dragged = true; down = false; Capture = false;
        Dragged();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (!down) return;
        down = false;
        if (dragged || !ClientRectangle.Contains(e.Location)) return;
        if (Toggle) Checked = !Checked;
        Clicked?.Invoke();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Th.Setup(g);
        g.Clear(Th.Panel);
        var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        bool on = Toggle && chk;
        using (var p = Th.Round(r, 5 * DeviceDpi / 96f))
        using (var b = new SolidBrush(on ? Th.Accent : hot ? Th.CtlHot : Th.Ctl))
            g.FillPath(b, p);
        using var fg = new SolidBrush(on ? Th.Bg : Th.Text);
        if (Glyph == Glyph.Play)
        {
            float s = Height * 0.19f, cx = Width / 2f, cy = Height / 2f;
            if (chk) g.FillRectangle(fg, cx - s, cy - s, s * 2, s * 2);
            else g.FillPolygon(fg, new[] { new PointF(cx - s * 0.8f, cy - s * 1.1f), new PointF(cx + s * 1.2f, cy), new PointF(cx - s * 0.8f, cy + s * 1.1f) });
        }
        else g.DrawString(Text, Font, fg, r, Th.Center);
    }
}

/// <summary>Compact value bar: drag to change, wheel for fine steps, double/right click to reset.</summary>
sealed class Slider : Control
{
    public double Min = 0, Max = 1, Default = 0, Step = 0.01, Snap = 0;
    public Func<double, string> Fmt = v => v.ToString("0.00");
    double? cur; bool drag, hot; // unset until first change, so the control starts at Default
    double val => cur ?? Default;
    public event Action Changed;

    public double Value
    {
        get => val;
        set
        {
            double v = Math.Clamp(Math.Round(value / Step) * Step, Min, Max);
            if (v == val) return;
            cur = v; Invalidate(); Changed?.Invoke();
        }
    }

    /// <summary>Set the value without raising Changed (used when syncing the UI to the model).</summary>
    public void Set(double v) { cur = Math.Clamp(Math.Round(v / Step) * Step, Min, Max); Invalidate(); }

    public Slider()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.StandardDoubleClick, true);
        Font = Th.Font;
    }

    void SetFromX(int x)
    {
        double v = Min + (Max - Min) * Math.Clamp(x / (double)Math.Max(1, Width - 1), 0, 1);
        if (Snap > 0 && Math.Abs(v - Default) < Snap) v = Default;
        Value = v;
    }

    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right) { Value = Default; return; }
        if (e.Button != MouseButtons.Left) return;
        if (e.Clicks >= 2) { drag = false; Value = Default; return; }
        drag = true; SetFromX(e.X);
    }
    protected override void OnMouseMove(MouseEventArgs e) { if (drag) SetFromX(e.X); }
    protected override void OnMouseUp(MouseEventArgs e) { drag = false; }
    protected override void OnMouseWheel(MouseEventArgs e) { Value = val + Math.Sign(e.Delta) * Step; }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; Th.Setup(g);
        g.Clear(Th.Panel);
        var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        float rad = 5 * DeviceDpi / 96f;
        using var p = Th.Round(r, rad);
        using (var b = new SolidBrush(hot ? Th.CtlHot : Th.Ctl)) g.FillPath(b, p);
        // Fill grows from the default value so "no change" reads as an empty bar.
        double t0 = (Default - Min) / (Max - Min), t1 = (val - Min) / (Max - Min);
        float x0 = (float)(Math.Min(t0, t1) * r.Width), x1 = (float)(Math.Max(t0, t1) * r.Width);
        var clip = g.Clip;
        g.SetClip(p, CombineMode.Intersect);
        using (var b = new SolidBrush(Color.FromArgb(val == Default ? 0 : 150, Th.Accent)))
            g.FillRectangle(b, x0, 0, Math.Max(0, x1 - x0), Height);
        using (var b = new SolidBrush(val == Default ? Th.Dim : Th.Accent))
            g.FillRectangle(b, (float)(t1 * (r.Width - 2)), 0, 2, Height);
        g.Clip = clip;
        using var fg = new SolidBrush(Th.Text);
        g.DrawString(Fmt(val), Font, fg, r, Th.Center);
    }
}
