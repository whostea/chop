using System.Drawing.Imaging;

namespace Chop;

/// <summary>
/// The arrange view: ruler on top, track panels on the left, lanes with items on the right.
/// Everything is custom painted into a cached bitmap; the playhead is drawn on top of it.
/// </summary>
sealed class Arrange : Control
{
    public Project P = new();
    public double PxPerSec = 60, ScrollX;
    /// <summary>Raised after a change. true = structure changed (the mixer must rebuild), false = gains only.</summary>
    public event Action<bool> Edited;
    public event Action SelChanged, TimeSelChanged, DragOutRequested;
    public event Action<double> CursorSet;
    public double MaxDrawMs;

    int trackH, scrollY; double playPos = -1;
    Bitmap cache; bool dirty = true;

    enum Mode { None, TimeSel, TimeA, TimeB, MaybeDragOut, Move, TrimL, TrimR, FadeIn, FadeOut, Vol, Pan }
    Mode mode; Point downAt; bool moved, pushed, lanesClick;
    double anchor, panX, grabOff, oPos, oLen, oSrc; int panY, grabTrack, volTrack;
    Item grab;
    readonly List<(Item it, double pos, int track)> origs = new();

    float S => DeviceDpi / 96f;
    int RulerH => (int)(22 * S);
    int TcpW => (int)(176 * S);
    int TrackH { get => trackH > 0 ? trackH : trackH = (int)(96 * S); set => trackH = value; }

