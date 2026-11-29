using System.Diagnostics;
using Avalonia.Input;
using SkiaSharp;

namespace Chop;

/// <summary>What the stage needs from the window it lives in. All calls may come from the render thread.</summary>
interface IHost
{
    void Frame();
    void Title(string s);
    void DragFiles(string[] paths);
    void CopyFiles(string[] paths);
    void PickFolder(Action<string> done);
    void PickFiles(Action<string[]> done);
    void SaveAs(string suggested, Action<string> done);
    void Open(string pathOrUrl);
    /// <summary>Shows the file selected in the system file manager.</summary>
    void Reveal(string path);
    void CopyText(string text);
    /// <summary>0 arrow, 1 resize horizontally, 2 hand, 3 move, 4 text, 5 resize diagonally, 6 resize vertically.</summary>
    void SetCursor(int kind);
    void ToggleFullscreen();
}

enum InKind { Move, Down, Up, Wheel, Key, Text, DragOver, Drop, DragLeave }

struct In
{
    public InKind Kind; public float X, Y, DX, DY; public int Button, Clicks; // button: 0 left, 1 right, 2 middle
    public bool Ctrl, Shift, Alt; public Key Key; public string[] Files; public string Text;
}

/// <summary>
/// The whole application surface, drawn with Skia: an infinite canvas navigated like a node editor (one
/// zoom for both axes). X is time, Y is free; whatever overlaps in time plays together. Audio files are
/// nodes, speed zones are nodes that bend the tempo of the whole project, images and videos are nodes
/// that just sit there. A glass dock at the bottom holds the transport; right-clicking a node opens its
/// controls above the dock. Input arrives as queued events and is consumed once per frame, so all state
/// lives on one thread (the caller holds Sync around Push and Frame).
/// </summary>
/// <summary>Per-section frame timings (benchmarks only; off costs one branch per mark).</summary>
static class Prof
{
    public static bool On;
    public static readonly Dictionary<string, double> Ms = new();
    static long t;
    public static void Begin() { if (On) t = Stopwatch.GetTimestamp(); }
    public static void Mark(string name)
    {
        if (!On) return;
        long n = Stopwatch.GetTimestamp();
        Ms[name] = Ms.GetValueOrDefault(name) + (n - t) * 1000.0 / Stopwatch.Frequency;
        t = n;
    }
}

sealed partial class Stage
{
    public readonly object Sync = new();

    // Work handed over from the UI thread, run at the start of the next frame (on the render thread, inside Sync).
    // The UI thread must never block while holding Sync: any wait there (file I/O, Parallel.For, even a lock inside
    // TimeZoneInfo) dispatches sent window messages, Avalonia's WndProc then waits for the compositor, and the
    // compositor is waiting for Sync in Frame: a deadlock, the window hangs as "not responding".
    readonly List<Action> later = new();
    public void Later(Action a) { lock (later) later.Add(a); Host?.Frame(); }
    void RunLater()
    {
        Action[] run;
        lock (later) { if (later.Count == 0) return; run = later.ToArray(); later.Clear(); }
        foreach (var a in run)
            try { a(); } catch (Exception ex) { Toast(ex.Message); }
    }
    public Project P = new();
    public IHost Host;
    public readonly Player Player = new();
    public bool TestMode;
    /// <summary>A name is being typed: the window must let key presses through as text.</summary>
    public volatile bool Editing;

    const float RulerH = 50, FlagH = 20, RowSnap = 36;
    /// <summary>World units per second of timeline: X and Y share one zoom, like any node editor.</summary>
    const double TS = 10;
    const double ZMin = 0.002, ZMax = 2000;
    readonly Ui ui = new();
    readonly Queue<In> queue = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    double lastTime; float dt, W, H, time;
    SKSurface frameSurf;   // the surface being drawn, for the glass panels' backdrop blur (may be null)

    // camera: seconds at the left edge, zoom (pixels per world unit), world y at the top
    double camT = -1, z = 6, camY = -60;
    double tgtZ = 6, anchorT, anchorWy; float anchorX, anchorY;
    bool fly; double flyT, flyY; float velT, velY;
    double pps => z * TS;

    // pointer
    float mx, my; bool lmb, rPressed, rReleased, mPressed, mReleased, ctrl, shift, alt;
    float wheel, wheelX;

    enum Mode { None, Pan, Marquee, Move, TrimL, TrimR, FadeIn, FadeOut, NodeHeight, Scrub, MarkA, MarkB, Note, CommentMove, CommentSize, ZoneMove, ZoneL, ZoneR, ZoneH, ZonePt, ZoneHandle, MediaMove, MediaSize, Range, ExDrag, ExNew, ZoneTop }
    Mode mode; int panButton; float downX, downY, panX, panY; bool moved, pushed, baseShift, rMoved;
    Node grab; double grabOff, oPos, oLen, oSrc; float grabOffY, oHgt;
    readonly List<(Node n, double pos, float y)> origs = new();
    readonly List<(SpeedZone z, double t0, float y)> zOrigs = new();
    readonly List<(MediaItem m, double t, float y)> mOrigs = new();
    readonly HashSet<Node> baseSel = new();
    double mqT, mqY, rangeT0;
    Node hover; Mode hoverZone; bool hoverMute;
    double snapLine = double.NaN; readonly Spring snapA = new(0, 500, 1), rangeDim = new(0, 400, 1);

    // notes on the timeline, comment frames
    Mark selMark, grabMark, hoverMark; Comment selComment, grabC, hoverC; bool hoverCSize;
    double cT0, cT1; float cY0, cY1;

    // speed zones and media
    SpeedZone grabZ, hoverZ; Mode hoverZMode;
    double zT0, zT1; float zH;
    MediaItem grabM, hoverM; Mode hoverMMode; double mT, mWt; float mY, mHw;
    readonly Dictionary<string, MediaAsset> assets = new(StringComparer.OrdinalIgnoreCase);

    // right-click controls, volume pop-up
    object ctx; object rTarget;
    bool volOpen;

    // inline text editing (rename a node, a note, a comment)
    object edit; string editText = ""; int caret; bool editAll; float editBlink;

    // playback
    double playFrom; bool wasPlaying; bool loop = Cfg.I.Loop;
    readonly Spring meterL = new(0, 400, 1), meterR = new(0, 400, 1);
    float peakHoldL, peakHoldR;
    readonly FftVisual fft = new();

    // files
    readonly List<(Clip c, double t, float y)> pending = new();
    readonly List<(Node n, float age)> ghosts = new();   // deleted nodes fading out
    string[] dragFiles; readonly List<(string name, double sec)> dragMeta = new(); float dragX, dragY; readonly Spring dragA = new(0, 400, 1);

    // panels
    bool settings, help; readonly Spring settingsA = new(0, 420, 0.85f), helpA = new(0, 420, 0.85f), emptyA = new(1, 200, 1);
    readonly List<(string text, float age)> toasts = new();
    string title = "";
    Updater.Info update; bool updateReady, updateBusy; volatile bool downloading; string updateStatus = "";

    /// <summary>Snapping is a setting (off by default); holding Shift while dragging inverts it.</summary>
    bool SnapOn => Cfg.I.Snap != shift;

    double X2T(float x) => camT + x / pps;
    float T2X(double t) => (float)((t - camT) * pps);
    double Y2W(float y) => camY + (y - RulerH) / z;
    float W2Y(double wy) => RulerH + (float)((wy - camY) * z);

    public void Push(In e) { lock (Sync) queue.Enqueue(e); Host?.Frame(); }
    public void Toast(string s) { toasts.Add((s, 0)); }

    // ---------- frame ----------

