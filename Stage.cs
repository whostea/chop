using System.Diagnostics;
using Avalonia.Input;
using SkiaSharp;

namespace Chop;

/// <summary>What the stage needs from the window it lives in. All calls may come from the render thread.</summary>
interface IHost
{
    void Frame();
    void Title(string s);
    void DragFile(string path);
    void CopyFile(string path);
    void PickFolder(Action<string> done);
    void PickFiles(Action<string[]> done);
    void SaveAs(string suggested, Action<string> done);
    void Open(string pathOrUrl);
    /// <summary>0 arrow, 1 resize horizontally, 2 hand, 3 move.</summary>
    void SetCursor(int kind);
}

enum InKind { Move, Down, Up, Wheel, Key, DragOver, Drop, DragLeave }

struct In
{
    public InKind Kind; public float X, Y, DX, DY; public int Button, Clicks; // button: 0 left, 1 right, 2 middle
    public bool Ctrl, Shift, Alt; public Key Key; public string[] Files;
}

/// <summary>
/// The whole application surface, drawn with Skia: an infinite canvas where X is time and Y is free.
/// Audio files are nodes; whatever overlaps in time plays together. The playhead runs from the start
/// marker to the end marker. Input arrives as queued events and is consumed once per frame, so all
/// state lives on one thread (the caller holds Sync around Push and Frame).
/// </summary>
sealed partial class Stage
{
    public readonly object Sync = new();
    public Project P = new();
    public IHost Host;
    public readonly Player Player = new();
    public bool TestMode;

    const float RulerH = 34, RowSnap = 36;
    readonly Ui ui = new();
    readonly Queue<In> queue = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    double lastTime; float dt, W, H, time;

    // camera: seconds at the left edge, pixels per second, world y at the top, vertical zoom
    double camT = -1, pps = 60, camY = -60, zy = 1;
    double tgtPps = 60, tgtZy = 1, anchorT, anchorWy; float anchorX, anchorY;
    bool fly; double flyT, flyY; float velT, velY;

    // pointer
    float mx, my; bool lmb, rPressed, rReleased, mPressed, mReleased, ctrl, shift, alt;
    float wheel, wheelX;

    enum Mode { None, Pan, Marquee, Move, TrimL, TrimR, FadeIn, FadeOut, Scrub, MarkA, MarkB }
    Mode mode; int panButton; float downX, downY, panX, panY; bool moved, pushed, baseShift;
    Node grab; double grabOff, oPos, oLen, oSrc; float grabOffY;
    readonly List<(Node n, double pos, float y)> origs = new();
    readonly HashSet<Node> baseSel = new();
    double mqT, mqY;
    Node hover; Mode hoverZone;
    double snapLine = double.NaN; readonly Spring snapA = new(0, 500, 1);

    // playback
    double playFrom; bool wasPlaying; bool loop = Cfg.I.Loop;
    readonly Spring meterL = new(0, 400, 1), meterR = new(0, 400, 1);
    float peakHoldL, peakHoldR;

    // files
    readonly List<(Clip c, double t, float y)> pending = new();
    readonly List<Clip> loading = new();
    readonly HashSet<Clip> seenReady = new();
    readonly List<(Node n, float age)> ghosts = new();   // deleted nodes fading out
    string[] dragFiles; readonly List<(string name, double sec)> dragMeta = new(); float dragX, dragY; readonly Spring dragA = new(0, 400, 1);

    // panels
    bool settings, help; readonly Spring settingsA = new(0, 420, 0.85f), helpA = new(0, 420, 0.85f), inspA = new(0, 420, 0.8f), emptyA = new(1, 200, 1);
    readonly List<(string text, float age)> toasts = new();
    string title = "";
    Updater.Info update; bool updateReady, updateBusy; string updateStatus = "";

    double X2T(float x) => camT + x / pps;
    float T2X(double t) => (float)((t - camT) * pps);
    double Y2W(float y) => camY + (y - RulerH) / zy;
    float W2Y(double wy) => RulerH + (float)((wy - camY) * zy);

    public void Push(In e) { lock (Sync) queue.Enqueue(e); Host?.Frame(); }
    public void Toast(string s) { toasts.Add((s, 0)); }

    // ---------- frame ----------

    /// <summary>Consume input, advance animations and draw. Returns true when another frame is needed.</summary>
    public bool Frame(SKCanvas c, float w, float h)
    {
        lock (Sync)
        {
            double now = clock.Elapsed.TotalSeconds;
            dt = (float)Math.Clamp(now - lastTime, 0.0005, 0.05); lastTime = now; time += dt;
            W = w; H = h;
            Anim.Busy = false;
            ui.C = c; ui.Dt = dt;

            PumpInput();
            LayoutPanels();
            UpdateFiles();
            UpdatePlayback();
            GraphInput();
            UpdateCamera();

            c.Clear(Th.Bg);
            DrawGrid();
            DrawNodes();
            DrawOverlays();
            DrawRuler();
            DrawPanels();
            ui.EndFrame();
            UpdateTitle();
            return Anim.Busy || queue.Count > 0 || Player.Playing || loading.Count > 0 || pending.Count > 0 || toasts.Count > 0 || mode != Mode.None;
        }
    }

