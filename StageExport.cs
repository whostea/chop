using Avalonia.Input;
using SkiaSharp;

namespace Chop;

/// <summary>
/// Export zones: frames on the canvas, as many as needed. Each one renders what it covers (its stretch of time,
/// and only the nodes it overlaps in height) to its own file. The tab above a frame carries a play button
/// (plays just that cut), its name and a DRAG handle: drag it out to Explorer, a DAW or a chat, click it to copy
/// the file. Several selected frames drag out together. They are SpeedZones with Export set, so moving, resizing,
/// snapping, undo and saving come for free; they change nothing in playback.
/// </summary>
sealed partial class Stage
{
    SpeedZone exHover; int exHoverPart = -1;        // tab under the pointer: 0 title, 1 play, 2 drag
    SpeedZone exGrab; bool exDragStarted;
    /// <summary>Playing one export zone alone (its play button); null for normal playback.</summary>
    SpeedZone soloZ;
    float zY;
    readonly Dictionary<SpeedZone, (string key, string path)> exCache = new();

    const float TabH = 28;

    IEnumerable<SpeedZone> ExportZones => P.Zones.Where(q => q.Export);

    SKColor ExCol(SpeedZone q) => Th.Hues[(q.Hue % Th.Hues.Length + Th.Hues.Length) % Th.Hues.Length];

    string ExName(SpeedZone q) => string.IsNullOrWhiteSpace(q.Name) ? "cut" : q.Name;

    /// <summary>"cut 1", "cut 2"…: the first number no export zone uses yet, given once so names never shift.</summary>
    string NextCutName()
    {
        for (int i = 1; ; i++)
            if (!P.Zones.Any(o => o.Export && string.Equals(o.Name, "cut " + i, StringComparison.OrdinalIgnoreCase))) return "cut " + i;
    }

    /// <summary>The tab above a frame, in screen pixels (it does not scale with the zoom, so it is always usable).</summary>
    (SKRect tab, SKRect play, SKRect drag) ExTab(SpeedZone q)
    {
        var r = ZoneRect(q);
        string name = edit == q ? editText : ExName(q);
        float nameW = Math.Min(260, ui.Measure(name, 12, true));
        float lenW = ui.Measure(Th.Time(q.Len, 2), 10.5f);
        float w = 8 + 22 + 8 + nameW + 10 + lenW + 12 + 74 + 4;
        float x = Math.Clamp(r.Left, Math.Min(4, r.Left), Math.Max(r.Left, r.Right - w));
        x = Math.Max(x, Math.Min(4, r.Right - 40)); // follows a frame that is partly off screen to the left
        // Above the frame; when the frame's top is scrolled under the ruler the tab stays in view, inside it.
        float top = Math.Max(r.Top - TabH - 4, RulerH + 4);
        top = Math.Min(top, Math.Max(r.Top - TabH - 4, r.Bottom - TabH - 4));
        var tab = new SKRect(x, top, x + w, top + TabH);
        var play = new SKRect(tab.Left + 4, tab.Top + 3, tab.Left + 4 + 22, tab.Bottom - 3);
        var drag = new SKRect(tab.Right - 4 - 74, tab.Top + 3, tab.Right - 4, tab.Bottom - 3);
        return (tab, play, drag);
    }

    SpeedZone ExTabAt(float x, float y, out int part)
    {
        part = -1;
        if (y <= RulerH) return null;
        for (int i = P.Zones.Count - 1; i >= 0; i--)
        {
            var q = P.Zones[i];
            if (!q.Export) continue;
            var (tab, play, drag) = ExTab(q);
            if (!tab.Contains(x, y)) continue;
            part = drag.Contains(x, y) ? 2 : play.Contains(x, y) ? 1 : 0;
            return q;
        }
        return null;
    }

    /// <summary>The nodes an export zone takes: overlapping it in time and in height.</summary>
    List<Node> ExNodes(SpeedZone q) => P.Nodes.Where(n => n.End > q.T0 && n.Pos < q.T1 && n.Bottom > q.Y && n.Y < q.Bottom).ToList();

    /// <summary>A project with only those nodes; speed zones still apply, as they do in playback.</summary>
    Project ExProject(SpeedZone q) => new() { Rate = P.Rate, MasterDb = P.MasterDb, Nodes = ExNodes(q), Zones = P.Zones };

    Project PlayProject() => soloZ != null && P.Zones.Contains(soloZ) ? ExProject(soloZ) : P;