    /// <summary>Consume input, advance animations and draw. Returns true when another frame is needed.</summary>
    public bool Frame(SKCanvas c, float w, float h, GRContext gr = null, SKSurface surface = null)
    {
        lock (Sync)
        {
            double now = clock.Elapsed.TotalSeconds;
            dt = (float)Math.Clamp(now - lastTime, 0.0005, 0.05); lastTime = now; time += dt;
            W = w; H = h; frameSurf = surface;
            Anim.Busy = false;
            ui.C = c; ui.Dt = dt;

            Prof.Begin();
            RunLater();
            PumpInput();
            LayoutPanels();
            UpdateFiles(); Prof.Mark("files");
            UpdatePlayback();
            GraphInput();
            UpdateCamera(); Prof.Mark("input");

            c.Clear(Th.Bg);
            DrawGrid(); Prof.Mark("grid");
            DrawFft(gr); Prof.Mark("fft");
            DrawComments();
            DrawMedia();
            DrawZones(); Prof.Mark("zones/media");
            DrawNodes(); Prof.Mark("nodes");
            DrawOverlays(); Prof.Mark("overlays");
            DrawRuler(); Prof.Mark("ruler");
            DrawPanels(); Prof.Mark("panels");
            ui.EndFrame();
            UpdateTitle();
            AutoSaveTick();
            Editing = edit != null;
            if (edit != null) Anim.Busy = true; // the caret blinks
            frameSurf = null;
            return Anim.Busy || queue.Count > 0 || Player.Playing || fft.Active || pending.Count > 0 || toasts.Count > 0 || mode != Mode.None
                || P.Media.Any(m => m.Asset.Animated);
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
            if (e.Kind != InKind.Key && e.Kind != InKind.Text) { ctrl = e.Ctrl; shift = e.Shift; alt = e.Alt; }
            switch (e.Kind)
            {
                case InKind.Move: mx = e.X; my = e.Y; break;
                case InKind.Down:
                    mx = e.X; my = e.Y; edge = true;
                    if (edit != null && !EditBoxHit(e.X, e.Y)) CommitEdit();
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
                case InKind.Text: TypeText(e.Text); break;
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
        // Only the first files get a preview card (probed in parallel); the rest are counted.
        var head = e.Files.Take(48).ToArray();
        var secs = new double[head.Length];
        Parallel.For(0, head.Length, i => secs[i] = MediaAsset.IsMedia(head[i]) ? -1 : Probe.Read(head[i])?.Seconds ?? 0);
        for (int i = 0; i < head.Length; i++) dragMeta.Add((Path.GetFileName(head[i]), secs[i]));
        if (e.Files.Length > head.Length) dragMeta.Add(($"+ {e.Files.Length - head.Length} more files", 0));
    }

    /// <summary>Files land in a row one after another; with Shift they stack into a column and play together.</summary>
    public void DropFiles(string[] files, float x, float y, bool column)
    {
        if (files == null || files.Length == 0) return;
        // A project file opens in place of the canvas; anything dropped with it is added on top.
        if (files.FirstOrDefault(ProjectFile.Is) is string proj)
        {
            OpenProject(proj);
            files = files.Where(f => !ProjectFile.Is(f)).ToArray();
            if (files.Length == 0) return;
        }
        P.Push();
        ClearSelection();
        bool first = P.Nodes.Count == 0 && P.Media.Count == 0;
        double t = first && !TestMode ? 0 : Math.Max(0, Snap(X2T(x), null));
        float wy = (float)(Math.Round((Y2W(Math.Max(y, RulerH)) - Node.H / 2) / RowSnap) * RowSnap);
        if (first && !TestMode) wy = 0;
        // Headers of every audio file at once, in parallel: nothing is decoded here.
        var audio = files.Where(f => !MediaAsset.IsMedia(f)).ToArray();
        var clips = Clip.CreateMany(audio);
        int ci = 0;
        foreach (string f in files)
        {
            if (MediaAsset.IsMedia(f))
            {
                var m = AddMedia(f, t, wy);
                if (column) wy += m.Hw + 12; else t += m.Wt;
                continue;
            }
            var c = clips[ci++];
            // The project runs at the rate of its first clip, so a plain cut stays bit-exact.
            if (P.Nodes.Count == 0 && c.Rate > 0) P.Rate = c.Rate;
            if (c.Seconds > 0)
            {
                AddNode(c, t, wy);
                if (column) wy += Node.H + 12; else t += c.Seconds;
            }
            else
            {
                pending.Add((c, t, wy)); // unknown container: placed as soon as a decode pass knows the length
                c.Need(Clip.Peaks, 1);
                if (column) wy += Node.H + 12;
            }
        }
        if (first) FrameAll(false);
        snapLine = double.NaN;
        Changed(true);
    }

    Node AddNode(Clip c, double t, float wy)
    {
        var n = new Node { Clip = c, Pos = t, Y = wy, Len = c.Seconds, Whole = true, Selected = true, LastPos = t, LastY = wy };
        n.Pop.Snap(0.55f); n.Pop.T = 1;
        P.Nodes.Add(n);
        return n;
    }

    MediaItem AddMedia(string path, double t, float wy)
    {
        if (!assets.TryGetValue(path, out var a)) assets[path] = a = MediaAsset.Create(path);
        var m = new MediaItem { Asset = a, T = t, Y = wy, Hw = 220, Selected = true };
        m.Wt = m.Hw * Aspect(a) / TS;
        m.Sized = a.Ready && a.Width > 0;
        m.Pop.Snap(0.55f); m.Pop.T = 1;
        P.Media.Add(m);
        return m;
    }

    static double Aspect(MediaAsset a) => a.Width > 0 && a.Height > 0 ? a.Width / (double)a.Height : 16 / 9.0;

    int clipEpoch = -1; double prefetchAt;

    void UpdateFiles()
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var (c, t, y) = pending[i];
            if (c.Loading) continue;
            pending.RemoveAt(i);
            if (c.Error == null && c.Seconds > 0) { if (P.Nodes.Count == 0 && c.Rate > 0) P.Rate = c.Rate; AddNode(c, t, y); Changed(true); }
            else Toast($"can't open {c.Name}: {c.Error ?? "no audio"}");
        }
        // Some clip gained samples, finished or failed: refit, drop the broken ones, hand the mixer the new state.
        int ep = Volatile.Read(ref Clip.Epoch);
        if (ep != clipEpoch)
        {
            clipEpoch = ep;
            HashSet<Clip> bad = null;
            foreach (var n in P.Nodes)
            {
                var c = n.Clip;
                if (c.Missing) continue; // kept with its saved length until the file is back
                if (c.Error != null && !c.Ready && !c.HasPeaks) (bad ??= new()).Add(c);
                else if (!c.Loading && (c.PcmComplete || c.HasPeaks)) n.FitLen(); // header lengths can be estimates
            }
            if (bad != null)
            {
                foreach (var c in bad) Toast($"can't open {c.Name}: {c.Error}");
                P.Nodes.RemoveAll(n => bad.Contains(n.Clip));
            }
            Changed(true);
        }
        // Samples for what is about to play: a window around the playhead (and the loop start), most urgent first.
        if (time - prefetchAt > 0.1)
        {
            prefetchAt = time;
            double a = P.Cursor - 1, b = P.Cursor + (Player.Playing ? 20 : 8);
            foreach (var n in P.Nodes)
                if (n.End > a && n.Pos < b) n.Clip.Need(Clip.Pcm | Clip.Peaks, 0);
            if (loop && Player.Playing)
                foreach (var n in P.Nodes)
                    if (n.End > P.Start && n.Pos < P.Start + 8) n.Clip.Need(Clip.Pcm | Clip.Peaks, 0);
        }
        // Decoding in the background doesn't keep the frames coming: a finished clip wakes the window (Clip.Changed),
        // and only cards that are visibly loading animate (their shimmer sets Busy).
        Clip.Changed ??= () => Host?.Frame();

        // Media: apply the real aspect ratio once known; pause decoders of media that left the canvas (undo, delete).
        foreach (var m in P.Media)
        {
            if (!m.Sized && m.Asset.Ready && m.Asset.Width > 0) { m.Wt = m.Hw * Aspect(m.Asset) / TS; m.Sized = true; }
            if (m.Asset.Loading) Anim.Busy = true;
            if (m.Asset.Error != null && !m.Sized) { Toast($"can't open {m.Asset.Name}: {m.Asset.Error}"); m.Sized = true; }
        }
        foreach (var a in assets.Values) a.SetActive(P.Media.Any(m => m.Asset == a));
    }

    // ---------- model changes ----------

    void Changed(bool structural)
    {
        P.Touch();
        if (structural) Player.Reload(PlayProject());
        ApplyRange();
        SchedulePre();
    }

    List<Node> Selected => P.Nodes.Where(n => n.Selected).ToList();

    void ClearSelection()
    {
        foreach (var n in P.Nodes) n.Selected = false;
        foreach (var q in P.Zones) q.Selected = false;
        foreach (var m in P.Media) m.Selected = false;
        selMark = null; selComment = null; edIdx = -1;
    }

    static void SplitNode(Project p, Node a, double t)
    {
        double d = t - a.Pos;
        var b = a.Clone();
        b.SrcStart = a.SrcAt(d);
        b.Pos = t; b.Len = a.End - t; b.LastPos = b.Pos;
        b.FadeIn = Math.Min(0.005, b.Len / 2); b.FadeOut = Math.Min(a.FadeOut, b.Len / 2);
        a.Len = d;
        a.FadeOut = Math.Min(0.005, a.Len / 2); a.FadeIn = Math.Min(a.FadeIn, a.Len / 2);
        a.Whole = b.Whole = false;
        b.Pop.Snap(0.94f); b.Pop.T = 1; a.Pop.Snap(0.96f); a.Pop.T = 1;
        p.Nodes.Insert(p.Nodes.IndexOf(a) + 1, b);
    }

    /// <summary>Cut the node under the mouse where the mouse is; otherwise cut at the playhead.</summary>
    void Split(bool atMouse, Node only = null)
    {
        var target = atMouse && !overUi && my > RulerH && mode == Mode.None ? NodeAt(mx, my) : null;
        if (target != null)
        {
            double tm = Snap(X2T(mx), target);
            snapLine = double.NaN;
            if (tm <= target.Pos + 1e-4 || tm >= target.End - 1e-4) tm = X2T(mx);
            if (tm <= target.Pos + 1e-4 || tm >= target.End - 1e-4) return;
            P.Push();
            SplitNode(P, target, tm);
            Changed(true);
            return;
        }
        double t = P.Cursor;
        bool anySel = P.Nodes.Any(n => n.Selected && t > n.Pos + 1e-6 && t < n.End - 1e-6);
        bool done = false;
        foreach (var a in P.Nodes.ToList())
        {
            if (t <= a.Pos + 1e-6 || t >= a.End - 1e-6) continue;
            if (only != null ? a != only : anySel && !a.Selected) continue;
            if (!done) { P.Push(); done = true; }
            SplitNode(P, a, t);
        }
        if (done) Changed(true); else Toast("point at a node (or put the playhead over one) to split it");
    }