    public Arrange()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        SetStyle(ControlStyles.StandardDoubleClick, true);
        Font = Th.Small;
    }

    // ---------- geometry ----------

    double X(double t) => TcpW + (t - ScrollX) * PxPerSec;
    double T(int x) => ScrollX + (x - TcpW) / PxPerSec;
    int LaneTop(int i) => RulerH + i * TrackH - scrollY;
    int TrackAt(int y) => (int)Math.Floor((y - RulerH + scrollY) / (double)TrackH);

    Rectangle VolRect(int i) => new(( int)(8 * S), LaneTop(i) + TrackH - (int)(28 * S), TcpW - (int)(16 * S), (int)(18 * S));
    Rectangle BtnRect(int i, int n) // n: 0 = M, 1 = S, 2 = remove (from the right)
    {
        int w = (int)(20 * S), gap = (int)(4 * S);
        return new Rectangle(TcpW - (int)(8 * S) - w - (2 - n) * (w + gap), LaneTop(i) + (int)(8 * S), w, (int)(18 * S));
    }

    public void Redraw() { dirty = true; Invalidate(); }

    public double PlayPos
    {
        get => playPos;
        set
        {
            if (playPos == value) return;
            int pad = (int)(3 * S);
            foreach (double p in new[] { playPos, value })
                if (p >= 0) Invalidate(new Rectangle((int)Math.Clamp(X(p), -10, 1e6) - pad, 0, pad * 2 + 1, Height));
            playPos = value;
        }
    }

    public void FitAll()
    {
        double end = Math.Max(P.End, 1);
        PxPerSec = Math.Max(0.2, (ClientSize.Width - TcpW - 24 * S) / end);
        ScrollX = 0;
        Redraw();
    }

    void ClampView()
    {
        PxPerSec = Math.Clamp(PxPerSec, 0.2, 30000);
        ScrollX = Math.Max(0, ScrollX);
        int total = P.Tracks.Count * TrackH + TrackH / 2;
        scrollY = Math.Clamp(scrollY, 0, Math.Max(0, total - (ClientSize.Height - RulerH)));
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); ClampView(); dirty = true; }

    // ---------- editing API ----------

    /// <summary>Items that property changes apply to: the selection, or everything when nothing is selected.</summary>
    public List<Item> Targets
    {
        get
        {
            var sel = P.Items.Where(i => i.Selected).ToList();
            return sel.Count > 0 ? sel : P.Items.ToList();
        }
    }

    public void DropTarget(Point pt, out int track, out double time)
    {
        track = Math.Max(0, TrackAt(pt.Y));
        time = Math.Max(0, Snap(T(Math.Max(pt.X, TcpW))));
        if (!P.Items.Any()) time = 0;
    }

    public Item AddClip(Clip c, int track, double pos)
    {
        P.Push();
        bool first = !P.Items.Any();
        if (first) P.Rate = c.Rate;
        while (P.Tracks.Count <= track) { P.Tracks.Add(new Track { Name = "Track " + (P.Tracks.Count + 1) }); track = P.Tracks.Count - 1; }
        var tr = P.Tracks[track];
        if (tr.Items.Count == 0) tr.Name = Path.GetFileNameWithoutExtension(c.Path);
        foreach (var i in P.Items) i.Selected = false;
        var it = new Item { Clip = c, Pos = pos, Len = c.Frames / (double)c.Rate, Selected = true };
        tr.Items.Add(it);
        if (first) FitAll();
        Changed(true); SelChanged?.Invoke();
        return it;
    }

    public void AddTrack()
    {
        P.Push();
        P.Tracks.Add(new Track { Name = "Track " + (P.Tracks.Count + 1) });
        Changed(true);
    }

    /// <summary>Split at the edit cursor: selected items, or every item under the cursor when none is selected.</summary>
    public void Split()
    {
        double t = P.Cursor;
        bool anySel = P.Items.Any(i => i.Selected && t > i.Pos + 1e-6 && t < i.End - 1e-6);
        bool done = false;
        foreach (var tr in P.Tracks)
            foreach (var a in tr.Items.ToList())
            {
                if (t <= a.Pos + 1e-6 || t >= a.End - 1e-6 || (anySel && !a.Selected)) continue;
                if (!done) { P.Push(); done = true; }
                var b = a.Clone();
                b.Pos = t; b.Len = a.End - t; b.SrcStart = a.SrcStart + (t - a.Pos) * a.Rate * a.Clip.Rate;
                b.FadeIn = Math.Min(0.005, b.Len / 2); b.FadeOut = Math.Min(a.FadeOut, b.Len / 2);
                a.Len = t - a.Pos; a.FadeOut = Math.Min(0.005, a.Len / 2); a.FadeIn = Math.Min(a.FadeIn, a.Len / 2);
                tr.Items.Insert(tr.Items.IndexOf(a) + 1, b);
            }
        if (done) Changed(true);
    }

    public void DeleteSelected()
    {
        if (!P.Items.Any(i => i.Selected)) return;
        P.Push();
        foreach (var tr in P.Tracks) tr.Items.RemoveAll(i => i.Selected);
        Changed(true); SelChanged?.Invoke();
    }

    /// <summary>Copies the selected items right after the end of the selection.</summary>
    public void Duplicate()
    {
        var sel = P.Items.Where(i => i.Selected).ToList();
        if (sel.Count == 0) return;
        P.Push();
        double shift = sel.Max(i => i.End) - sel.Min(i => i.Pos);
        foreach (var tr in P.Tracks)
            foreach (var a in tr.Items.Where(i => i.Selected).ToList())
            {
                var b = a.Clone(); b.Pos += shift; a.Selected = false;
                tr.Items.Add(b);
            }
        Changed(true); SelChanged?.Invoke();
    }

    public void SelectAll(bool on)
    {
        foreach (var i in P.Items) i.Selected = on;
        Redraw(); SelChanged?.Invoke();
    }

    /// <summary>A clip finished decoding and its exact length is known: shrink items that overshoot it.</summary>
    public void ClipFinished(Clip c)
    {
        foreach (var tr in P.Tracks)
            foreach (var i in tr.Items.Where(i => i.Clip == c && i.Len > i.MaxLen).ToList())
            {
                // The length was an estimate; pull the item that was butted against the old end along.
                double oldEnd = i.End;
                i.Len = Math.Max(0.001, i.MaxLen);
                foreach (var n in tr.Items) if (n != i && Math.Abs(n.Pos - oldEnd) < 1e-6) n.Pos = i.End;
            }
        Changed(true);
    }

    void Changed(bool structural) { P.Touch(); ClampView(); Redraw(); Edited?.Invoke(structural); }

    // ---------- snapping ----------

    double Snap(double t, bool skipSelected = false)
    {
        if (ModifierKeys.HasFlag(Keys.Shift)) return t;
        double best = t, bd = 8 * S / PxPerSec;
        void Try(double c) { double d = Math.Abs(c - t); if (d < bd) { bd = d; best = c; } }
        Try(0); Try(P.Cursor);
        if (P.HasTimeSel && mode != Mode.TimeSel && mode != Mode.TimeA && mode != Mode.TimeB) { Try(P.TimeA); Try(P.TimeB); }
        foreach (var i in P.Items)
        {
            if ((skipSelected && i.Selected) || ((mode == Mode.TrimL || mode == Mode.TrimR) && i == grab)) continue;
            Try(i.Pos); Try(i.End);
        }
        return best;
    }

    // ---------- hit testing ----------

    Item ItemAt(int x, int y, out int track)
    {
        track = TrackAt(y);
        if (track < 0 || track >= P.Tracks.Count || x < TcpW || y < RulerH) return null;
        var items = P.Tracks[track].Items;
        for (int k = items.Count - 1; k >= 0; k--)
            if (x >= X(items[k].Pos) && x <= X(items[k].End)) return items[k];
        return null;
    }

    Mode ItemZone(Item it, int track, int x, int y)
    {
        double x0 = X(it.Pos), x1 = X(it.End);
        bool top = y - LaneTop(track) < 16 * S;
        if (top && Math.Abs(x - (x0 + it.FadeIn * PxPerSec)) <= 7 * S) return Mode.FadeIn;
        if (top && Math.Abs(x - (x1 - it.FadeOut * PxPerSec)) <= 7 * S) return Mode.FadeOut;
        if (Math.Abs(x - x0) <= 5 * S && x - x0 <= x1 - x) return Mode.TrimL;
        if (Math.Abs(x - x1) <= 5 * S) return Mode.TrimR;
        return Mode.Move;
    }

    Mode RulerZone(int x)
    {
        if (!P.HasTimeSel) return Mode.TimeSel;
        double a = X(P.TimeA), b = X(P.TimeB), tol = 6 * S;
        if (Math.Abs(x - a) <= tol && Math.Abs(x - a) <= Math.Abs(x - b)) return Mode.TimeA;
        if (Math.Abs(x - b) <= tol) return Mode.TimeB;
        return x > a && x < b ? Mode.MaybeDragOut : Mode.TimeSel;
    }

    // ---------- mouse ----------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        downAt = e.Location; moved = pushed = false; grab = null; lanesClick = false;
        if (e.Button == MouseButtons.Middle) { mode = Mode.Pan; panX = ScrollX; panY = scrollY; return; }
        if (e.Y >= RulerH && e.X < TcpW) { TcpDown(e); return; }
        if (e.X < TcpW) return;

        if (e.Y < RulerH)
        {
            if (e.Button != MouseButtons.Left) return;
            mode = RulerZone(e.X);
            anchor = mode == Mode.TimeA ? P.TimeB : mode == Mode.TimeB ? P.TimeA : Math.Max(0, Snap(T(e.X)));
            return;
        }

        if (e.Button == MouseButtons.Right) { mode = Mode.TimeSel; anchor = Math.Max(0, Snap(T(e.X))); return; }
        if (e.Button != MouseButtons.Left) return;

        var it = ItemAt(e.X, e.Y, out int ti);
        if (it == null) { mode = Mode.TimeSel; lanesClick = true; anchor = Math.Max(0, Snap(T(e.X))); return; }
        if (e.Clicks >= 2)
        {
            // Double click: time selection = this item, ready to drag out or loop.
            P.TimeA = it.Pos; P.TimeB = it.End; Redraw(); TimeSelChanged?.Invoke();
            return;
        }
        if (ModifierKeys.HasFlag(Keys.Control)) { it.Selected = !it.Selected; Redraw(); SelChanged?.Invoke(); return; }
        if (!it.Selected) { foreach (var i in P.Items) i.Selected = false; it.Selected = true; Redraw(); SelChanged?.Invoke(); }

        mode = ItemZone(it, ti, e.X, e.Y);
        grab = it; grabTrack = ti; grabOff = T(e.X) - it.Pos;
        oPos = it.Pos; oLen = it.Len; oSrc = it.SrcStart;
        origs.Clear();
        for (int t = 0; t < P.Tracks.Count; t++)
            foreach (var i in P.Tracks[t].Items) if (i.Selected) origs.Add((i, i.Pos, t));
    }

    void TcpDown(MouseEventArgs e)
    {
        int ti = TrackAt(e.Y);
        if (ti < 0) return;
        if (ti >= P.Tracks.Count) { if (e.Clicks >= 2) AddTrack(); return; }
        var tr = P.Tracks[ti];
        if (BtnRect(ti, 0).Contains(e.Location)) { P.Push(); tr.Mute = !tr.Mute; Changed(false); return; }
        if (BtnRect(ti, 1).Contains(e.Location)) { P.Push(); tr.Solo = !tr.Solo; Changed(false); return; }
        if (BtnRect(ti, 2).Contains(e.Location))
        {
            P.Push();
            if (P.Tracks.Count > 1) P.Tracks.RemoveAt(ti); else { tr.Items.Clear(); tr.Name = "Track 1"; }
            Changed(true); SelChanged?.Invoke();
            return;
        }
        var vr = VolRect(ti); vr.Inflate(0, (int)(4 * S));
        if (!vr.Contains(e.Location)) return;
        if (e.Button == MouseButtons.Right || e.Clicks >= 2) { P.Push(); tr.VolDb = 0; Changed(false); return; }
        P.Push("tvol"); mode = Mode.Vol; volTrack = ti; moved = true;
        SetTrackVol(e.X);
    }

    void SetTrackVol(int x)
    {
        var r = VolRect(volTrack);
        double db = Math.Round((-60 + 72 * Math.Clamp((x - r.X) / (double)Math.Max(1, r.Width - 1), 0, 1)) * 2) / 2;
        if (Math.Abs(db) < 1) db = 0;
        if (P.Tracks[volTrack].VolDb == db) return;
        P.Tracks[volTrack].VolDb = db;
        Changed(false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (mode == Mode.None) { UpdateCursor(e); return; }
        if (!moved && Math.Abs(e.X - downAt.X) < 3 && Math.Abs(e.Y - downAt.Y) < 3) return;
        moved = true;
        double t = T(e.X);
        switch (mode)
        {
            case Mode.Pan:
                ScrollX = panX - (e.X - downAt.X) / PxPerSec; scrollY = panY - (e.Y - downAt.Y);
                ClampView(); Redraw();
                break;
            case Mode.Vol: SetTrackVol(e.X); break;
            case Mode.MaybeDragOut:
                mode = Mode.None; Capture = false;
                DragOutRequested?.Invoke();
                break;
            case Mode.TimeSel: case Mode.TimeA: case Mode.TimeB:
                double b = Math.Max(0, Snap(t));
                P.TimeA = Math.Min(anchor, b); P.TimeB = Math.Max(anchor, b);
                P.Cursor = P.TimeA; // like REAPER: playback starts at the selection
                P.Touch(); Redraw(); TimeSelChanged?.Invoke();
                break;
            case Mode.Move: DoMove(e, t); break;
            case Mode.TrimL:
            {
                Undoable();
                double k = grab.Rate * grab.Clip.Rate;
                double d = Math.Clamp(Snap(t) - oPos, Math.Max(-oSrc / k, -oPos), oLen - 0.005);
                grab.Pos = oPos + d; grab.Len = oLen - d; grab.SrcStart = oSrc + d * k;
                ClampFades(); Changed(true);
                break;
            }
            case Mode.TrimR:
                Undoable();
                grab.Len = Math.Clamp(Snap(t) - grab.Pos, 0.005, grab.MaxLen);
                ClampFades(); Changed(true);
                break;
            case Mode.FadeIn:
                Undoable();
                grab.FadeIn = Math.Clamp(t - grab.Pos, 0, grab.Len - grab.FadeOut);
                Changed(true);
                break;
            case Mode.FadeOut:
                Undoable();
                grab.FadeOut = Math.Clamp(grab.End - t, 0, grab.Len - grab.FadeIn);
                Changed(true);
                break;
        }
    }

    void Undoable() { if (!pushed) { P.Push(); pushed = true; } }

    void ClampFades()
    {
        grab.FadeIn = Math.Min(grab.FadeIn, grab.Len / 2);
        grab.FadeOut = Math.Min(grab.FadeOut, grab.Len / 2);
    }

    void DoMove(MouseEventArgs e, double t)
    {
        Undoable();
        double np = t - grabOff;
        // Snap by either edge of the grabbed item.
        double s = Snap(np, true);
        if (s != np) np = s; else { double en = Snap(np + grab.Len, true); if (en != np + grab.Len) np = en - grab.Len; }
        double dt = Math.Max(np - oPos, -origs.Min(o => o.pos));
        int dTrack = Math.Clamp(TrackAt(e.Y), 0, P.Tracks.Count - 1) - grabTrack;
        dTrack = Math.Clamp(dTrack, -origs.Min(o => o.track), P.Tracks.Count - 1 - origs.Max(o => o.track));
        foreach (var (it, pos, track) in origs)
        {
            it.Pos = pos + dt;
            var dst = P.Tracks[track + dTrack];
            if (!dst.Items.Contains(it))
            {
                foreach (var tr in P.Tracks) tr.Items.Remove(it);
                dst.Items.Add(it);
            }
        }
        Changed(true);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var m = mode; mode = Mode.None;
        if (m == Mode.None || moved) return;
        if (m == Mode.TimeSel || m == Mode.MaybeDragOut || m == Mode.TimeA || m == Mode.TimeB)
        {
            // Plain click: move the edit cursor; in the lanes it also deselects items.
            P.Cursor = Math.Max(0, Snap(T(e.X)));
            if (lanesClick && P.Items.Any(i => i.Selected)) { foreach (var i in P.Items) i.Selected = false; SelChanged?.Invoke(); }
            Redraw();
            CursorSet?.Invoke(P.Cursor);
        }
    }

    void UpdateCursor(MouseEventArgs e)
    {
        Cursor c = Cursors.Default;
        if (e.X >= TcpW)
        {
            if (e.Y < RulerH)
            {
                var z = RulerZone(e.X);
                c = z == Mode.TimeA || z == Mode.TimeB ? Cursors.SizeWE : z == Mode.MaybeDragOut ? Cursors.Hand : Cursors.IBeam;
            }
            else
            {
                var it = ItemAt(e.X, e.Y, out int ti);
                if (it == null) c = Cursors.IBeam;
                else
                {
                    var z = ItemZone(it, ti, e.X, e.Y);
                    c = z == Mode.TrimL || z == Mode.TrimR ? Cursors.SizeWE : z == Mode.Move ? Cursors.SizeAll : Cursors.Hand;
                }
            }
        }
        if (Cursor != c) Cursor = c;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        int sign = Math.Sign(e.Delta);
        var k = ModifierKeys;
        if (k.HasFlag(Keys.Control)) TrackH = (int)Math.Clamp(TrackH * (sign > 0 ? 1.15 : 1 / 1.15), 56 * S, 400 * S);
        else if (k.HasFlag(Keys.Alt)) scrollY -= sign * TrackH / 2;
        else if (k.HasFlag(Keys.Shift)) ScrollX -= sign * (ClientSize.Width - TcpW) * 0.15 / PxPerSec;
        else
        {
            int x = Math.Max(e.X, TcpW);
            double t = T(x);
            PxPerSec = Math.Clamp(PxPerSec * (sign > 0 ? 1 / 0.75 : 0.75), 0.2, 30000);
            ScrollX = t - (x - TcpW) / PxPerSec;
        }
        ClampView(); Redraw();
    }

    // ---------- painting ----------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        int W = ClientSize.Width, H = ClientSize.Height;
        if (W <= 0 || H <= 0) return;
        if (cache == null || cache.Width != W || cache.Height != H)
        {
            cache?.Dispose();
            cache = new Bitmap(W, H, PixelFormat.Format32bppRgb);
            dirty = true;
        }
        if (dirty)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            using var cg = Graphics.FromImage(cache);
            DrawStatic(cg, W, H); dirty = false;
            MaxDrawMs = Math.Max(MaxDrawMs, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        }
        g.DrawImageUnscaled(cache, 0, 0);

        float cx = (float)X(P.Cursor);
        if (cx >= TcpW && cx <= W) { using var p = new Pen(Color.FromArgb(170, Th.Text)); g.DrawLine(p, cx, 0, cx, H); }
        if (playPos >= 0)
        {
            float px = (float)X(playPos);
            if (px >= TcpW) { using var p = new Pen(Color.White, Math.Max(1, S)); g.DrawLine(p, px, 0, px, H); }
        }
    }

    static readonly double[] Steps = { 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600 };
    static readonly Color ItemBg = Color.FromArgb(30, 33, 40), ItemSel = Color.FromArgb(44, 48, 60), WaveCol = Color.FromArgb(128, 138, 158);

    void DrawStatic(Graphics g, int W, int H)
    {
        g.Clear(Th.Bg);
        Th.Setup(g);
        double step = Steps[^1];
        foreach (double s in Steps) if (s * PxPerSec >= 80 * S) { step = s; break; }
        double tFirst = Math.Floor(ScrollX / step) * step;

        // Lanes
        g.SetClip(new Rectangle(TcpW, RulerH, W - TcpW, H - RulerH));
        using (var sep = new Pen(Th.Panel))
        using (var grid = new Pen(Color.FromArgb(22, 24, 29)))
        {
            for (double t = tFirst; X(t) <= W; t += step) { float x = (float)X(t); if (x >= TcpW) g.DrawLine(grid, x, RulerH, x, H); }
            for (int i = 0; i <= P.Tracks.Count; i++) g.DrawLine(sep, TcpW, LaneTop(i), W, LaneTop(i));
        }
        for (int i = 0; i < P.Tracks.Count; i++)
        {
            int top = LaneTop(i);
            if (top > H || top + TrackH < RulerH) continue;
            bool dimmed = P.Tracks[i].Mute || (P.Tracks.Any(t => t.Solo) && !P.Tracks[i].Solo);
            foreach (var it in P.Tracks[i].Items) DrawItem(g, it, top + (int)(2 * S), TrackH - (int)(4 * S), W, dimmed);
        }
        if (P.HasTimeSel)
        {
            float a = (float)X(P.TimeA), b = (float)X(P.TimeB);
            using var sb = new SolidBrush(Color.FromArgb(26, Th.Accent));
            g.FillRectangle(sb, a, RulerH, b - a, H - RulerH);
            using var p = new Pen(Color.FromArgb(150, Th.Accent));
            g.DrawLine(p, a, RulerH, a, H); g.DrawLine(p, b, RulerH, b, H);
        }
        if (!P.Items.Any())
        {
            using var b = new SolidBrush(Th.Dim);
            g.DrawString("drop audio here", Th.Font, b, new RectangleF(TcpW, RulerH, W - TcpW, H - RulerH), Th.Center);
        }
        g.ResetClip();

        // Ruler
        using (var bg = new SolidBrush(Th.Panel)) g.FillRectangle(bg, 0, 0, W, RulerH);
        g.SetClip(new Rectangle(TcpW, 0, W - TcpW, RulerH));
        if (P.HasTimeSel)
        {
            using var sb = new SolidBrush(Color.FromArgb(120, Th.Accent));
            g.FillRectangle(sb, (float)X(P.TimeA), 0, (float)((P.TimeB - P.TimeA) * PxPerSec), RulerH);
        }
        int dec = step >= 1 ? 0 : step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3;
        using (var pen = new Pen(Th.Dim))
        using (var txt = new SolidBrush(P.HasTimeSel ? Th.Text : Th.Dim))
            for (double t = tFirst; X(t) <= W; t += step)
            {
                float x = (float)X(t);
                g.DrawLine(pen, x, RulerH - 5 * S, x, RulerH);
                g.DrawString(Th.Time(t, dec), Font, txt, x + 3 * S, 3 * S);
            }
        g.ResetClip();

        DrawTcp(g, H);
    }

    void DrawItem(Graphics g, Item it, int y, int h, int W, bool dimmed)
    {
        double x0 = X(it.Pos), x1 = X(it.End);
        if (x1 < TcpW || x0 > W) return;
        var r = RectangleF.FromLTRB((float)Math.Max(x0, TcpW - 4), y, (float)Math.Min(x1, W + 4), y + h);
        using (var b = new SolidBrush(it.Selected ? ItemSel : ItemBg)) g.FillRectangle(b, r);

        // Waveform: one column per pixel, mapped back into the source through the item's rate.
        float labelH = 15 * S, mid = y + labelH + (h - labelH) / 2, amp = (h - labelH) / 2 * 0.95f;
        float gain = Math.Min(4f, Db.Gain(it.GainDb));
        double k = it.Rate * it.Clip.Rate, fpp = k / PxPerSec;
        Color wc = dimmed ? Color.FromArgb(70, 76, 88) : WaveCol;
        using var wave = new SolidBrush(wc);
        using var hot = new SolidBrush(dimmed ? wc : Th.Accent);
        int xa = (int)Math.Max(Math.Ceiling(x0), TcpW), xb = (int)Math.Min(Math.Floor(x1), W);
        float pmn = 0, pmx = 0; bool have = false;
        for (int x = xa; x < xb; x++)
        {
            double f0 = it.SrcStart + (x - x0) / PxPerSec * k;
            if (f0 >= it.Clip.Frames) break;
            it.Clip.MinMax(f0, f0 + fpp, out float mn, out float mx);
            float lo = mn, hi = mx;
            if (have) { if (lo > pmx) lo = pmx; if (hi < pmn) hi = pmn; }
            pmn = mn; pmx = mx; have = true;
            float y0 = mid - Math.Clamp(hi * gain, -1, 1) * amp, y1 = mid - Math.Clamp(lo * gain, -1, 1) * amp;
            double t = it.Pos + (x - x0) / PxPerSec;
            bool inSel = P.HasTimeSel && t >= P.TimeA && t < P.TimeB;
            g.FillRectangle(inSel ? hot : wave, x, y0, 1, Math.Max(1, y1 - y0));
        }

        // Fades
        using (var fp = new Pen(Color.FromArgb(200, Th.Text)))
        {
            float fi = (float)(it.FadeIn * PxPerSec), fo = (float)(it.FadeOut * PxPerSec);
            if (fi > 3) g.DrawLine(fp, (float)x0, y + h, (float)x0 + fi, y);
            if (fo > 3) g.DrawLine(fp, (float)x1 - fo, y, (float)x1, y + h);
            if (it.Selected && x1 - x0 > 30 * S)
            {
                float hs = 5 * S;
                using var hb = new SolidBrush(Th.Text);
                g.FillRectangle(hb, (float)x0 + fi - hs / 2, y, hs, hs);
                g.FillRectangle(hb, (float)x1 - fo - hs / 2, y, hs, hs);
            }
        }

        // Label
        if (x1 - x0 > 40 * S)
        {
            string name = Path.GetFileName(it.Clip.Path);
            if (Math.Abs(it.Rate - 1) > 1e-4) name += $"  {it.Rate:0.00}x" + (it.KeepPitch ? " (pitch kept)" : "");
            if (it.Semis != 0) name += $"  {it.Semis:+0;-0} st";
            if (it.GainDb != 0) name += $"  {it.GainDb:+0.0;-0.0} dB";
            var state = g.Save();
            g.SetClip(r, System.Drawing.Drawing2D.CombineMode.Intersect);
            using var tb = new SolidBrush(it.Selected ? Th.Text : Th.Dim);
            g.DrawString(name, Font, tb, (float)Math.Max(x0, TcpW) + 4 * S + (float)Math.Min(it.FadeIn * PxPerSec, 40 * S), y + 1 * S);
            g.Restore(state);
        }
        using var border = new Pen(it.Selected ? Th.Accent : Color.FromArgb(58, 63, 75));
        g.DrawRectangle(border, (float)x0, y, (float)(x1 - x0), h - 1);
    }

    void DrawTcp(Graphics g, int H)
    {
        g.SetClip(new Rectangle(0, RulerH, TcpW, H - RulerH));
        using var bg = new SolidBrush(Th.Panel);
        g.FillRectangle(bg, 0, RulerH, TcpW, H - RulerH);
        using var sep = new Pen(Th.Bg);
        using var txt = new SolidBrush(Th.Text);
        using var dim = new SolidBrush(Th.Dim);
        using var ctl = new SolidBrush(Th.Ctl);
        for (int i = 0; i < P.Tracks.Count; i++)
        {
            var tr = P.Tracks[i];
            int top = LaneTop(i);
            g.DrawLine(sep, 0, top + TrackH - 1, TcpW, top + TrackH - 1);
            var nameRect = new RectangleF(8 * S, top + 8 * S, BtnRect(i, 0).X - 12 * S, 18 * S);
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                g.DrawString(tr.Name, Th.Font, txt, nameRect, sf);

            void Btn(int n, string s, bool on, Color onCol)
            {
                var r = BtnRect(i, n);
                using var p = Th.Round(r, 4 * S);
                using var b = new SolidBrush(on ? onCol : Th.Ctl);
                g.FillPath(b, p);
                using var f = new SolidBrush(on ? Th.Bg : Th.Dim);
                g.DrawString(s, Font, f, r, Th.Center);
            }
            Btn(0, "M", tr.Mute, Color.FromArgb(240, 96, 96));
            Btn(1, "S", tr.Solo, Color.FromArgb(240, 200, 80));
            Btn(2, "×", false, Th.Ctl);

            var vr = VolRect(i);
            using (var p = Th.Round(vr, 4 * S))
            {
                g.FillPath(ctl, p);
                var st = g.Save();
                g.SetClip(p, System.Drawing.Drawing2D.CombineMode.Intersect);
                float frac = (float)((tr.VolDb + 60) / 72);
                using var fill = new SolidBrush(Color.FromArgb(tr.VolDb == 0 ? 70 : 130, Th.Accent));
                g.FillRectangle(fill, vr.X, vr.Y, vr.Width * frac, vr.Height);
                g.Restore(st);
            }
            g.DrawString(tr.VolDb <= -60 ? "-inf dB" : tr.VolDb.ToString("+0.0;-0.0;0.0") + " dB", Font, txt, vr, Th.Center);
        }
        int below = LaneTop(P.Tracks.Count);
        if (below < H - 20 * S)
            g.DrawString("double-click: new track", Font, dim, 8 * S, below + 8 * S);
        g.ResetClip();
        using var edge = new Pen(Th.Bg);
        g.DrawLine(edge, TcpW - 1, 0, TcpW - 1, H);
    }
}