    static string SafeName(string s)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) s = s.Replace(ch, '_');
        s = s.Trim().Trim('.');
        return s.Length == 0 ? "cut" : s.Length > 80 ? s[..80] : s;
    }

    /// <summary>Renders an export zone into the export folder (or reuses the file while nothing changed).</summary>
    public string ExportZone(SpeedZone q)
    {
        var nodes = ExNodes(q);
        if (nodes.Count == 0) { Toast(ExName(q) + ": no nodes inside"); return null; }
        try
        {
            var need = nodes.Select(n => n.Clip).Distinct().ToList();
            foreach (var c in need) c.Need(Clip.Pcm | Clip.Peaks, 0);
            foreach (var c in need) c.WaitPcm();
            UpdateFiles();
            var key = string.Join("|", P.Revision, q.T0, q.T1, q.Y, q.Hgt, Ext, Cfg.I.Normalize, Cfg.I.WavBits, Cfg.I.Mp3Kbps, ExName(q), Cfg.I.ExportDir);
            if (exCache.TryGetValue(q, out var hit) && hit.key == key && File.Exists(hit.path)) return hit.path;
            var job = Export.Prepare(ExProject(q), q.T0, q.T1, Cfg.I.Normalize);
            string dir = Cfg.I.ExportDir;
            Directory.CreateDirectory(dir);
            string name = SafeName(ExName(q));
            string path = Path.Combine(dir, name + Ext);
            // A cut re-rendered after an edit replaces its own previous file; anything else is never overwritten.
            if (exCache.TryGetValue(q, out var old) && string.Equals(old.path, path, StringComparison.OrdinalIgnoreCase)) { }
            else for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, name + "_" + i + Ext);
            string tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + Ext);
            Directory.CreateDirectory(tmpDir);
            lastTook = job(tmp, CancellationToken.None);
            File.Move(tmp, path, true);
            exCache[q] = (key, path);
            lastPath = path;
            return path;
        }
        catch (Exception ex)
        {
            Toast("export failed: " + (ex.InnerException ?? ex).Message);
            return null;
        }
    }

    /// <summary>The zones a tab gesture acts on: all selected export zones if this one is among them, else just it.</summary>
    List<SpeedZone> ExGroup(SpeedZone q)
    {
        var sel = ExportZones.Where(o => o.Selected).ToList();
        return q.Selected && sel.Count > 1 ? sel : new List<SpeedZone> { q };
    }

    List<string> ExportGroup(SpeedZone q) => ExGroup(q).Select(ExportZone).Where(p => p != null).ToList();

    void ExDragOut(SpeedZone q)
    {
        var paths = ExportGroup(q);
        if (paths.Count == 0) return;
        Toast(paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} files");
        Host?.DragFiles(paths.ToArray());
    }

    void ExCopy(SpeedZone q)
    {
        var paths = ExportGroup(q);
        if (paths.Count == 0) return;
        Host?.CopyFiles(paths.ToArray());
        Toast(paths.Count == 1 ? "copied " + Path.GetFileName(paths[0]) + " as a file" : $"copied {paths.Count} files");
    }

    /// <summary>Ctrl+Shift+E: every export zone into the export folder, shown in Explorer.</summary>
    void ExportAll()
    {
        var all = ExportZones.ToList();
        if (all.Count == 0) { Toast("no export zones yet: E around the selection, or Alt-drag a frame"); return; }
        var paths = all.Select(ExportZone).Where(p => p != null).ToList();
        if (paths.Count == 0) return;
        Toast($"exported {paths.Count} file{(paths.Count == 1 ? "" : "s")} to {Cfg.I.ExportDir}");
        Host?.Reveal(paths[0]);
    }

    void PlayZone(SpeedZone q)
    {
        if (Player.Playing && soloZ == q) { TogglePlay(); return; }
        if (Player.Playing) Player.Stop();
        if (ExNodes(q).Count == 0) { Toast(ExName(q) + ": no nodes inside"); return; }
        soloZ = q;
        foreach (var n in ExNodes(q)) n.Clip.Need(Clip.Pcm | Clip.Peaks, 0);
        CancelPre();
        double from = P.Cursor > q.T0 && P.Cursor < q.T1 - 0.05 ? P.Cursor : q.T0;
        playFrom = P.Cursor = from;
        Player.SetMonitor(Db.Gain(Cfg.I.MonitorDb));
        Player.Play(ExProject(q), from, q.T1, loop ? q.T0 : -1, loop ? q.T1 : -1);
    }

    int ExNextHue() { int h = 0; foreach (var q in ExportZones) h = Math.Max(h, q.Hue + 1); return h; }

    SpeedZone AddExportZone(double t0, double t1, float y0, float y1)
    {
        if (t1 - t0 < 0.01 || y1 - y0 < 4) return null;
        P.Push();
        var q = new SpeedZone { Export = true, T0 = Math.Max(0, t0), T1 = t1, Y = y0, Hgt = y1 - y0, Hue = ExNextHue(), Name = NextCutName() };
        q.Pop.Snap(0.6f); q.Pop.T = 1;
        P.Zones.Insert(0, q);
        ClearSelection(); q.Selected = true;
        Changed(false);
        Toast($"{ExName(q)}: {ExNodes(q).Count} node{(ExNodes(q).Count == 1 ? "" : "s")}, {Th.Time(q.Len, 2)} · drag its DRAG tab out");
        return q;
    }

    /// <summary>E: a frame around the selected nodes; with nothing selected, around start..end over everything.</summary>
    void AddExportZone()
    {
        var sel = Selected;
        var ns = sel.Count > 0 ? sel : P.Nodes.Where(n => n.End > P.Start && n.Pos < P.End).ToList();
        if (ns.Count == 0) { Toast("nothing to frame: select nodes first"); return; }
        double t0 = sel.Count > 0 ? ns.Min(n => n.Pos) : P.Start, t1 = sel.Count > 0 ? ns.Max(n => n.End) : P.End;
        float pad = 6;
        AddExportZone(t0, t1, ns.Min(n => n.Y) - pad, ns.Max(n => n.Bottom) + pad);
    }

    void BeginExportTab(SpeedZone q, int part)
    {
        if (part == 1) { foreach (var s in P.Zones) s.Selected = s == q || (q.Selected && s.Selected); PlayZone(q); return; }
        if (part == 2)
        {
            if (!q.Selected) { ClearSelection(); q.Selected = true; }
            mode = Mode.ExDrag; exGrab = q; exDragStarted = false;
            return;
        }
        if (ui.Double) { ClearSelection(); q.Selected = true; BeginEdit(q, ExName(q)); return; }
        BeginZone(q);
        mode = Mode.ZoneMove;
    }

    // ---------- drawing ----------

    /// <summary>The frames, over the nodes with a light tint, so a cut is visible on top of the cards it takes.</summary>
    void DrawExportFrames()
    {
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        using var dash = SKPathEffect.CreateDash(new[] { 7f, 5f }, 0);
        foreach (var q in P.Zones)
        {
            if (!q.Export) continue;
            var r = ZoneRect(q);
            if (r.Right < -40 || r.Left > W + 40 || r.Bottom < RulerH - 40 || r.Top > H + 40) continue;
            q.Pop.To(1, dt);
            float sel = q.Sel.To(q.Selected ? 1 : 0, dt), hot = q.Hot.To(hoverZ == q || exHover == q || grabZ == q || exGrab == q ? 1 : 0, dt);
            var col = ExCol(q);
            var vr = ui.Visible(r, 8);
            paint.Style = SKPaintStyle.Fill; paint.IsAntialias = false; paint.Color = col.A(0.05f + 0.03f * hot + 0.04f * sel);
            c.DrawRect(vr, paint);
            paint.IsAntialias = true;
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.3f + 0.7f * sel; paint.Color = col.A(0.55f + 0.25f * hot + 0.2f * sel);
            paint.PathEffect = sel > 0.5f || soloZ == q && Player.Playing ? null : dash;
            c.DrawRoundRect(r, 8, 8, paint);
            paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
            if (soloZ == q && Player.Playing && P.Cursor >= q.T0 && P.Cursor <= q.T1)
            {
                float px = T2X(P.Cursor);
                c.Save(); c.ClipRect(vr);
                paint.Color = col.A(0.10f); c.DrawRect(r.Left, r.Top, px - r.Left, r.Height, paint);
                c.Restore();
            }
        }
        c.Restore();
    }

    /// <summary>The tabs, on top of the nodes: play, name and length, DRAG.</summary>
    void DrawExportTabs()
    {
        DrawExportFrames();
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        foreach (var q in P.Zones)
        {
            if (!q.Export) continue;
            var r = ZoneRect(q);
            var (tab, play, drag) = ExTab(q);
            if (tab.Right < 0 || tab.Left > W || tab.Bottom < RulerH || tab.Top > H) continue;
            var col = ExCol(q);
            float pop = q.Pop.X;
            c.Save();
            if (pop != 1) c.Scale(pop, pop, tab.Left, tab.Bottom);
            bool hotTab = exHover == q;
            ui.Glow(tab, TabH / 2, 12, 3, new SKColor(0, 0, 0, 110));
            ui.Fill(tab, TabH / 2, Th.Mix(new SKColor(16, 17, 23, 240), new SKColor(26, 27, 36, 245), hotTab ? 1 : 0));
            ui.Stroke(tab, TabH / 2, col.A(q.Selected ? 0.95f : 0.55f), q.Selected ? 1.5f : 1);
            bool playing = Player.Playing && soloZ == q;
            bool hp = hotTab && exHoverPart == 1;
            ui.Fill(play, play.Height / 2, playing ? col : col.A(hp ? 0.35f : 0.18f));
            Icon(playing ? "stop" : "play", new SKRect(play.MidX - 8 + (playing ? 0 : 1), play.MidY - 8, play.MidX + 8 + (playing ? 0 : 1), play.MidY + 8), playing ? Ink : Th.Text);
            float x = play.Right + 8, cy = tab.MidY;
            if (edit == q) DrawEdit(x, cy, 12, true, Th.Text);
            else ui.Text(ui.Fit(ExName(q), 260, 12, true), x, cy, 12, Th.Text, true);
            float nameW = Math.Min(260, ui.Measure(edit == q ? editText : ExName(q), 12, true));
            ui.Text(Th.Time(q.Len, 2), x + nameW + 10, cy, 10.5f, Th.Dim);
            bool hd = hotTab && exHoverPart == 2 || exGrab == q;
            ui.Fill(drag, drag.Height / 2, hd ? col : col.A(0.85f));
            Icon("drag", new SKRect(drag.Left + 8, cy - 7, drag.Left + 22, cy + 7), Ink);
            ui.Text("DRAG", drag.Left + 26, cy, 10.5f, Ink, true);
            c.Restore();
        }
        // A frame being drawn with Alt-drag.
        if (mode == Mode.ExNew && moved)
        {
            var rr = SKRect.Create(Math.Min(mx, T2X(mqT)), Math.Min(my, W2Y(mqY)), Math.Abs(mx - T2X(mqT)), Math.Abs(my - W2Y(mqY)));
            var col = Th.Hues[ExNextHue() % Th.Hues.Length];
            ui.Fill(rr, 8, col.A(0.08f));
            ui.Stroke(rr, 8, col.A(0.9f), 1.4f);
            string s = Th.Time(Math.Abs(X2T(mx) - mqT), 2);
            float pw = ui.Measure(s, 11, true) + 16;
            var pr = new SKRect(rr.Left, rr.Top - 26, rr.Left + pw, rr.Top - 4);
            ui.Fill(pr, 11, new SKColor(12, 13, 18, 235)); ui.Text(s, pr.MidX, pr.MidY, 11, Th.Text, true, 0);
        }
        c.Restore();
    }

    // ---------- test hooks ----------
    public SpeedZone TestExportZone(double t0, double t1, float y0, float y1) => AddExportZone(t0, t1, y0, y1);
    public (float x, float y) ExDragPoint(SpeedZone q) { var d = ExTab(q).drag; return (d.MidX, d.MidY); }
    public (float x, float y) ExPlayPoint(SpeedZone q) { var d = ExTab(q).play; return (d.MidX, d.MidY); }
    public SpeedZone SoloZone => Player.Playing ? soloZ : null;
    public (float x, float y) ExTitlePoint(SpeedZone q) { var t = ExTab(q); return (t.play.Right + 14, t.tab.MidY); }
    public int ExCount(SpeedZone q) => ExNodes(q).Count;
    public bool AltDrag(SKCanvas c, float w, float h, float x0, float y0, float x1, float y1)
    {
        queue.Enqueue(new In { Kind = InKind.Move, X = x0, Y = y0 }); Frame(c, w, h);
        queue.Enqueue(new In { Kind = InKind.Down, X = x0, Y = y0, Button = 0, Clicks = 1, Alt = true }); Frame(c, w, h);
        queue.Enqueue(new In { Kind = InKind.Move, X = (x0 + x1) / 2, Y = (y0 + y1) / 2, Alt = true }); Frame(c, w, h);
        queue.Enqueue(new In { Kind = InKind.Move, X = x1, Y = y1, Alt = true }); Frame(c, w, h);
        queue.Enqueue(new In { Kind = InKind.Up, X = x1, Y = y1, Button = 0, Alt = true }); Frame(c, w, h);
        return true;
    }
}