    void PumpInput()
    {
        ui.Pressed = ui.Released = ui.Double = ui.RPressed = false;
        rPressed = rReleased = mPressed = mReleased = false;
        wheel = wheelX = 0;
        bool edge = false;
        while (queue.Count > 0)
        {
            var e = queue.Peek();
            // At most one button edge per frame, so a fast click is never lost between two frames.
            if ((e.Kind == InKind.Down || e.Kind == InKind.Up) && edge) break;
            queue.Dequeue();
            if (e.Kind != InKind.Key) { ctrl = e.Ctrl; shift = e.Shift; alt = e.Alt; }
            switch (e.Kind)
            {
                case InKind.Move: mx = e.X; my = e.Y; break;
                case InKind.Down:
                    mx = e.X; my = e.Y; edge = true;
                    if (e.Button == 0) { lmb = true; ui.Pressed = true; ui.Double = e.Clicks >= 2; }
                    else if (e.Button == 1) { rPressed = true; ui.RPressed = true; }
                    else mPressed = true;
                    break;
                case InKind.Up:
                    mx = e.X; my = e.Y; edge = true;
                    if (e.Button == 0) { lmb = false; ui.Released = true; }
                    else if (e.Button == 1) rReleased = true;
                    else mReleased = true;
                    break;
                case InKind.Wheel: mx = e.X; my = e.Y; wheel += e.DY; wheelX += e.DX; break;
                case InKind.Key: ctrl = e.Ctrl; shift = e.Shift; alt = e.Alt; OnKey(e.Key); break;
                case InKind.DragOver: DragOver(e); break;
                case InKind.Drop: DropFiles(e.Files, e.X, e.Y, e.Shift); dragFiles = null; break;
                case InKind.DragLeave: dragFiles = null; break;
            }
        }
        ui.Mx = mx; ui.My = my; ui.Down = lmb; ui.Wheel = wheel;
    }

    // ---------- files ----------

    void DragOver(In e)
    {
        dragX = e.X; dragY = e.Y;
        if (e.Files == null || ReferenceEquals(e.Files, dragFiles)) return;
        dragFiles = e.Files;
        dragMeta.Clear();
        // Header-only probe: the preview already shows real lengths while the files are still in the air.
        foreach (string f in e.Files) dragMeta.Add((Path.GetFileName(f), Probe.Read(f)?.Seconds ?? 0));
    }

    /// <summary>Files land in a row one after another; with Shift they stack into a column and play together.</summary>
    public void DropFiles(string[] files, float x, float y, bool column)
    {
        if (files == null || files.Length == 0) return;
        P.Push();
        foreach (var n in P.Nodes) n.Selected = false;
        double t = P.Nodes.Count == 0 && !TestMode ? 0 : Math.Max(0, Snap(X2T(x), null));
        float wy = (float)(Math.Round((Y2W(y) - Node.H / 2) / RowSnap) * RowSnap);
        if (P.Nodes.Count == 0 && !TestMode) wy = 0;
        bool first = P.Nodes.Count == 0;
        foreach (string f in files)
        {
            var c = Clip.Create(f);
            loading.Add(c);
            if (c.Seconds > 0)
            {
                AddNode(c, t, wy);
                if (column) wy += Node.H + 12; else t += c.Seconds;
            }
            else
            {
                pending.Add((c, t, wy)); // unknown container: placed as soon as the decoder reports a length
                if (column) wy += Node.H + 12;
            }
        }
        if (first) FrameAll(false);
        Changed(true);
    }

    Node AddNode(Clip c, double t, float wy)
    {
        var n = new Node { Clip = c, Pos = t, Y = wy, Len = c.Seconds, Whole = true, Selected = true, LastPos = t, LastY = wy };
        n.Pop.Snap(0.55f); n.Pop.T = 1;
        P.Nodes.Add(n);
        return n;
    }

