using System.Drawing.Imaging;

namespace Chop;

/// <summary>
/// Waveform with zoom/pan, a selection and a caret.
/// Left drag = select, drag an edge = resize, drag from inside the selection = drag the cut out of the app.
/// </summary>
sealed class WaveView : Control
{
    public Clip Clip { get; private set; }
    public long SelA, SelB, Caret;
    public bool HasSel => SelB > SelA;
    public string Message = "drop audio here";
    public event Action SelectionChanged, DragOutRequested;
    public double MaxDrawMs; // diagnostics

    double viewStart, fpp = 1; // first visible frame, frames per pixel
    bool fitted = true;
    long playPos = -1;
    Bitmap cache; bool dirty = true;

    enum Mode { None, NewSel, ResizeA, ResizeB, MaybeDrag, Pan }
    Mode mode; Point downAt; long anchor; double panStart; bool moved;

    float S => DeviceDpi / 96f;
    int RulerH => (int)(20 * S);

    public WaveView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.StandardDoubleClick, true);
        Font = Th.Small;
    }

    public long PlayPos
    {
        get => playPos;
        set
        {
            if (playPos == value) return;
            // Repaint only the two thin strips the playhead leaves and enters.
            int pad = (int)(3 * S);
            foreach (long p in new[] { playPos, value })
                if (p >= 0 && Clip != null) Invalidate(new Rectangle((int)X(p) - pad, 0, pad * 2 + 1, Height));
            playPos = value;
        }
    }

    public void SetClip(Clip c)
    {
        Clip = c; SelA = SelB = Caret = 0; playPos = -1;
        FitAll();
    }

    public void FitAll()
    {
        if (Clip == null) return;
        viewStart = 0; fpp = MaxFpp; fitted = true;
        Redraw();
    }

    /// <summary>The clip's real length became known (decoding finished).</summary>
    public void ClipResized()
    {
        SelA = Math.Min(SelA, Clip.Frames); SelB = Math.Min(SelB, Clip.Frames); Caret = Math.Min(Caret, Clip.Frames);
        if (fitted) { viewStart = 0; fpp = MaxFpp; } else ClampView();
        Redraw();
    }

    public void SetSel(long a, long b)
    {
        if (Clip == null) return;
        SelA = Math.Clamp(Math.Min(a, b), 0, Clip.Frames);
        SelB = Math.Clamp(Math.Max(a, b), 0, Clip.Frames);
        Redraw();
        SelectionChanged?.Invoke();
    }

    public void Redraw() { dirty = true; Invalidate(); }

    double MaxFpp => Clip.Frames / (double)Math.Max(1, ClientSize.Width);
    double X(double frame) => (frame - viewStart) / fpp;
    long F(int x) => Math.Clamp((long)Math.Round(viewStart + x * fpp), 0, Clip.Frames);

    void ClampView()
    {
        fpp = Math.Clamp(fpp, Math.Min(0.02, MaxFpp), MaxFpp);
        fitted = fpp >= MaxFpp * 0.999;
        viewStart = Math.Clamp(viewStart, 0, Math.Max(0, Clip.Frames - ClientSize.Width * fpp));
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (Clip != null) { if (fitted) { viewStart = 0; fpp = MaxFpp; } else ClampView(); }
        dirty = true;
    }

    // ---------- input ----------

    Mode Hit(int x)
    {
        if (!HasSel) return Mode.NewSel;
        double a = X(SelA), b = X(SelB), tol = 6 * S;
        // Prefer the nearer edge so tiny selections stay resizable from both sides.
        if (Math.Abs(x - a) <= tol && Math.Abs(x - a) <= Math.Abs(x - b)) return Mode.ResizeA;
        if (Math.Abs(x - b) <= tol) return Mode.ResizeB;
        return x > a && x < b ? Mode.MaybeDrag : Mode.NewSel;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (Clip == null) return;
        downAt = e.Location; moved = false;
        if (e.Button == MouseButtons.Middle) { mode = Mode.Pan; panStart = viewStart; return; }
        if (e.Button == MouseButtons.Left && e.Clicks >= 2) { mode = Mode.None; SetSel(0, Clip.Frames); return; }
        if (e.Button == MouseButtons.Right) mode = Mode.NewSel;           // right drag always starts a new selection
        else if (e.Button == MouseButtons.Left) mode = Hit(e.X);
        else return;
        anchor = mode == Mode.ResizeA ? SelB : mode == Mode.ResizeB ? SelA : F(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Clip == null) return;
        if (mode == Mode.None)
        {
            var h = Hit(e.X);
            Cursor = h == Mode.ResizeA || h == Mode.ResizeB ? Cursors.SizeWE : h == Mode.MaybeDrag ? Cursors.Hand : Cursors.IBeam;
            return;
        }
        int dx = e.X - downAt.X;
        if (!moved && Math.Abs(dx) < 3 && Math.Abs(e.Y - downAt.Y) < 3) return;
        moved = true;
        switch (mode)
        {
            case Mode.Pan:
                viewStart = panStart - dx * fpp; ClampView(); Redraw();
                break;
            case Mode.MaybeDrag:
                mode = Mode.None; Capture = false;
                DragOutRequested?.Invoke();
                break;
            default:
                long f = F(Math.Clamp(e.X, 0, ClientSize.Width));
                SelA = Math.Min(anchor, f); SelB = Math.Max(anchor, f); Caret = SelA;
                Redraw();
                SelectionChanged?.Invoke();
                break;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (Clip == null || mode == Mode.None) return;
        var m = mode; mode = Mode.None;
        if (moved || m == Mode.Pan) return;
        // Plain click: move the caret; outside the selection it also clears it.
        Caret = F(e.X);
        if (m == Mode.NewSel && HasSel) { SelA = SelB = 0; SelectionChanged?.Invoke(); }
        Redraw();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Clip == null) return;
        int w = ClientSize.Width;
        if (ModifierKeys.HasFlag(Keys.Shift)) viewStart -= Math.Sign(e.Delta) * w * 0.15 * fpp;
        else
        {
            double f = viewStart + e.X * fpp;
            fpp *= e.Delta > 0 ? 0.75 : 1 / 0.75;
            ClampView();
            viewStart = f - e.X * fpp;
        }
        ClampView(); Redraw();
    }

    // ---------- painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int W = ClientSize.Width, H = ClientSize.Height;
        if (W <= 0 || H <= 0) return;
        if (Clip == null)
        {
            g.Clear(Th.Bg); Th.Setup(g);
            using var b = new SolidBrush(Th.Dim);
            g.DrawString(Message, Th.Font, b, new RectangleF(0, 0, W, H), Th.Center);
            return;
        }
        if (cache == null || cache.Width != W || cache.Height != H)
        {
            cache?.Dispose();
            cache = new Bitmap(W, H, PixelFormat.Format32bppRgb);
            dirty = true;
        }
        if (dirty)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            using var cg = Graphics.FromImage(cache); DrawStatic(cg, W, H); dirty = false;
            MaxDrawMs = Math.Max(MaxDrawMs, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }
        g.DrawImageUnscaled(cache, 0, 0);

        float cx = (float)X(Caret);
        if (cx >= 0 && cx <= W) { using var p = new Pen(Color.FromArgb(150, Th.Text)); g.DrawLine(p, cx, RulerH, cx, H); }
        if (playPos >= 0)
        {
            float px = (float)X(playPos);
            using var p = new Pen(Color.White, Math.Max(1, S));
            g.DrawLine(p, px, RulerH, px, H);
        }
    }

    void DrawStatic(Graphics g, int W, int H)
    {
        g.Clear(Th.Bg);
        int top = RulerH, mapH = Math.Max(2, (int)(3 * S));
        int bot = H - mapH - (int)(4 * S);
        float mid = (top + bot) / 2f, amp = (bot - top) / 2f * 0.94f;
        double sa = X(SelA), sb = X(SelB);

        if (HasSel)
        {
            using var sb2 = new SolidBrush(Color.FromArgb(30, Th.Accent));
            g.FillRectangle(sb2, (float)sa, top, (float)(sb - sa), H - top);
        }
        using (var p = new Pen(Color.FromArgb(34, 37, 44))) g.DrawLine(p, 0, mid, W, mid);

        // One vertical span per pixel column, joined to its neighbour so the line never breaks when zoomed in.
        using var dim = new SolidBrush(Th.Wave);
        using var acc = new SolidBrush(Th.Accent);
        float pmn = 0, pmx = 0;
        for (int x = 0; x < W; x++)
        {
            double f0 = viewStart + x * fpp;
            if (f0 >= Clip.Frames) break;
            Clip.MinMax(f0, f0 + fpp, out float mn, out float mx);
            float lo = mn, hi = mx;
            if (x > 0) { if (lo > pmx) lo = pmx; if (hi < pmn) hi = pmn; }
            pmn = mn; pmx = mx;
            float y0 = mid - hi * amp, y1 = mid - lo * amp;
            bool inSel = HasSel && x + 0.5 >= sa && x + 0.5 < sb;
            g.FillRectangle(inSel ? acc : dim, x, y0, 1, Math.Max(1, y1 - y0));
        }

        if (HasSel)
        {
            using var p = new Pen(Th.Accent, Math.Max(1, S));
            g.DrawLine(p, (float)sa, top, (float)sa, H);
            g.DrawLine(p, (float)sb, top, (float)sb, H);
        }

        DrawRuler(g, W, top);

        // Minimap: whole file, visible window and selection.
        float my = H - mapH;
        using (var b = new SolidBrush(Th.Ctl)) g.FillRectangle(b, 0, my, W, mapH);
        double k = W / (double)Clip.Frames;
        using (var b = new SolidBrush(Th.Dim)) g.FillRectangle(b, (float)(viewStart * k), my, (float)Math.Max(2, W * fpp * k), mapH);
        if (HasSel) g.FillRectangle(acc, (float)(SelA * k), my, (float)Math.Max(1, (SelB - SelA) * k), mapH);
    }

    static readonly double[] Steps = { 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 };

    void DrawRuler(Graphics g, int W, int h)
    {
        Th.Setup(g);
        using var bg = new SolidBrush(Th.Panel);
        g.FillRectangle(bg, 0, 0, W, h);
        double pxPerSec = Clip.Rate / fpp, step = Steps[^1];
        foreach (double s in Steps) if (s * pxPerSec >= 80 * S) { step = s; break; }
        int dec = step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;
        using var pen = new Pen(Th.Dim);
        using var txt = new SolidBrush(Th.Dim);
        double t0 = Math.Floor(viewStart / Clip.Rate / step) * step;
        for (double t = t0; ; t += step)
        {
            float x = (float)X(t * Clip.Rate);
            if (x > W) break;
            if (x < -80 * S) continue;
            g.DrawLine(pen, x, h - 5 * S, x, h);
            g.DrawString(Th.Time(t, dec), Font, txt, x + 3 * S, 2 * S);
        }
    }
}