    void DeleteSelected()
    {
        if (selMark != null) { P.Push(); P.Marks.Remove(selMark); selMark = null; P.Touch(); return; }
        if (selComment != null) { P.Push(); P.Comments.Remove(selComment); selComment = null; P.Touch(); return; }
        if (edPts != null && edIdx >= 0 && edIdx < edPts.Count && ctx != null)
        {
            // A selected curve point in the open panel goes first.
            P.Push(); edPts.RemoveAt(edIdx); if (edPts.Count < 2) edPts.Clear(); else Bez.Smooth(edPts); edIdx = -1; Changed(true); return;
        }
        var sel = Selected;
        var zs = P.Zones.Where(q => q.Selected).ToList();
        var ms = P.Media.Where(q => q.Selected).ToList();
        if (sel.Count == 0 && zs.Count == 0 && ms.Count == 0) return;
        P.Push();
        foreach (var n in sel) { ghosts.Add((n, 0)); P.Nodes.Remove(n); }
        foreach (var q in zs) P.Zones.Remove(q);
        foreach (var q in ms) P.Media.Remove(q);
        if (ctx is Node cn && sel.Contains(cn) || ctx is SpeedZone cz && zs.Contains(cz)) ctx = null;
        edIdx = -1;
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
        if (ctx is Node) ctx = P.Nodes[^1];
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

    // ---------- notes, comments, zones ----------

    void AddMark()
    {
        P.Push();
        var m = new Mark { T = Math.Max(0, P.Cursor), Hue = P.Marks.Count % Th.Hues.Length };
        P.Marks.Add(m);
        P.Marks.Sort((a, b) => a.T.CompareTo(b.T));
        ClearSelection(); selMark = m;
        P.Touch();
        BeginEdit(m, "");
    }

    void AddComment()
    {
        P.Push();
        var sel = Selected;
        var c = new Comment { Hue = (P.Comments.Count + 2) % Th.Hues.Length };
        if (sel.Count > 0)
        {
            c.T0 = sel.Min(n => n.Pos) - 14 / pps; c.T1 = sel.Max(n => n.End) + 14 / pps;
            c.Y0 = sel.Min(n => n.Y) - (float)(40 / z); c.Y1 = sel.Max(n => n.Bottom) + (float)(14 / z);
        }
        else
        {
            bool inGraph = my > RulerH && !overUi;
            double t = X2T(inGraph ? mx : W / 2 - 180);
            float wy = MathF.Round((float)Y2W(inGraph ? my : H / 2 - 100) / RowSnap) * RowSnap;
            c.T0 = t; c.T1 = t + 360 / pps; c.Y0 = wy; c.Y1 = wy + (float)(216 / z);
        }
        P.Comments.Add(c);
        ClearSelection(); selComment = c;
        P.Touch();
        BeginEdit(c, c.Text);
    }

    /// <summary>A speed zone dropped from the dock: centred on the pointer, 8 seconds (or what fits the view).</summary>
    void AddZoneAt(float x, float y)
    {
        double len = Math.Clamp(240 / pps, 0.5, 60);
        P.Push();
        var zn = new SpeedZone { T0 = Math.Max(0, X2T(x) - len / 2), Y = (float)Y2W(y) - 75 };
        zn.T1 = zn.T0 + len;
        if (SnapOn) zn.Y = MathF.Round(zn.Y / RowSnap) * RowSnap;
        zn.Pts.Add(new ZPt(0, 0)); zn.Pts.Add(new ZPt(1, 0)); zn.Smooth();
        zn.Pop.Snap(0.6f); zn.Pop.T = 1;
        P.Zones.Add(zn);
        ClearSelection(); zn.Selected = true;
        Changed(true);
        OpenCtx(zn);
    }

    /// <summary>A speed zone over the selected nodes' time range (or 8 s from the playhead), placed under them.</summary>
    public void AddZone()
    {
        P.Push();
        var sel = Selected;
        double t0, t1; float y;
        if (sel.Count > 0) { t0 = sel.Min(n => n.Pos); t1 = sel.Max(n => n.End); y = sel.Max(n => n.Bottom) + 24; }
        else
        {
            t0 = Math.Max(0, P.Cursor); t1 = t0 + 8;
            y = P.Nodes.Count > 0 ? P.Nodes.Max(n => n.Bottom) + 24 : 0;
        }
        y = MathF.Ceiling(y / RowSnap) * RowSnap;
        var zn = new SpeedZone { T0 = t0, T1 = t1, Y = y };
        zn.Pts.Add(new ZPt(0, 0)); zn.Pts.Add(new ZPt(1, 0));
        zn.Smooth();
        zn.Pop.Snap(0.6f); zn.Pop.T = 1;
        P.Zones.Add(zn);
        ClearSelection(); zn.Selected = true;
        Changed(true);
        OpenCtx(zn);
    }

    void FlattenZone(SpeedZone q)
    {
        P.Push();
        q.Pts.Clear(); q.Pts.Add(new ZPt(0, 0)); q.Pts.Add(new ZPt(1, 0)); q.Smooth();
        edIdx = -1;
        Changed(true);
    }

    // ---------- text editing ----------

    void BeginEdit(object target, string text)
    {
        edit = target; editText = text ?? ""; caret = editText.Length; editAll = editText.Length > 0; editBlink = 0;
        Editing = true;
    }

    /// <summary>The click lands in the box being typed into (the control panel's name field): keep editing.</summary>
    bool EditBoxHit(float x, float y) => edit is Node && ctx == edit && ctxNameRect.Contains(x, y);

    void CommitEdit()
    {
        var t = edit; string s = editText.Trim();
        edit = null;
        switch (t)
        {
            case Node n:
                string label = s == "" || s == n.Clip.Name ? null : s;
                if (label != n.Label) { P.Push(); n.Label = label; P.Touch(); }
                break;
            case Mark m:
                if (s != m.Text) { P.Push("marktext"); m.Text = s; P.Touch(); }
                break;
            case SpeedZone q:
                if (s != "" && s != q.Name) { P.Push(); q.Name = s; P.Touch(); }
                break;
            case Comment c:
                if (s == "") s = "Comment";
                if (s != c.Text) { P.Push(); c.Text = s; P.Touch(); }
                break;
        }
    }

    void TypeText(string s)
    {
        if (edit == null || string.IsNullOrEmpty(s)) return;
        var clean = new string(s.Where(ch => ch >= ' ' && ch != 127).ToArray());
        if (clean.Length == 0) return;
        if (editAll) { editText = ""; caret = 0; editAll = false; }
        if (editText.Length + clean.Length > 80) return;
        editText = editText.Insert(caret, clean); caret += clean.Length; editBlink = 0;
    }

    void EditKey(Key k)
    {
        editBlink = 0;
        switch (k)
        {
            case Key.Enter: CommitEdit(); break;
            case Key.Escape: edit = null; break;
            case Key.Back:
                if (editAll) { editText = ""; caret = 0; editAll = false; }
                else if (caret > 0) { editText = editText.Remove(caret - 1, 1); caret--; }
                break;
            case Key.Delete:
                if (editAll) { editText = ""; caret = 0; editAll = false; }
                else if (caret < editText.Length) editText = editText.Remove(caret, 1);
                break;
            case Key.Left: caret = editAll ? 0 : Math.Max(0, caret - 1); editAll = false; break;
            case Key.Right: caret = editAll ? editText.Length : Math.Min(editText.Length, caret + 1); editAll = false; break;
            case Key.Home: caret = 0; editAll = false; break;
            case Key.End: caret = editText.Length; editAll = false; break;
            case Key.A when ctrl: editAll = editText.Length > 0; break;
        }
    }

    void Rename()
    {
        if (selMark != null) { BeginEdit(selMark, selMark.Text); return; }
        if (selComment != null) { BeginEdit(selComment, selComment.Text); return; }
        var n = Selected.FirstOrDefault();
        if (n != null) { SwitchCtx(n); BeginEdit(n, n.Name); }
    }

    // ---------- keys ----------

    void OnKey(Key k)
    {
        if (edit != null) { EditKey(k); return; }
        if (settings || help) { if (k == Key.Escape || k == Key.F1) settings = help = false; return; }
        switch (k)
        {
            case Key.Space: TogglePlay(); break;
            case Key.S when ctrl && alt: SaveAs(); break;
            case Key.S when ctrl: SaveProject(shift); break;
            case Key.N when ctrl: NewProject(); break;
            case Key.S: Split(true); break;
            case Key.Delete: case Key.Back: DeleteSelected(); break;
            case Key.Z when ctrl && shift: case Key.Y when ctrl: if (P.Redo()) AfterUndo(); break;
            case Key.Z when ctrl: if (P.Undo()) AfterUndo(); break;
            case Key.Z: AddZone(); break;
            case Key.D when ctrl: Duplicate(); break;
            case Key.A when ctrl: foreach (var n in P.Nodes) n.Selected = true; selMark = null; selComment = null; break;
            case Key.C when ctrl && shift: CopyPaths(); break;
            case Key.C when ctrl: CopyOut(); break;
            case Key.C: AddComment(); break;
            case Key.E when ctrl && shift: ExportAll(); break;
            case Key.E when ctrl:
                // Shows the last export selected when there is one, otherwise just the folder.
                if (lastPath != null && File.Exists(lastPath)) Host?.Reveal(lastPath);
                else { Directory.CreateDirectory(Cfg.I.ExportDir); Host?.Open(Cfg.I.ExportDir); }
                break;
            case Key.R when ctrl: RevealSelected(); break;
            case Key.E: AddExportZone(); break;
            case Key.R: RangeToSelection(); break;
            case Key.O when ctrl: OpenFiles(); break;
            case Key.Escape: if (ctx != null || volOpen) { ctx = null; volOpen = false; } else ClearSelection(); break;
            case Key.OemOpenBrackets: case Key.I: SetStart(P.Cursor); break;
            case Key.OemCloseBrackets: case Key.O: SetEnd(P.Cursor); break;
            case Key.Home: Seek(P.Start); break;
            case Key.End: Seek(P.End); break;
            case Key.F: FrameAll(Selected.Count > 0); break;
            case Key.L: ToggleLoop(); break;
            case Key.M when ctrl: ApplyNodes(null, n => n.Mute = !n.Mute, false); break;
            case Key.M: AddMark(); break;
            case Key.F2: Rename(); break;
            case Key.F11: Host?.ToggleFullscreen(); break;
            case Key.F1: help = true; break;
        }
    }

    void OpenFiles() => Host?.PickFiles(f => Later(() => DropFiles(f, T2X(P.ContentEnd), W2Y(Node.H / 2), false)));
    void ToggleLoop() { loop = !loop; Cfg.I.Loop = loop; Cfg.I.Save(); ApplyRange(); }

    void AfterUndo()
    {
        selMark = null; selComment = null; edIdx = -1;
        if (ctx is Node n && !P.Nodes.Contains(n) || ctx is SpeedZone q && !P.Zones.Contains(q)) ctx = null;
        Changed(true);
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

    void SetRange(double a, double b, bool toast)
    {
        if (b - a < 0.01) return;
        P.Push("mark");
        P.Start = Math.Max(0, a); P.EndMark = b;
        Changed(false);
        if (!Player.Playing) Seek(P.Start);
        if (toast) Toast("export range " + Th.Time(b - a, 2));
    }

    void RangeAll()
    {
        if (P.Nodes.Count == 0) return;
        P.Push("mark"); P.Start = 0; P.EndMark = double.NaN; Changed(false);
        Toast("export range: everything");
    }

    /// <summary>R: the export range hugs whatever is selected (nodes, zones, pictures); with nothing selected, everything.</summary>
    void RangeToSelection()
    {
        double a = double.MaxValue, b = double.MinValue;
        foreach (var n in P.Nodes) if (n.Selected) { a = Math.Min(a, n.Pos); b = Math.Max(b, n.End); }
        foreach (var q in P.Zones) if (q.Selected) { a = Math.Min(a, q.T0); b = Math.Max(b, q.T1); }
        foreach (var m in P.Media) if (m.Selected) { a = Math.Min(a, m.T); b = Math.Max(b, m.T + m.Wt); }
        if (a > b) { if (P.Nodes.Count > 0) SetRange(0, P.ContentEnd, true); return; }
        SetRange(a, b, true);
    }

    /// <summary>Source files of what the panel shows, or of the selection.</summary>
    List<string> FocusPaths()
    {
        var list = new List<string>();
        if (ctx is Node cn) list.Add(cn.Clip.Path);
        foreach (var n in P.Nodes) if (n.Selected) list.Add(n.Clip.Path);
        foreach (var m in P.Media) if (m.Selected) list.Add(m.Asset.Path);
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string FileManager => OperatingSystem.IsWindows() ? "Explorer" : OperatingSystem.IsMacOS() ? "Finder" : "the file manager";

    void RevealFile(string p)
    {
        if (p == null) return;
        if (!File.Exists(p)) { Toast("the file is gone: " + p); return; }
        Host?.Reveal(p);
    }

    void OpenFile(string p)
    {
        if (p == null) return;
        if (!File.Exists(p)) { Toast("the file is gone: " + p); return; }
        Host?.Open(p);
    }

    /// <summary>Ctrl+R: the selected node's file in Explorer; with nothing selected, the last export.</summary>
    void RevealSelected()
    {
        var ps = FocusPaths();
        if (ps.Count > 0) RevealFile(ps[0]);
        else if (lastPath != null && File.Exists(lastPath)) Host?.Reveal(lastPath);
        else Toast("select a node to show its file");
    }

    void CopyPaths()
    {
        var ps = FocusPaths();
        if (ps.Count == 0 && lastPath != null) ps.Add(lastPath);
        if (ps.Count == 0) return;
        Host?.CopyText(string.Join(Environment.NewLine, ps));
        Toast(ps.Count == 1 ? "copied the path" : $"copied {ps.Count} paths");
    }

    // ---------- playback ----------

    void Seek(double t)
    {
        P.Cursor = Math.Max(0, t);
        if (Player.Playing) { Player.Seek(P.Cursor); playFrom = P.Cursor; }
    }

    public void TogglePlay()
    {
        if (Player.Playing) { Player.Stop(); P.Cursor = playFrom; soloZ = null; return; }
        soloZ = null;
        if (P.Nodes.Count == 0) return;
        double a = P.Start, b = P.End, from = P.Cursor;
        if (b - a < 0.01) return;
        if (from < a - 1e-6 || from >= b - 0.01) from = a;
        playFrom = from;
        foreach (var n in P.Nodes) if (n.End > from && n.Pos < from + 20) n.Clip.Need(Clip.Pcm | Clip.Peaks, 0);
        CancelPre(); // a background render would fight the audio thread for the CPU
        Player.SetMonitor(Db.Gain(Cfg.I.MonitorDb));
        Player.Play(P, from, b, loop ? a : -1, loop ? b : -1);
    }

    void ApplyRange()
    {
        if (soloZ != null && Player.Playing) Player.SetRange(soloZ.T1, loop ? soloZ.T0 : -1, loop ? soloZ.T1 : -1);
        else Player.SetRange(P.End, loop ? P.Start : -1, loop ? P.End : -1);
    }

    void UpdatePlayback()
    {
        bool playing = Player.Playing;
        if (playing) { P.Cursor = Player.Pos; Anim.Busy = true; }
        else if (wasPlaying) { Player.Stop(); P.Cursor = playFrom; soloZ = null; SchedulePre(); } // ran into the end marker
        wasPlaying = playing;
        fft.Update(Player, dt, Cfg.I.BackgroundFft, playing ? ActiveTrackColor() : null);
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
        double a = double.MaxValue, b = double.MinValue, y0 = double.MaxValue, y1 = double.MinValue;
        void Box(double t0, double t1, double w0, double w1) { a = Math.Min(a, t0); b = Math.Max(b, t1); y0 = Math.Min(y0, w0); y1 = Math.Max(y1, w1); }
        foreach (var n in ns) Box(n.Pos, n.End, n.Y, n.Bottom);
        if (!selectionOnly)
        {
            foreach (var q in P.Zones) Box(q.T0, q.T1, q.Y, q.Bottom);
            foreach (var m in P.Media) Box(m.T, m.T + m.Wt, m.Y, m.Y + m.Hw);
            foreach (var c in P.Comments) Box(c.T0, c.T1, c.Y0, c.Y1);
        }
        if (a > b) { flyT = -1; tgtZ = 6; flyY = -60; fly = true; return; }
        float w = Math.Max(200, W - 140), h = Math.Max(120, H - RulerH - DockSpace - 40);
        // One zoom for both axes: fit whichever direction is tighter.
        tgtZ = Math.Clamp(Math.Min(w / Math.Max(0.05 * TS, (b - a) * TS), h / Math.Max(Node.H, y1 - y0)), ZMin, ZMax);
        double tp = tgtZ * TS;
        flyT = (a + b) / 2 - W / 2 / tp;
        flyY = (y0 + y1) / 2 - (H - RulerH - DockSpace) / 2 / tgtZ;
        fly = true;
        if (W <= 0) { z = tgtZ; camT = a - 70 / tp; camY = y0 - 60 / tgtZ; fly = false; } // first layout: no animation
    }

    void UpdateCamera()
    {
        if (fly)
        {
            z = Math.Exp(Anim.To(Math.Log(z), Math.Log(tgtZ), 9, dt, 1e-4));
            camT = Anim.To(camT, flyT, 9, dt, 0.2 / pps);
            camY = Anim.To(camY, flyY, 9, dt, 0.2 / z);
            if (Math.Abs(Math.Log(z / tgtZ)) < 1e-3 && Math.Abs(camT - flyT) * pps < 0.5 && Math.Abs(camY - flyY) * z < 0.5) { fly = false; z = tgtZ; camT = flyT; camY = flyY; }
            return;
        }
        // Zoom eases towards its target while keeping the point under the cursor fixed, on both axes at once.
        if (Math.Abs(Math.Log(z / tgtZ)) > 1e-4)
        {
            z = Math.Exp(Anim.To(Math.Log(z), Math.Log(tgtZ), 20, dt, 1e-5));
            camT = anchorT - anchorX / pps;
            camY = anchorWy - (anchorY - RulerH) / z;
        }
        else z = tgtZ;
        // Inertia after a pan.
        if (mode != Mode.Pan && (Math.Abs(velT) > 2 || Math.Abs(velY) > 2))
        {
            camT -= velT * dt / pps; camY -= velY * dt / z;
            float k = MathF.Exp(-7 * dt);
            velT *= k; velY *= k;
            Anim.Busy = true;
        }
    }

    void Zoom(float steps, float atX, float atY)
    {
        fly = false;
        anchorX = atX; anchorT = X2T(atX);
        anchorY = atY; anchorWy = Y2W(atY);
        tgtZ = Math.Clamp(tgtZ * Math.Pow(1.2, steps), ZMin, ZMax);
    }

    // ---------- snapping ----------

    double Snap(double t, Node skip, bool skipSelected = false, bool cursor = true)
    {
        snapLine = double.NaN;
        if (!SnapOn) return t;
        double best = t, bd = 9 / pps;
        void Try(double c) { double d = Math.Abs(c - t); if (d < bd) { bd = d; best = c; } }
        Try(0);
        if (mode is not (Mode.MarkA or Mode.Range)) Try(P.Start);
        if (mode is not (Mode.MarkB or Mode.Range)) Try(P.End);
        if (cursor && !Player.Playing) Try(P.Cursor);
        foreach (var m in P.Marks) if (m != grabMark) Try(m.T);
        foreach (var n in P.Nodes)
        {
            if (n == skip || (skipSelected && n.Selected)) continue;
            Try(n.Pos); Try(n.End);
        }
        foreach (var q in P.Zones) if (q != grabZ) { Try(q.T0); Try(q.T1); }
        if (best != t) snapLine = best;
        return best;
    }

    // ---------- hit testing ----------

    SKRect NodeRect(Node n)
    {
        float x = T2X(n.Pos + n.Vx.X), y = W2Y(n.Y + n.Vy.X);
        return new SKRect(x, y, x + Math.Max(2, (float)(n.Len * pps)), y + Math.Max(3, n.Hgt * (float)z));
    }

    SKRect ZoneRect(SpeedZone q) { float x0 = T2X(q.T0), y0 = W2Y(q.Y); return new(x0, y0, Math.Max(x0 + 4, T2X(q.T1)), y0 + Math.Max(4, q.Hgt * (float)z)); }
    SKRect MediaRect(MediaItem m) { float x0 = T2X(m.T), y0 = W2Y(m.Y); return new(x0, y0, x0 + Math.Max(4, (float)(m.Wt * pps)), y0 + Math.Max(4, m.Hw * (float)z)); }

    static float HeaderH(SKRect r) => Math.Clamp(r.Height * 0.26f, 0, 22);

    /// <summary>The mute chip in the node's header; empty when the node is too small to show it.</summary>
    SKRect MuteRect(SKRect r)
    {
        float hh = HeaderH(r);
        if (r.Width < 92 || hh < 14) return SKRect.Empty;
        float right = Math.Min(r.Right, W) - 13;
        if (right - 22 < Math.Max(r.Left, 0) + 30) return SKRect.Empty;
        return new SKRect(right - 22, r.Top + (hh - 15) / 2, right, r.Top + (hh + 15) / 2);
    }

    Node NodeAt(float x, float y)
    {
        for (int i = P.Nodes.Count - 1; i >= 0; i--)
        {
            var r = NodeRect(P.Nodes[i]); r.Inflate(3, 3);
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
        if (r.Height > 26 && y >= r.Bottom - 6) return Mode.NodeHeight;
        return Mode.Move;
    }

    SpeedZone ZoneAt(float x, float y)
    {
        for (int i = P.Zones.Count - 1; i >= 0; i--)
        {
            var q = P.Zones[i];
            var r = ZoneRect(q); r.Inflate(3, 3);
            if (!r.Contains(x, y)) continue;
            // An export frame is grabbed by its edges (and its tab); inside it is plain canvas.
            if (q.Export) { var inner = ZoneRect(q); inner.Inflate(-6, -6); if (inner.Contains(x, y)) continue; }
            return q;
        }
        return null;
    }

    /// <summary>What a press on a zone does: edges resize, the bottom sets its height, anywhere else drags it. Its curve is edited in its panel (right click).</summary>
    Mode ZoneMode(SpeedZone q, float x, float y)
    {
        var r = ZoneRect(q);
        float edge = Math.Min(7, r.Width / 3);
        if (x - r.Left <= edge) return Mode.ZoneL;
        if (r.Right - x <= edge) return Mode.ZoneR;
        if (q.Export) return y - r.Top <= 7 ? Mode.ZoneTop : Mode.ZoneH;
        if (r.Height > 26 && y >= r.Bottom - 6) return Mode.ZoneH;
        return Mode.ZoneMove;
    }

    // Curve space inside a zone: u 0..1 left to right, v -1..1 bottom to top (0.5x .. 2x).
    static (float top, float bot) CurveBand(SKRect r) => (r.Top + HeaderH(r) + 9, r.Bottom - 10);
    static SKPoint CurvePos(SKRect r, double u, double v) { var (t, b) = CurveBand(r); return new SKPoint(r.Left + (float)(u * r.Width), (t + b) / 2 - (float)(v / SpeedZone.MaxV) * (b - t) / 2); }
    static (double u, double v) CurveAt(SKRect r, float x, float y)
    {
        var (t, b) = CurveBand(r);
        return (Math.Clamp((x - r.Left) / Math.Max(1, r.Width), 0, 1), Math.Clamp(((t + b) / 2 - y) / Math.Max(1, (b - t) / 2) * SpeedZone.MaxV, SpeedZone.MinV, SpeedZone.MaxV));
    }

    MediaItem MediaAt(float x, float y)
    {
        for (int i = P.Media.Count - 1; i >= 0; i--)
        {
            var r = MediaRect(P.Media[i]); r.Inflate(3, 3);
            if (r.Contains(x, y)) return P.Media[i];
        }
        return null;
    }

    SKRect MarkRect(Mark m)
    {
        float x = T2X(m.T);
        string s = edit == m ? editText : m.Text;
        float w = s == "" && edit != m ? 14 : Math.Min(220, ui.Measure(s, 10.5f, true) + 16);
        return new SKRect(x, 2, x + Math.Max(14, w), FlagH - 2);
    }

    Mark MarkAt(float x, float y)
    {
        if (y > FlagH) return null;
        for (int i = P.Marks.Count - 1; i >= 0; i--)
        {
            var r = MarkRect(P.Marks[i]); r.Inflate(3, 2);
            if (r.Contains(x, y)) return P.Marks[i];
        }
        return null;
    }

    SKRect CommentRect(Comment c) => new(T2X(c.T0), W2Y(c.Y0), T2X(c.T1), W2Y(c.Y1));
    float CommentTitleH => (float)Math.Clamp(34 * z / 6, 14, 24);

    /// <summary>A comment is grabbed by its title bar or its bottom-right corner; its body is plain canvas.</summary>
    Comment CommentAt(float x, float y, out bool size)
    {
        size = false;
        for (int i = P.Comments.Count - 1; i >= 0; i--)
        {
            var r = CommentRect(P.Comments[i]);
            if (x >= r.Right - 16 && x <= r.Right + 3 && y >= r.Bottom - 16 && y <= r.Bottom + 3) { size = true; return P.Comments[i]; }
            if (x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Top + CommentTitleH) return P.Comments[i];
        }
        return null;
    }

    // ---------- graph interaction ----------

    bool overUi;

    void GraphInput()
    {
        bool free = !overUi && ui.Active == null && !settings && !help;
        hover = null; hoverZone = Mode.None; hoverMute = false; hoverMark = null; hoverC = null; hoverCSize = false;
        hoverZ = null; hoverM = null; hoverZMode = Mode.None; hoverMMode = Mode.None; exHover = null; exHoverPart = -1;
        if (mode == Mode.None)
        {
            if (!free) return;
            if (my > RulerH && (exHover = ExTabAt(mx, my, out exHoverPart)) != null) { }
            else if (my > RulerH)
            {
                hover = NodeAt(mx, my);
                if (hover != null)
                {
                    hoverZone = Zone(hover, mx, my);
                    hoverMute = hoverZone == Mode.Move && MuteRect(NodeRect(hover)).Contains(mx, my);
                }
                else if ((hoverZ = ZoneAt(mx, my)) != null)
                {
                    hoverZMode = ZoneMode(hoverZ, mx, my);
                }
                else if ((hoverM = MediaAt(mx, my)) != null)
                {
                    var r = MediaRect(hoverM);
                    hoverMMode = mx >= r.Right - 14 && my >= r.Bottom - 14 ? Mode.MediaSize : Mode.MediaMove;
                }
                else hoverC = CommentAt(mx, my, out hoverCSize);
            }
            else hoverMark = MarkAt(mx, my);
            if (wheel != 0 || wheelX != 0)
            {
                // Like a node editor: the wheel zooms both axes around the cursor; Shift / Ctrl scroll instead.
                if (shift) { camT -= wheel * 90 / pps; fly = false; }
                else if (ctrl || alt) { camY -= wheel * 60 / z; fly = false; }
                else { if (wheel != 0) Zoom(wheel, mx, my); if (wheelX != 0) { camT -= wheelX * 90 / pps; fly = false; } }
            }
            if (rPressed || mPressed)
            {
                mode = Mode.Pan; panButton = rPressed ? 1 : 2; panX = downX = mx; panY = downY = my; velT = velY = 0; fly = false; rMoved = false;
                tgtZ = z;
                // A right click that does not drag opens the controls of what is under it.
                rTarget = rPressed && my > RulerH ? (object)hover ?? hoverZ : null;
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
                camT -= dx / pps; camY -= dy / z;
                if (Math.Abs(mx - downX) > 4 || Math.Abs(my - downY) > 4) rMoved = true;
                // Smoothed velocity for the fling when the button goes up.
                velT = velT * 0.7f + dx / dt * 0.3f; velY = velY * 0.7f + dy / dt * 0.3f;
                if (panButton == 1 ? rReleased : mReleased)
                {
                    mode = Mode.None;
                    if (panButton == 1 && !rMoved) { velT = velY = 0; OpenCtx(rTarget); }
                }
                return;
            }
            case Mode.Scrub: Seek(Snap(X2T(mx), null, false, false)); break;
            case Mode.ExDrag:
                if (!exDragStarted && (Math.Abs(mx - downX) > 5 || Math.Abs(my - downY) > 5)) { exDragStarted = true; ExDragOut(exGrab); }
                break;
            case Mode.ExNew: if (moved) Snap(X2T(mx), null, false, false); break;
            case Mode.ZoneTop:
                if (moved)
                {
                    Undoable();
                    float bot = zY + zH, ny = Math.Min((float)Y2W(my), bot - 16);
                    grabZ.Y = ny; grabZ.Hgt = bot - ny; P.Touch();
                }
                break;
            case Mode.Range:
                if (moved)
                {
                    double t = Math.Max(0, Snap(X2T(mx), null, false, false)), a = Math.Min(rangeT0, t), b = Math.Max(rangeT0, t);
                    if (b - a >= 0.01) { Undoable("mark"); P.Start = a; P.EndMark = b; Changed(false); }
                }
                break;
            case Mode.MarkA:
                if (moved) { Undoable("mark"); P.Start = Math.Clamp(Snap(X2T(mx), null), 0, Math.Max(0, P.End - 0.01)); Changed(false); }
                break;
            case Mode.MarkB:
                if (moved) { Undoable("mark"); P.EndMark = Math.Max(P.Start + 0.01, Snap(X2T(mx), null)); Changed(false); }
                break;
            case Mode.Note:
                if (moved) { Undoable(); grabMark.T = Math.Max(0, Snap(X2T(mx) - grabOff, null)); P.Touch(); }
                break;
            case Mode.Marquee:
                if (moved)
                {
                    var r = SKRect.Create(Math.Min(mx, T2X(mqT)), Math.Min(my, W2Y(mqY)), Math.Abs(mx - T2X(mqT)), Math.Abs(my - W2Y(mqY)));
                    foreach (var n in P.Nodes) n.Selected = baseSel.Contains(n) || NodeRect(n).IntersectsWith(r);
                    foreach (var q in P.Zones) q.Selected = q.Export ? r.Contains(ZoneRect(q)) : ZoneRect(q).IntersectsWith(r);
                    foreach (var m in P.Media) m.Selected = MediaRect(m).IntersectsWith(r);
                }
                break;
            case Mode.Move: if (moved) DoMove(); break;
            case Mode.TrimL:
                if (moved)
                {
                    Undoable();
                    // Always computed from the state at the press, so the edge follows the mouse exactly.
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
            case Mode.NodeHeight:
                if (moved)
                {
                    Undoable("height");
                    float hh = oHgt + (my - downY) / (float)z;
                    if (SnapOn) hh = MathF.Round(hh / (RowSnap / 3)) * (RowSnap / 3);
                    float nh = Math.Clamp(hh, Node.MinH, Node.MaxH);
                    foreach (var n in P.Nodes) if (n == grab || (n.Selected && grab.Selected)) n.Hgt = nh;
                    P.Touch();
                }
                break;
            case Mode.CommentMove:
                if (moved)
                {
                    Undoable();
                    double dT = X2T(mx) - grabOff - cT0;
                    if (origs.Count > 0) dT = Math.Max(dT, -origs.Min(o => o.pos));
                    float dY = (float)Y2W(my) - grabOffY - cY0;
                    if (SnapOn) dY = MathF.Round(dY / RowSnap) * RowSnap;
                    grabC.T0 = cT0 + dT; grabC.T1 = cT1 + dT; grabC.Y0 = cY0 + dY; grabC.Y1 = cY1 + dY;
                    foreach (var (n, pos, y) in origs) { n.Pos = pos + dT; n.Y = y + dY; }
                    foreach (var (q, t0, y) in zOrigs) { double l = q.Len; q.T0 = t0 + dT; q.T1 = q.T0 + l; q.Y = y + dY; }
                    foreach (var (m, t, y) in mOrigs) { m.T = t + dT; m.Y = y + dY; }
                    if (origs.Count > 0 || zOrigs.Count > 0) Changed(true); else P.Touch();
                }
                break;
            case Mode.CommentSize:
                if (moved)
                {
                    Undoable();
                    grabC.T1 = Math.Max(grabC.T0 + 60 / pps, X2T(mx) + grabOff);
                    grabC.Y1 = Math.Max(grabC.Y0 + 60 / (float)z, (float)Y2W(my) + grabOffY);
                    P.Touch();
                }
                break;
            case Mode.ZoneMove:
                if (moved)
                {
                    Undoable();
                    // Snaps by either edge, like a node.
                    double len = zT1 - zT0, raw = X2T(mx) - grabOff, t0 = Snap(raw, null);
                    if (t0 == raw) { double te = Snap(raw + len, null); t0 = te - len; }
                    t0 = Math.Max(0, t0);
                    float ny = (float)Y2W(my) - grabOffY;
                    if (SnapOn) ny = MathF.Round(ny / RowSnap) * RowSnap;
                    grabZ.T0 = t0; grabZ.T1 = t0 + (zT1 - zT0); grabZ.Y = ny;
                    Changed(!grabZ.Export || soloZ == grabZ);
                }
                break;
            case Mode.ZoneL:
                if (moved) { Undoable(); grabZ.T0 = Math.Clamp(Snap(X2T(mx), null), 0, zT1 - 0.05); Changed(!grabZ.Export || soloZ == grabZ); }
                break;
            case Mode.ZoneR:
                if (moved) { Undoable(); grabZ.T1 = Math.Max(zT0 + 0.05, Snap(X2T(mx), null)); Changed(!grabZ.Export || soloZ == grabZ); }
                break;
            case Mode.ZoneH:
                if (moved) { Undoable(); grabZ.Hgt = Math.Clamp(zH + (my - downY) / (float)z, grabZ.Export ? 16 : 60, grabZ.Export ? 100000 : 900); P.Touch(); }
                break;
            case Mode.MediaMove:
                if (moved)
                {
                    Undoable();
                    double dT = X2T(mx) - grabOff - mT;
                    float dY = (float)Y2W(my) - grabOffY - mY;
                    if (SnapOn) dY = MathF.Round((mY + dY) / RowSnap) * RowSnap - mY;
                    foreach (var (m, t, y) in mOrigs) { m.T = Math.Max(0, t + dT); m.Y = y + dY; }
                    P.Touch();
                }
                break;
            case Mode.MediaSize:
                if (moved)
                {
                    Undoable();
                    // The corner keeps the picture's aspect ratio; whichever axis the mouse went further along wins.
                    double asp = mWt * TS / mHw;
                    float nh = Math.Max(30, mHw + (my - downY) / (float)z);
                    double nwFromX = Math.Max(30 / TS, mWt + (mx - downX) / pps);
                    if (nwFromX * TS / asp > nh) nh = (float)(nwFromX * TS / asp);
                    grabM.Hw = nh; grabM.Wt = nh * asp / TS;
                    P.Touch();
                }
                break;
        }
        if (mode != Mode.None) Anim.Busy = true;
        if (!ui.Released) return;

        // Button up: finish the gesture.
        if (!moved)
        {
            if (mode == Mode.Marquee) { if (!baseShift) ClearSelection(); Seek(Snap(X2T(mx), null, false, false)); volOpen = false; }
            else if (mode == Mode.Move && !ctrl && !shift) { foreach (var n in P.Nodes) n.Selected = n == grab; }
            else if (mode == Mode.Note) Seek(grabMark.T);
            else if (mode == Mode.Range && my > RulerH) { ClearSelection(); Seek(rangeT0); }
            else if (mode == Mode.ExDrag) ExCopy(exGrab);
            else if (mode == Mode.ExNew) Seek(mqT);
        }
        else if (mode == Mode.Range && pushed) { if (!Player.Playing) Seek(P.Start); Toast("export range " + Th.Time(P.End - P.Start, 2)); }
        if (mode is Mode.NodeHeight or Mode.ZoneH or Mode.ZoneTop && moved) Changed(false);
        if (mode == Mode.ExNew && moved)
        {
            double t1 = Math.Max(0, Snap(X2T(mx), null, false, false));
            float y1 = (float)Y2W(my);
            AddExportZone(Math.Min(mqT, t1), Math.Max(mqT, t1), (float)Math.Min(mqY, y1), (float)Math.Max(mqY, y1));
        }
        if (mode == Mode.Note) P.Marks.Sort((a, b) => a.T.CompareTo(b.T));
        snapLine = double.NaN;
        mode = Mode.None; grab = null; grabMark = null; grabC = null; grabZ = null; grabM = null; exGrab = null;
    }

    void OpenCtx(object target)
    {
        volOpen = false;
        if (target == null || target is SpeedZone { Export: true }) { ctx = null; return; }
        ctx = target;
        if (target is Node n && !n.Selected) { ClearSelection(); n.Selected = true; }
        if (target is SpeedZone q) { foreach (var s in P.Nodes) s.Selected = false; foreach (var o in P.Zones) o.Selected = o == q; }
        edIdx = -1;
        if (target is SpeedZone) edLane = SpeedLane;
        else if (edLane == SpeedLane) edLane = Fx.Gain;
        RevealCtx(target);
    }

    /// <summary>
    /// The panel lives on the graph, so near the bottom it can end up under the dock: lift the view just enough to
    /// show it whole, without zooming and without pushing what it belongs to above the ruler.
    /// </summary>
    void RevealCtx(object target)
    {
        if (W <= 0 || dockRect.IsEmpty) return;
        var pr = PanelRect(target, 1);
        if (pr.IsEmpty) return;
        var anchor = target is Node n ? NodeRect(n) : ZoneRect((SpeedZone)target);
        float over = pr.Bottom - (dockRect.Top - 12);
        float room = anchor.Top - (RulerH + 24);
        float lift = Math.Min(over, room);
        if (lift <= 1) return;
        tgtZ = z; flyT = camT; flyY = camY + lift / z; fly = true;
    }

    void SwitchCtx(object target)
    {
        ctx = target; edIdx = -1;
        if (target is SpeedZone) edLane = SpeedLane; else if (edLane == SpeedLane) edLane = Fx.Gain;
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
            var mk = MarkAt(mx, my);
            if (mk != null)
            {
                ClearSelection(); selMark = mk;
                if (ui.Double) { BeginEdit(mk, mk.Text); return; }
                mode = Mode.Note; grabMark = mk; grabOff = X2T(mx) - mk.T;
                return;
            }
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
            // Double click on the ruler: the range covers everything again.
            if (ui.Double) { RangeAll(); return; }
            // Click: move the playhead. Drag: select the export range. Alt-drag: scrub.
            Seek(Snap(X2T(mx), null, false, false));
            rangeT0 = P.Cursor;
            mode = alt ? Mode.Scrub : Mode.Range;
            return;
        }
        var et = ExTabAt(mx, my, out int etPart);
        if (et != null) { BeginExportTab(et, etPart); return; }
        var n = NodeAt(mx, my);
        if (n == null)
        {
            var q = ZoneAt(mx, my);
            if (q != null) { BeginZone(q); return; }
            var m = MediaAt(mx, my);
            if (m != null) { BeginMedia(m); return; }
            var cm = CommentAt(mx, my, out bool size);
            if (cm != null)
            {
                ClearSelection(); selComment = cm;
                if (!size && ui.Double) { BeginEdit(cm, cm.Text); return; }
                grabC = cm; cT0 = cm.T0; cT1 = cm.T1; cY0 = cm.Y0; cY1 = cm.Y1;
                origs.Clear(); zOrigs.Clear(); mOrigs.Clear();
                if (size) { mode = Mode.CommentSize; grabOff = cm.T1 - X2T(mx); grabOffY = cm.Y1 - (float)Y2W(my); return; }
                mode = Mode.CommentMove; grabOff = X2T(mx) - cm.T0; grabOffY = (float)Y2W(my) - cm.Y0;
                // Everything that sits inside the frame travels with it.
                foreach (var s in P.Nodes)
                    if (s.Pos >= cm.T0 - 1e-9 && s.End <= cm.T1 + 1e-9 && s.Y >= cm.Y0 - 0.5f && s.Bottom <= cm.Y1 + 0.5f) origs.Add((s, s.Pos, s.Y));
                foreach (var s in P.Zones)
                    if (s.T0 >= cm.T0 - 1e-9 && s.T1 <= cm.T1 + 1e-9 && s.Y >= cm.Y0 - 0.5f && s.Bottom <= cm.Y1 + 0.5f) zOrigs.Add((s, s.T0, s.Y));
                foreach (var s in P.Media)
                    if (s.T >= cm.T0 - 1e-9 && s.T + s.Wt <= cm.T1 + 1e-9 && s.Y >= cm.Y0 - 0.5f && s.Y + s.Hw <= cm.Y1 + 0.5f) mOrigs.Add((s, s.T, s.Y));
                return;
            }
            selMark = null; selComment = null;
            // Alt-drag on empty canvas draws an export zone.
            if (alt) { mode = Mode.ExNew; mqT = Math.Max(0, Snap(X2T(mx), null, false, false)); mqY = Y2W(my); ClearSelection(); return; }
            mode = Mode.Marquee; mqT = X2T(mx); mqY = Y2W(my); baseShift = shift || ctrl;
            baseSel.Clear();
            if (baseShift) foreach (var s in P.Nodes) if (s.Selected) baseSel.Add(s);
            return;
        }
        selMark = null; selComment = null; edIdx = -1;
        foreach (var o in P.Zones) o.Selected = false;
        foreach (var o in P.Media) o.Selected = false;
        var r = NodeRect(n);
        var zone = Zone(n, mx, my);
        bool header = my < r.Top + HeaderH(r);
        if (zone == Mode.Move && MuteRect(r).Contains(mx, my))
        {
            P.Push(); n.Mute = !n.Mute; Changed(false);
            return;
        }
        if (ui.Double && zone == Mode.Move)
        {
            if (header) { foreach (var s in P.Nodes) s.Selected = s == n; ctx = n; BeginEdit(n, n.Name); return; }
            // Double click on the body opens its panel, like a zone's; it never touches the markers.
            foreach (var s in P.Nodes) s.Selected = s == n;
            OpenCtx(n);
            return;
        }
        if (ctrl || shift) { n.Selected = !n.Selected; if (!n.Selected) return; }
        else if (!n.Selected) { foreach (var s in P.Nodes) s.Selected = false; n.Selected = true; }
        if (ctx != null && ctx != n) SwitchCtx(n);
        // Bring to front so it draws and hit-tests above its neighbours.
        P.Nodes.Remove(n); P.Nodes.Add(n);

        grab = n; oPos = n.Pos; oLen = n.Len; oSrc = n.SrcStart; oHgt = n.Hgt;
        mode = zone;
        grabOff = mode == Mode.TrimR ? X2T(mx) - n.End : X2T(mx) - n.Pos;
        grabOffY = (float)Y2W(my) - n.Y;
        origs.Clear();
        foreach (var s in P.Nodes) if (s.Selected) origs.Add((s, s.Pos, s.Y));
    }

    void BeginZone(SpeedZone q)
    {
        foreach (var s in P.Nodes) s.Selected = false;
        foreach (var s in P.Media) s.Selected = false;
        selMark = null; selComment = null;
        foreach (var s in P.Zones) s.Selected = s == q;
        if (q.Export) ctx = null;
        else if (ctx != null && ctx != q) SwitchCtx(q); // the open panel follows the selection
        P.Zones.Remove(q); P.Zones.Add(q);
        grabZ = q; zT0 = q.T0; zT1 = q.T1; zH = q.Hgt; zY = q.Y;
        mode = ZoneMode(q, mx, my);
        grabOff = X2T(mx) - q.T0; grabOffY = (float)Y2W(my) - q.Y;
        // Double click opens the zone's panel with its curve.
        if (ui.Double && !q.Export) { mode = Mode.None; grabZ = null; OpenCtx(q); }
    }

    void BeginMedia(MediaItem m)
    {
        foreach (var s in P.Nodes) s.Selected = false;
        foreach (var s in P.Zones) s.Selected = false;
        selMark = null; selComment = null; edIdx = -1; ctx = null;
        if (!m.Selected && !ctrl && !shift) foreach (var s in P.Media) s.Selected = false;
        m.Selected = true;
        P.Media.Remove(m); P.Media.Add(m);
        grabM = m; mT = m.T; mY = m.Y; mWt = m.Wt; mHw = m.Hw;
        var r = MediaRect(m);
        mode = mx >= r.Right - 14 && my >= r.Bottom - 14 ? Mode.MediaSize : Mode.MediaMove;
        grabOff = X2T(mx) - m.T; grabOffY = (float)Y2W(my) - m.Y;
        mOrigs.Clear();
        foreach (var s in P.Media) if (s.Selected) mOrigs.Add((s, s.T, s.Y));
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
        if (SnapOn) ny = MathF.Round(ny / RowSnap) * RowSnap;
        float oy = origs.First(o => o.n == grab).y, dY = ny - oy;
        bool any = false;
        foreach (var (n, pos, y) in origs)
        {
            if (n.Pos != pos + dT) { n.Pos = pos + dT; any = true; }
            n.Y = y + dY;
        }
        // Moving only up or down changes nothing audible: the mix is left alone.
        if (any) Changed(true);
    }

    // ---------- export ----------

    readonly record struct Key2(int Rev, double A, double B, string Ext, bool Norm, int Bits, int Kbps);
    Task<(string path, double took)> pre; Key2 preKey; CancellationTokenSource preCts;
    string lastPath; Key2 lastKey; double lastTook;
    float preDelay = -1;
    readonly string tmpDir = Path.Combine(Path.GetTempPath(), "Chop");

    string Ext => Cfg.I.Format == "MP3" && Writer.Mp3Available ? ".mp3" : ".wav";
    Key2 CurKey => new(P.Revision, P.Start, P.End, Ext, Cfg.I.Normalize, Cfg.I.WavBits, Cfg.I.Mp3Kbps);

    void SchedulePre() { preDelay = 0.15f; if (Player.Playing) CancelPre(); }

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
        if (!force && (key.B - key.A > 900 || !RangeReady(key.A, key.B))) return; // still decoding / huge ranges render on demand
        preCts = new CancellationTokenSource();
        var ct = preCts.Token;
        Directory.CreateDirectory(tmpDir);
        string tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + key.Ext);
        var job = Export.Prepare(P, key.A, key.B, key.Norm);
        preKey = key;
        pre = Task.Run(() => (tmp, job(tmp, ct)));
    }

    bool RangeReady(double a, double b)
    {
        foreach (var n in P.Nodes) if (n.End > a && n.Pos < b && !n.Clip.PcmComplete) return false;
        return true;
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
        if (P.FrozenZones().Length > 0) name += "_zoned";
        return name;
    }

    /// <summary>Length of the result in seconds: start..end through the speed zones.</summary>
    double ResultLen => SpeedZone.PlayTime(P.FrozenZones(), P.Start, P.End);

    /// <summary>Renders start..end with everything applied into the export folder and returns the file path.</summary>
    public string ExportFile()
    {
        if (P.Nodes.Count == 0) return null;
        try
        {
            // Everything in range gets decoded (most urgent first) and waited for.
            var need = P.Nodes.Where(n => n.End > P.Start && n.Pos < P.End).Select(n => n.Clip).Distinct().ToList();
            foreach (var c in need) c.Need(Clip.Pcm | Clip.Peaks, 0);
            foreach (var c in need) c.WaitPcm();
            Player.Reload(PlayProject());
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
        double len = ResultLen;
        return lastTook > 0 ? $"{Th.Time(len, 1)} rendered in {lastTook * 1000:0} ms · {len / lastTook:0}× realtime" : "";
    }

    void DragOut()
    {
        string path = ExportFile();
        if (path == null) return;
        Toast(RenderStats());
        Host?.DragFiles(new[] { path });
    }

    void CopyOut()
    {
        string path = ExportFile();
        if (path == null) return;
        Host?.CopyFiles(new[] { path });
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
                if (info != null && Cfg.I.AutoInstall && Updater.CanSelfUpdate)
                {
                    downloading = true;
                    try { await Updater.Apply(info); applied = true; } finally { downloading = false; }
                }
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
                if (!updateReady)
                {
                    downloading = true;
                    try { await Updater.Apply(update); } finally { downloading = false; }
                }
                lock (Sync) { updateStatus = "restarting…"; SaveSession(); }
                Updater.Restart();
            }
            catch (Exception ex) { lock (Sync) { updateStatus = "failed: " + ex.Message; Toast("update failed: " + ex.Message); } }
            updateBusy = false;
            Host?.Frame();
        });
    }