    void UpdateFiles()
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var (c, t, y) = pending[i];
            if (c.Ready && c.Seconds > 0) { AddNode(c, t, y); pending.RemoveAt(i); Changed(true); }
            else if (!c.Loading) { pending.RemoveAt(i); }
        }
        foreach (var c in loading.ToList())
        {
            if (c.Ready && seenReady.Add(c))
            {
                // The project runs at the rate of its first clip, so a plain cut stays bit-exact.
                if (seenReady.Count == 1) P.Rate = c.Rate;
                Player.Reload(P);
                P.Touch();
            }
            if (c.Loading) continue;
            loading.Remove(c);
            if (!c.Ready)
            {
                Toast($"can't open {c.Name}: {c.Error}");
                P.Nodes.RemoveAll(n => n.Clip == c);
            }
            else
                foreach (var n in P.Nodes.Where(n => n.Clip == c))
                {
                    // Header length was an estimate for some formats: follow the exact one.
                    if (n.Whole) n.Len = c.Seconds / n.Rate;
                    else if (n.Len > n.MaxLen) n.Len = n.MaxLen;
                }
            Changed(true);
        }
        if (loading.Count > 0) Anim.Busy = true;
    }

    // ---------- model changes ----------

    void Changed(bool structural)
    {
        P.Touch();
        if (structural) Player.Reload(P);
        ApplyRange();
        SchedulePre();
    }

    List<Node> Selected => P.Nodes.Where(n => n.Selected).ToList();

    void Split()
    {
        double t = P.Cursor;
        bool anySel = P.Nodes.Any(n => n.Selected && t > n.Pos + 1e-6 && t < n.End - 1e-6);
        bool done = false;
        foreach (var a in P.Nodes.ToList())
        {
            if (t <= a.Pos + 1e-6 || t >= a.End - 1e-6 || (anySel && !a.Selected)) continue;
            if (!done) { P.Push(); done = true; }
            var b = a.Clone();
            b.Pos = t; b.Len = a.End - t; b.SrcStart = a.SrcStart + (t - a.Pos) * a.Rate; b.LastPos = b.Pos;
            b.FadeIn = Math.Min(0.005, b.Len / 2); b.FadeOut = Math.Min(a.FadeOut, b.Len / 2);
            a.Len = t - a.Pos; a.FadeOut = Math.Min(0.005, a.Len / 2); a.FadeIn = Math.Min(a.FadeIn, a.Len / 2);
            a.Whole = b.Whole = false;
            b.Pop.Snap(0.9f); b.Pop.T = 1; a.Pop.Snap(0.94f); a.Pop.T = 1;
            P.Nodes.Insert(P.Nodes.IndexOf(a) + 1, b);
        }
        if (done) Changed(true); else Toast("move the playhead over a node to split it");
    }

    void DeleteSelected()
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        P.Push();
        foreach (var n in sel) { ghosts.Add((n, 0)); P.Nodes.Remove(n); }
        Changed(true);
    }

    void Duplicate()
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        P.Push();
        double shift = sel.Max(n => n.End) - sel.Min(n => n.Pos);
        foreach (var a in sel)
        {
            var b = a.Clone(); b.Pos += shift; b.LastPos = b.Pos; b.Pop.Snap(0.6f); b.Pop.T = 1;
            a.Selected = false;
            P.Nodes.Add(b);
        }
        Changed(true);
    }

    void ApplyNodes(string tag, Action<Node> f, bool structural)
    {
        var sel = Selected;
        if (sel.Count == 0) return;
        P.Push(tag);
        foreach (var n in sel) f(n);
        Changed(structural);
    }

    // ---------- keys ----------

    void OnKey(Key k)
    {
        if (settings || help) { if (k == Key.Escape || k == Key.F1) settings = help = false; return; }
        switch (k)
        {
            case Key.Space: TogglePlay(); break;
            case Key.S when ctrl: SaveAs(); break;
            case Key.S: Split(); break;
            case Key.Delete: case Key.Back: DeleteSelected(); break;
            case Key.Z when ctrl && shift: case Key.Y when ctrl: if (P.Redo()) Changed(true); break;
            case Key.Z when ctrl: if (P.Undo()) Changed(true); break;
            case Key.D when ctrl: Duplicate(); break;
            case Key.A when ctrl: foreach (var n in P.Nodes) n.Selected = true; break;
            case Key.C when ctrl: CopyOut(); break;
            case Key.E when ctrl: Directory.CreateDirectory(Cfg.I.ExportDir); Host?.Open(Cfg.I.ExportDir); break;
            case Key.O when ctrl: Host?.PickFiles(f => { lock (Sync) DropFiles(f, T2X(P.ContentEnd), W2Y(Node.H / 2), false); Host?.Frame(); }); break;
            case Key.Escape: foreach (var n in P.Nodes) n.Selected = false; break;
            case Key.OemOpenBrackets: case Key.I: SetStart(P.Cursor); break;
            case Key.OemCloseBrackets: case Key.O: SetEnd(P.Cursor); break;
            case Key.Home: Seek(P.Start); break;
            case Key.End: Seek(P.End); break;
            case Key.F: FrameAll(Selected.Count > 0); break;
            case Key.L: loop = !loop; Cfg.I.Loop = loop; Cfg.I.Save(); ApplyRange(); break;
            case Key.M: ApplyNodes(null, n => n.Mute = !n.Mute, false); break;
            case Key.F1: help = true; break;
        }
    }

    void SetStart(double t)
    {
        P.Push("mark");
        P.Start = Math.Clamp(t, 0, Math.Max(0, P.End - 0.01));
        Changed(false);
    }

    void SetEnd(double t)
    {
        P.Push("mark");
        P.EndMark = Math.Max(P.Start + 0.01, t);
        Changed(false);
    }

    // ---------- playback ----------

    void Seek(double t)
    {
        P.Cursor = Math.Max(0, t);
        if (Player.Playing) { Player.Seek(P.Cursor); playFrom = P.Cursor; }
    }

    public void TogglePlay()
    {
        if (Player.Playing) { Player.Stop(); P.Cursor = playFrom; return; }
        if (P.Nodes.Count == 0) return;
        double a = P.Start, b = P.End, from = P.Cursor;
        if (b - a < 0.01) return;
        if (from < a - 1e-6 || from >= b - 0.01) from = a;
        playFrom = from;
        Player.SetMonitor(Db.Gain(Cfg.I.MonitorDb));
        Player.Play(P, from, b, loop ? a : -1, loop ? b : -1);
    }

    void ApplyRange() => Player.SetRange(P.End, loop ? P.Start : -1, loop ? P.End : -1);

    void UpdatePlayback()
    {
        bool playing = Player.Playing;
        if (playing) { P.Cursor = Player.Pos; Anim.Busy = true; }
        else if (wasPlaying) { Player.Stop(); P.Cursor = playFrom; } // ran into the end marker
        wasPlaying = playing;
        float l = playing ? Player.PeakL : 0, r = playing ? Player.PeakR : 0;
        Player.ResetPeaks();
        // Instant attack, eased release: the usual peak-meter ballistics.
        meterL.X = Math.Max(l, Anim.To(meterL.X, 0, 9, dt)); meterR.X = Math.Max(r, Anim.To(meterR.X, 0, 9, dt));
        peakHoldL = Math.Max(l, peakHoldL - dt * 0.35f); peakHoldR = Math.Max(r, peakHoldR - dt * 0.35f);
    }

    // ---------- camera ----------

    void FrameAll(bool selectionOnly)
    {
        var ns = selectionOnly ? Selected : P.Nodes;
        if (ns.Count == 0) { flyT = -1; tgtPps = 60; flyY = -60; tgtZy = 1; fly = true; return; }
        double a = Math.Min(ns.Min(n => n.Pos), selectionOnly ? double.MaxValue : P.Start), b = Math.Max(ns.Max(n => n.End), selectionOnly || double.IsNaN(P.EndMark) ? 0 : P.EndMark);
        double y0 = ns.Min(n => n.Y), y1 = ns.Max(n => n.Y) + Node.H;
        float w = Math.Max(200, W - 120), h = Math.Max(120, H - RulerH - 190);
        tgtPps = Math.Clamp(w / Math.Max(0.05, b - a), 0.02, 96000);
        tgtZy = Math.Clamp(Math.Min(1.0, h / Math.Max(Node.H, y1 - y0)), 0.2, 1);
        flyT = a - 60 / tgtPps;
        flyY = (y0 + y1) / 2 - (H - RulerH - 150) / 2 / tgtZy;
        fly = true;
        if (W <= 0) { pps = tgtPps; zy = tgtZy; camT = flyT; camY = flyY; fly = false; } // first layout: no animation
    }

    void UpdateCamera()
    {
        if (fly)
        {
            double lp = Anim.To(Math.Log(pps), Math.Log(tgtPps), 9, dt, 1e-4);
            pps = Math.Exp(lp);
            camT = Anim.To(camT, flyT, 9, dt, 0.2 / pps);
            zy = Anim.To(zy, tgtZy, 9, dt, 1e-4);
            camY = Anim.To(camY, flyY, 9, dt, 0.2);
            if (Math.Abs(Math.Log(pps / tgtPps)) < 1e-3 && Math.Abs(camT - flyT) * pps < 0.5 && Math.Abs(camY - flyY) < 0.5) { fly = false; pps = tgtPps; zy = tgtZy; camT = flyT; camY = flyY; }
            return;
        }
        // Zoom eases towards its target while keeping the point under the cursor fixed.
        if (Math.Abs(Math.Log(pps / tgtPps)) > 1e-4)
        {
            pps = Math.Exp(Anim.To(Math.Log(pps), Math.Log(tgtPps), 20, dt, 1e-5));
            camT = anchorT - anchorX / pps;
        }
        if (Math.Abs(zy - tgtZy) > 1e-4)
        {
            zy = Anim.To(zy, tgtZy, 20, dt, 1e-5);
            camY = anchorWy - (anchorY - RulerH) / zy;
        }
        // Inertia after a pan.
        if (mode != Mode.Pan && (Math.Abs(velT) > 2 || Math.Abs(velY) > 2))
        {
            camT -= velT * dt / pps; camY -= velY * dt / zy;
            float k = MathF.Exp(-7 * dt);
            velT *= k; velY *= k;
            Anim.Busy = true;
        }
    }

    void ZoomX(float steps, float atX)
    {
        fly = false;
        anchorX = atX; anchorT = X2T(atX);
        tgtPps = Math.Clamp(tgtPps * Math.Pow(1.22, steps), 0.02, 96000);
    }

    void ZoomY(float steps, float atY)
    {
        fly = false;
        anchorY = atY; anchorWy = Y2W(atY);
        tgtZy = Math.Clamp(tgtZy * Math.Pow(1.15, steps), 0.2, 3);
    }

    // ---------- snapping ----------

    double Snap(double t, Node skip, bool skipSelected = false, bool cursor = true)
    {
        snapLine = double.NaN;
        if (shift) return t;
        double best = t, bd = 9 / pps;
        void Try(double c) { double d = Math.Abs(c - t); if (d < bd) { bd = d; best = c; } }
        Try(0);
        if (mode != Mode.MarkA) Try(P.Start);
        if (mode != Mode.MarkB) Try(P.End);
        if (cursor && !Player.Playing) Try(P.Cursor);
        foreach (var n in P.Nodes)
        {
            if (n == skip || (skipSelected && n.Selected)) continue;
            Try(n.Pos); Try(n.End);
        }
        if (best != t) snapLine = best;
        return best;
    }

    // ---------- graph interaction ----------

    SKRect NodeRect(Node n)
    {
        float x = T2X(n.Pos + n.Vx.X), y = W2Y(n.Y + n.Vy.X);
        return new SKRect(x, y, x + Math.Max(2, (float)(n.Len * pps)), y + Node.H * (float)zy);
    }

    Node NodeAt(float x, float y)
    {
        for (int i = P.Nodes.Count - 1; i >= 0; i--)
        {
            var r = NodeRect(P.Nodes[i]); r.Inflate(3, 0);
            if (r.Contains(x, y)) return P.Nodes[i];
        }
        return null;
    }

    Mode Zone(Node n, float x, float y)
    {
        var r = NodeRect(n);
        bool top = y - r.Top < 18 && r.Width > 44;
        if (top && Math.Abs(x - (r.Left + (float)(n.FadeIn * pps))) <= 8) return Mode.FadeIn;
        if (top && Math.Abs(x - (r.Right - (float)(n.FadeOut * pps))) <= 8) return Mode.FadeOut;
        float edge = Math.Min(7, r.Width / 3);
        if (x - r.Left <= edge && x - r.Left <= r.Right - x) return Mode.TrimL;
        if (r.Right - x <= edge) return Mode.TrimR;
        return Mode.Move;
    }

    bool overUi;

    void GraphInput()
    {
        bool free = !overUi && ui.Active == null && !settings && !help;
        hover = null; hoverZone = Mode.None;
        if (mode == Mode.None)
        {
            if (!free) return;
            if (my > RulerH) { hover = NodeAt(mx, my); if (hover != null) hoverZone = Zone(hover, mx, my); }
            if (wheel != 0 || wheelX != 0)
            {
                if (ctrl) ZoomY(wheel, my);
                else if (shift) { camT -= wheel * 90 / pps; fly = false; }
                else if (alt) { camY -= wheel * 60 / zy; fly = false; }
                else { if (wheel != 0) ZoomX(wheel, mx); if (wheelX != 0) { camT -= wheelX * 90 / pps; fly = false; } }
            }
            if (rPressed || mPressed)
            {
                mode = Mode.Pan; panButton = rPressed ? 1 : 2; panX = mx; panY = my; velT = velY = 0; fly = false;
                tgtPps = pps; tgtZy = zy;
            }
            else if (ui.Pressed) BeginLeft();
            return;
        }

        if (!moved && (Math.Abs(mx - downX) > 3 || Math.Abs(my - downY) > 3)) moved = true;
        switch (mode)
        {
            case Mode.Pan:
            {
                float dx = mx - panX, dy = my - panY; panX = mx; panY = my;
                camT -= dx / pps; camY -= dy / zy;
                // Smoothed velocity for the fling when the button goes up.
                velT = velT * 0.7f + dx / dt * 0.3f; velY = velY * 0.7f + dy / dt * 0.3f;
                if (panButton == 1 ? rReleased : mReleased) mode = Mode.None;
                return;
            }
            case Mode.Scrub: Seek(Snap(X2T(mx), null, false, false)); break;
            case Mode.MarkA:
                if (moved) { Undoable("mark"); P.Start = Math.Clamp(Snap(X2T(mx), null), 0, Math.Max(0, P.End - 0.01)); Changed(false); }
                break;
            case Mode.MarkB:
                if (moved) { Undoable("mark"); P.EndMark = Math.Max(P.Start + 0.01, Snap(X2T(mx), null)); Changed(false); }
                break;
            case Mode.Marquee:
                if (moved)
                {
                    var r = SKRect.Create(Math.Min(mx, T2X(mqT)), Math.Min(my, W2Y(mqY)), Math.Abs(mx - T2X(mqT)), Math.Abs(my - W2Y(mqY)));
                    foreach (var n in P.Nodes) n.Selected = baseSel.Contains(n) || NodeRect(n).IntersectsWith(r);
                }
                break;
            case Mode.Move: if (moved) DoMove(); break;
            case Mode.TrimL:
                if (moved)
                {
                    Undoable();
                    double d = Math.Clamp(Snap(X2T(mx) - grabOff, grab) - oPos, Math.Max(-oSrc / grab.Rate, -oPos), oLen - 0.005);
                    grab.Pos = oPos + d; grab.Len = oLen - d; grab.SrcStart = oSrc + d * grab.Rate; grab.Whole = false;
                    ClampFades(); Changed(true);
                }
                break;
            case Mode.TrimR:
                if (moved)
                {
                    Undoable();
                    grab.Len = Math.Clamp(Snap(X2T(mx) - grabOff, grab) - grab.Pos, 0.005, grab.MaxLen); grab.Whole = false;
                    ClampFades(); Changed(true);
                }
                break;
            case Mode.FadeIn:
                if (moved) { Undoable(); grab.FadeIn = Math.Clamp(X2T(mx) - grab.Pos, 0, grab.Len - grab.FadeOut); Changed(true); }
                break;
            case Mode.FadeOut:
                if (moved) { Undoable(); grab.FadeOut = Math.Clamp(grab.End - X2T(mx), 0, grab.Len - grab.FadeIn); Changed(true); }
                break;
        }
        if (mode != Mode.None) Anim.Busy = true;
        if (!ui.Released) return;

        // Button up: finish the gesture.
        if (!moved)
        {
            if (mode == Mode.Marquee) { if (!baseShift) foreach (var n in P.Nodes) n.Selected = false; Seek(Snap(X2T(mx), null, false, false)); }
            else if (mode == Mode.Move && !ctrl && !shift) { foreach (var n in P.Nodes) n.Selected = n == grab; }
        }
        snapLine = double.NaN;
        mode = Mode.None; grab = null;
    }

    void Undoable(string tag = null) { if (!pushed) { P.Push(tag); pushed = true; } }

    void ClampFades()
    {
        grab.FadeIn = Math.Min(grab.FadeIn, grab.Len / 2);
        grab.FadeOut = Math.Min(grab.FadeOut, grab.Len / 2);
    }

    void BeginLeft()
    {
        downX = mx; downY = my; moved = pushed = false; fly = false; velT = velY = 0;
        if (my <= RulerH)
        {
            float xa = T2X(P.Start), xb = T2X(P.End);
            bool nearA = Math.Abs(mx - xa) <= 9, nearB = Math.Abs(mx - xb) <= 9;
            if (nearA && (!nearB || Math.Abs(mx - xa) <= Math.Abs(mx - xb)))
            {
                if (ui.Double) { P.Push(); P.Start = 0; Changed(false); Toast("start marker reset"); return; }
                mode = Mode.MarkA; return;
            }
            if (nearB)
            {
                if (ui.Double) { P.Push(); P.EndMark = double.NaN; Changed(false); Toast("end marker follows the last node"); return; }
                mode = Mode.MarkB; return;
            }
            mode = Mode.Scrub;
            Seek(Snap(X2T(mx), null, false, false));
            return;
        }
        var n = NodeAt(mx, my);
        if (n == null)
        {
            mode = Mode.Marquee; mqT = X2T(mx); mqY = Y2W(my); baseShift = shift || ctrl;
            baseSel.Clear();
            if (baseShift) foreach (var s in P.Nodes) if (s.Selected) baseSel.Add(s);
            return;
        }
        if (ui.Double)
        {
            // Double click: put the markers around this node.
            P.Push(); P.Start = n.Pos; P.EndMark = n.End; Changed(false);
            Toast("markers set to this node");
            return;
        }
        if (ctrl || shift) { n.Selected = !n.Selected; if (!n.Selected) return; }
        else if (!n.Selected) { foreach (var s in P.Nodes) s.Selected = false; n.Selected = true; }
        // Bring to front so it draws and hit-tests above its neighbours.
        P.Nodes.Remove(n); P.Nodes.Add(n);

        mode = Zone(n, mx, my);
        grab = n; oPos = n.Pos; oLen = n.Len; oSrc = n.SrcStart;
        grabOff = mode == Mode.TrimR ? X2T(mx) - n.End : X2T(mx) - n.Pos;
        grabOffY = (float)Y2W(my) - n.Y;
        origs.Clear();
        foreach (var s in P.Nodes) if (s.Selected) origs.Add((s, s.Pos, s.Y));
    }

    void DoMove()
    {
        if (!pushed)
        {
            P.Push(); pushed = true;
            if (alt)
            {
                // Alt-drag leaves copies behind, like duplicating nodes in a graph editor.
                foreach (var (n, pos, y) in origs)
                {
                    var c = n.Clone(); c.Selected = false; c.Pos = pos; c.Y = y; c.LastPos = pos; c.LastY = y;
                    P.Nodes.Insert(0, c);
                }
            }
        }
        double np = X2T(mx) - grabOff;
        // Snap by either edge of the grabbed node.
        double s = Snap(np, null, true);
        if (s != np) np = s;
        else { double en = Snap(np + grab.Len, null, true); if (en != np + grab.Len) np = en - grab.Len; }
        double dT = Math.Max(np - oPos, -origs.Min(o => o.pos));
        float ny = (float)Y2W(my) - grabOffY;
        if (!shift) ny = MathF.Round(ny / RowSnap) * RowSnap;
        float oy = origs.First(o => o.n == grab).y, dY = ny - oy;
        foreach (var (n, pos, y) in origs) { n.Pos = pos + dT; n.Y = y + dY; }
        Changed(true);
    }

    // ---------- export ----------

    readonly record struct Key2(int Rev, double A, double B, string Ext, bool Norm, int Bits, int Kbps);
    Task<(string path, double took)> pre; Key2 preKey; CancellationTokenSource preCts;
    string lastPath; Key2 lastKey; double lastTook;
    float preDelay = -1;
    readonly string tmpDir = Path.Combine(Path.GetTempPath(), "Chop");

    string Ext => Cfg.I.Format == "MP3" && Writer.Mp3Available ? ".mp3" : ".wav";
    Key2 CurKey => new(P.Revision, P.Start, P.End, Ext, Cfg.I.Normalize, Cfg.I.WavBits, Cfg.I.Mp3Kbps);

    void SchedulePre() { preDelay = 0.15f; }

    void CancelPre()
    {
        if (pre == null) return;
        preCts.Cancel();
        var t = pre; pre = null;
        t.ContinueWith(x =>
        {
            if (x.Status == TaskStatus.RanToCompletion) try { File.Delete(x.Result.path); } catch { }
            else _ = x.Exception;
        });
    }

    /// <summary>Background render of start..end into a temp file, so dragging the result out has nothing left to do.</summary>
    void StartPre(bool force = false)
    {
        var key = CurKey;
        if (key.B - key.A < 0.005 || P.Nodes.Count == 0) { CancelPre(); return; }
        if (pre != null && preKey == key) return;
        if (lastPath != null && lastKey == key && File.Exists(lastPath)) return;
        CancelPre();
        if (!force && (loading.Count > 0 || key.B - key.A > 900)) return; // still decoding / huge ranges render on demand
        preCts = new CancellationTokenSource();
        var ct = preCts.Token;
        Directory.CreateDirectory(tmpDir);
        string tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + key.Ext);
        var job = Export.Prepare(P, key.A, key.B, key.Norm);
        preKey = key;
        pre = Task.Run(() => (tmp, job(tmp, ct)));
    }

    string ExportName()
    {
        var clips = P.Nodes.Select(n => n.Clip.Path).Distinct().ToList();
        if (clips.Count != 1) return "mix";
        string name = Path.GetFileNameWithoutExtension(clips[0]);
        bool whole = P.Nodes.Count == 1 && P.Nodes[0].Whole && P.Start <= P.Nodes[0].Pos + 1e-6 && P.End >= P.Nodes[0].End - 1e-6;
        if (!whole) name += "_cut";
        var rates = P.Nodes.Select(n => n.Rate).Distinct().ToList();
        if (rates.Count == 1 && Math.Abs(rates[0] - 1) > 1e-4) name += "_" + rates[0].ToString("0.##") + "x";
        var semis = P.Nodes.Select(n => n.Semis).Distinct().ToList();
        if (semis.Count == 1 && semis[0] != 0) name += "_" + semis[0].ToString("+0;-0") + "st";
        return name;
    }

    /// <summary>Renders start..end with everything applied into the export folder and returns the file path.</summary>
    public string ExportFile()
    {
        if (P.Nodes.Count == 0) return null;
        try
        {
            foreach (var c in loading.ToList()) c.LoadTask.Wait();
            UpdateFiles();
            var key = CurKey;
            if (key.B - key.A < 0.005) return null;
            if (lastPath != null && lastKey == key && File.Exists(lastPath)) return lastPath;
            StartPre(true);
            var (tmp, took) = pre.GetAwaiter().GetResult();
            pre = null;
            string dir = Cfg.I.ExportDir;
            Directory.CreateDirectory(dir);
            string name = ExportName();
            // Never overwrite an earlier export: a DAW may still reference it.
            string path = Path.Combine(dir, name + key.Ext);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, name + "_" + i + key.Ext);
            File.Move(tmp, path);
            lastPath = path; lastKey = key; lastTook = took;
            return path;
        }
        catch (Exception ex)
        {
            pre = null;
            Toast("export failed: " + (ex.InnerException ?? ex).Message);
            return null;
        }
    }

    string RenderStats()
    {
        double len = P.End - P.Start;
        return lastTook > 0 ? $"{Th.Time(len, 1)} rendered in {lastTook * 1000:0} ms · {len / lastTook:0}× realtime" : "";
    }

    void DragOut()
    {
        string path = ExportFile();
        if (path == null) return;
        Toast(RenderStats());
        Host?.DragFile(path);
    }

    void CopyOut()
    {
        string path = ExportFile();
        if (path == null) return;
        Host?.CopyFile(path);
        Toast("copied as a file · " + RenderStats());
    }

    void SaveAs()
    {
        string path = ExportFile();
        if (path == null) return;
        Host?.SaveAs(Path.GetFileName(path), dst =>
        {
            try { if (!string.Equals(dst, path, StringComparison.OrdinalIgnoreCase)) File.Copy(path, dst, true); }
            catch (Exception ex) { lock (Sync) Toast("save failed: " + ex.Message); }
        });
    }

    // ---------- updates ----------

    public void CheckUpdate(bool manual)
    {
        if (updateBusy) return;
        updateBusy = true; if (manual) updateStatus = "checking…";
        Task.Run(async () =>
        {
            try
            {
                var info = await Updater.Check();
                bool applied = false;
                if (info != null && Cfg.I.AutoInstall && Updater.CanSelfUpdate) { await Updater.Apply(info); applied = true; }
                lock (Sync)
                {
                    update = info; updateReady = applied;
                    updateStatus = info == null ? "up to date" : $"{info.Version} available";
                }
            }
            catch (Exception ex) { lock (Sync) updateStatus = manual ? "failed: " + ex.Message : ""; }
            updateBusy = false;
            Host?.Frame();
        });
    }

    void InstallUpdate()
    {
        if (update == null || updateBusy) return;
        if (!Updater.CanSelfUpdate) { Host?.Open(Updater.ReleasesPage); return; }
        updateBusy = true; updateStatus = "downloading…";
        Task.Run(async () =>
        {
            try
            {
                if (!updateReady) await Updater.Apply(update);
                Updater.Restart();
            }
            catch (Exception ex) { lock (Sync) { updateStatus = "failed: " + ex.Message; Toast("update failed: " + ex.Message); } }
            updateBusy = false;
            Host?.Frame();
        });
    }

    // ---------- test hooks ----------

    public bool Idle => loading.Count == 0 && pending.Count == 0;
    public string Stats => RenderStats();
    public void TestApply(Action<Node> f, bool structural) { foreach (var n in P.Nodes) n.Selected = true; ApplyNodes(null, f, structural); }
    public void Press(Key k, bool ctrl = false) { this.ctrl = ctrl; shift = alt = false; OnKey(k); this.ctrl = false; }
    public void OpenSettings() => settings = true;

    int cursorKind;

    void UpdateTitle()
    {
        int ck = 0;
        if (mode == Mode.Pan) ck = 3;
        else if (mode is Mode.TrimL or Mode.TrimR or Mode.MarkA or Mode.MarkB) ck = 1;
        else if (mode is Mode.FadeIn or Mode.FadeOut) ck = 2;
        else if (mode == Mode.None && !overUi && !settings && !help)
        {
            if (hoverZone is Mode.TrimL or Mode.TrimR) ck = 1;
            else if (hoverZone is Mode.FadeIn or Mode.FadeOut) ck = 2;
            else if (my <= RulerH && P.Nodes.Count > 0 && (Math.Abs(mx - T2X(P.Start)) <= 9 || Math.Abs(mx - T2X(P.End)) <= 9)) ck = 1;
        }
        if (ck != cursorKind) { cursorKind = ck; Host?.SetCursor(ck); }

        if (preDelay >= 0) { preDelay -= dt; if (preDelay < 0) StartPre(); else Anim.Busy = true; }
        string t = "Chop";
        if (P.Nodes.Count > 0)
        {
            t += $" — {P.Nodes.Count} node{(P.Nodes.Count == 1 ? "" : "s")} · {Th.Time(P.End - P.Start, 2)} · {P.Rate} Hz";
            if (loading.Count > 0)
            {
                double dec = loading.Sum(c => c.Rate > 0 ? c.Decoded / (double)c.Rate : 0), tot = Math.Max(0.001, loading.Sum(c => c.Seconds));
                t += $" · loading {Math.Min(99, (int)(dec * 100 / tot))}%";
            }
        }
        if (t != title) { title = t; Host?.Title(t); }
    }
}