    /// <summary>"42% · 6.9 / 16.4 MB · 310 KB/s"</summary>
    static string DownloadText()
    {
        long tot = Updater.Total, got = Math.Min(tot, Interlocked.Read(ref Updater.Got));
        if (tot <= 0) return "connecting…";
        double sp = Updater.Speed;
        string speed = sp >= 1e6 ? $"{sp / 1e6:0.0} MB/s" : $"{sp / 1e3:0} KB/s";
        string eta = sp > 1 ? $" · {Math.Max(0, (tot - got) / sp):0} s left" : "";
        return $"{got * 100 / tot}% · {got / 1e6:0.0} / {tot / 1e6:0.0} MB · {speed}{eta}";
    }

    static float DownloadFrac => Updater.Total > 0 ? Math.Clamp(Interlocked.Read(ref Updater.Got) / (float)Updater.Total, 0, 1) : 0;

    // ---------- test hooks ----------

    public bool Idle => pending.Count == 0 && Jobs.Idle && P.Media.All(m => !m.Asset.Loading);
    /// <summary>Times the background visualiser alone: n updates + draws onto c (w x h). Returns ms per frame.</summary>
    public double BenchFft(SKCanvas c, float w, float h, int n)
    {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            fft.Update(Player, 1 / 240f, true, new SKColor(92, 200, 255));
            c.Clear(Th.Bg);
            fft.Draw(c, 0, 0, w, h, null);
        }
        c.Flush();
        return sw.Elapsed.TotalMilliseconds / n;
    }
    public string Stats => RenderStats();
    public void TestApply(Action<Node> f, bool structural) { foreach (var n in P.Nodes) n.Selected = true; ApplyNodes(null, f, structural); }
    public void Press(Key k, bool ctrl = false, bool shift = false) { this.ctrl = ctrl; this.shift = shift; alt = false; OnKey(k); this.ctrl = this.shift = false; }
    public void Type(string s) => TypeText(s);
    public void OpenSettings() => settings = true;
    public void OpenControls(object target) => OpenCtx(target);
    public int VisibleNodes { get { double tA = X2T(0), tB = X2T(W), yA = Y2W(RulerH), yB = Y2W(H); return P.Nodes.Count(n => n.End > tA && n.Pos < tB && n.Bottom > yA && n.Y < yB); } }
    public void OpenVolume(bool on) => volOpen = on;
    public object Ctx => ctx;
    /// <summary>The open panel's curve editor: its area and the screen x of u = 0 and u = 1.</summary>
    public (SKRect area, float u0, float u1) Editor => (ToScreen(edArea), ctxO.X + edU0 * ctxK, ctxO.X + edU1 * ctxK);
    public void SetLane(int lane) { edLane = lane; edIdx = -1; }
    public void AddMediaAt(string path, double t, float wy) => AddMedia(path, t, wy);
    /// <summary>Shows the download UI with made-up numbers (screenshots only).</summary>
    public void FakeDownload(bool on) { downloading = on; update = on ? new Updater.Info(new Version(9, 9, 9), null, null, null) : null; Updater.Total = 16_400_000; Updater.Got = 6_900_000; Updater.Speed = 310_000; }
    public float ScreenX(double t) => T2X(t);
    public float ScreenY(double wy) => W2Y(wy);
    public double Pps => pps;
    public double ZoomLevel => z;
    /// <summary>Feed one pointer event and run a frame, as the window would.</summary>
    public void Mouse(SKCanvas c, float w, float h, InKind kind, float x, float y, int button = 0, int clicks = 1, bool shiftKey = false)
    {
        queue.Enqueue(new In { Kind = kind, X = x, Y = y, Button = button, Clicks = clicks, Shift = shiftKey });
        Frame(c, w, h);
    }
    public void Wheel(SKCanvas c, float w, float h, float x, float y, float dy)
    {
        queue.Enqueue(new In { Kind = InKind.Wheel, X = x, Y = y, DY = dy });
        Frame(c, w, h);
    }

    int cursorKind;

    void UpdateTitle()
    {
        int ck = 0;
        if (mode == Mode.Pan && rMoved || mode is Mode.CommentMove or Mode.ZoneMove or Mode.MediaMove) ck = 3;
        else if (mode is Mode.TrimL or Mode.TrimR or Mode.MarkA or Mode.MarkB or Mode.Range or Mode.Note or Mode.ZoneL or Mode.ZoneR) ck = 1;
        else if (mode is Mode.FadeIn or Mode.FadeOut or Mode.None) ck = 2;
        else if (mode is Mode.CommentSize or Mode.MediaSize) ck = 5;
        else if (mode is Mode.NodeHeight or Mode.ZoneH or Mode.ZoneTop) ck = 6;
        else if (mode == Mode.ExDrag) ck = 2;
        else if (mode == Mode.None && !overUi && !settings && !help)
        {
            if (exHover != null) ck = exHoverPart == 0 ? 3 : 2;
            else if (hoverZone is Mode.TrimL or Mode.TrimR || hoverZMode is Mode.ZoneL or Mode.ZoneR) ck = 1;
            else if (hoverZone == Mode.NodeHeight || hoverZMode is Mode.ZoneH or Mode.ZoneTop) ck = 6;
            else if (hoverZone is Mode.FadeIn or Mode.FadeOut || hoverMute || false) ck = 2;
            else if (hoverZMode == Mode.ZoneMove || hoverMMode == Mode.MediaMove) ck = 3;
            else if (hoverMMode == Mode.MediaSize) ck = 5;
            else if (hoverMark != null) ck = 2;
            else if (hoverC != null) ck = hoverCSize ? 5 : 3;
            else if (my <= RulerH && P.Nodes.Count > 0 && (Math.Abs(mx - T2X(P.Start)) <= 9 || Math.Abs(mx - T2X(P.End)) <= 9)) ck = 1;
        }
        if (ck != cursorKind) { cursorKind = ck; Host?.SetCursor(ck); }

        if (preDelay >= 0)
        {
            preDelay -= dt;
            if (preDelay < 0)
            {
                // While playing, the mix is rendered on demand only: the audio thread comes first.
                if (Player.Playing) preDelay = 0.25f; else StartPre();
            }
            if (preDelay >= 0) Anim.Busy = true;
        }
        string t = ProjectPath != null ? ProjectName + (Dirty ? " •" : "") + " — Chop" : "Chop";
        if (P.Nodes.Count > 0)
        {
            t += $" — {P.Nodes.Count} node{(P.Nodes.Count == 1 ? "" : "s")} · {Th.Time(ResultLen, 2)} · {P.Rate} Hz";
            int busy = Jobs.Busy + Jobs.Queued;
            if (busy > 0) t += $" · decoding {busy}";
        }
        if (t != title) { title = t; Host?.Title(t); }
    }
}
