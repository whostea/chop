using SkiaSharp;

namespace Chop;

sealed partial class Stage
{
    readonly SKPaint paint = new() { IsAntialias = true };
    float[] wTop = new float[4096], wBot = new float[4096];
    bool dragStarted; float dragPressX, dragPressY;

    static readonly double[] Steps = { 0.0005, 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600, 7200, 21600 };
    static readonly SKColor Ink = new(12, 14, 18), MuteCol = new(255, 176, 84), ZoneCol = new(150, 128, 255), FastCol = new(94, 230, 160), SlowCol = new(255, 150, 90);

    // Panel layout, computed once per frame before input so hit tests and drawing agree.
    const float DockH = 64, DockSpace = DockH + 28;
    SKRect dockRect, ctxRect, volRect, updRect, ctxNameRect, volBtnRect;
    readonly Spring ctxA = new(0, 520, 0.8f), volA = new(0, 520, 0.85f);
    object ctxShown;   // what the panel shows while it slides away

    void LayoutPanels()
    {
        float dw = Math.Min(W - 24, 720);
        dockRect = new SKRect((W - dw) / 2, H - DockH - 16, (W + dw) / 2, H - 16);
        if (ctx is Node cn && !P.Nodes.Contains(cn) || ctx is SpeedZone cz && !P.Zones.Contains(cz)) ctx = null;
        if (ctx != null) ctxShown = ctx;
        float ca = ctxA.To(ctx != null ? 1 : 0, dt);
        ctxRect = PanelRect(ctxShown, ca);
        float va = volA.To(volOpen ? 1 : 0, dt);
        volRect = new SKRect(volBtnRect.MidX - 150, dockRect.Top - 10 - 132 + 12 * (1 - va), volBtnRect.MidX + 150, dockRect.Top - 10 + 12 * (1 - va));
        if (volRect.Right > W - 12) volRect.Offset(W - 12 - volRect.Right, 0);
        updRect = new SKRect(W - 236, RulerH + 12, W - 16, RulerH + 46);
        overUi = dockRect.Contains(mx, my) || (ca > 0.5f && ctxRect.Contains(mx, my)) || (va > 0.5f && volRect.Contains(mx, my))
                 || ((update != null || downloading) && updRect.Contains(mx, my));
        if (ca < 0.01f && ctx == null) ctxShown = null;
        // A press outside the open pop-ups closes them (the press still does its normal job).
        if ((ui.Pressed || rPressed) && volOpen && !volRect.Contains(mx, my) && !volBtnRect.Contains(mx, my)) volOpen = false;
    }

    // ---------- the panel under a node ----------

    const int SpeedLane = -1;
    int edLane = Fx.Gain;                       // which curve the node panel edits
    List<ZPt> edPts; int edIdx = -1, edDrag; bool edPushed; SKRect edArea; float edU0, edU1;
    static readonly SKColor[] LaneCol = { new(255, 206, 92), new(92, 200, 255), new(255, 120, 170), new(120, 230, 150) };

    static float PanelH(object target) => target is SpeedZone ? 250 : 312;

    // The panel is part of the graph: it hangs under its node in world space and zooms with the camera, within
    // limits that keep it readable. It is drawn in its own units (1 unit = 1 px at scale ctxK) from origin ctxO.
    float ctxK = 1; SKPoint ctxO;
    SKRect ToLocal(SKRect r) => new((r.Left - ctxO.X) / ctxK, (r.Top - ctxO.Y) / ctxK, (r.Right - ctxO.X) / ctxK, (r.Bottom - ctxO.Y) / ctxK);
    SKRect ToScreen(SKRect r) => new(ctxO.X + r.Left * ctxK, ctxO.Y + r.Top * ctxK, ctxO.X + r.Right * ctxK, ctxO.Y + r.Bottom * ctxK);

    SKRect PanelRect(object target, float a)
    {
        var r = target is Node n ? NodeRect(n) : target is SpeedZone q ? ZoneRect(q) : SKRect.Empty;
        if (r.IsEmpty) return SKRect.Empty;
        float k = (float)Math.Clamp(z, 0.45, 1.6);
        float h = PanelH(target), w = Math.Max(r.Width / k, 640);
        // As wide as the node (so its curves line up with it), centred under it when the node is shorter.
        float left = r.Width / k >= 640 ? r.Left : r.MidX - w * k / 2;
        float top = r.Bottom + (10 - 8 * (1 - a)) * k;
        ctxK = k; ctxO = new SKPoint(left, top);
        return new SKRect(left, top, left + w * k, top + h * k);
    }

    // ---------- background ----------

    void DrawGrid()
    {
        var c = ui.C;
        double major = Steps[^1];
        foreach (double s in Steps) if (s * pps >= 110) { major = s; break; }
        double minor = major / 5 * pps >= 14 ? major / 5 : major / 2 * pps >= 14 ? major / 2 : major;
        float x0 = T2X(0);
        if (x0 > 0) { paint.Style = SKPaintStyle.Fill; paint.Color = new SKColor(0, 0, 0, 70); c.DrawRect(0, RulerH, x0, H - RulerH, paint); }

        paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; paint.IsAntialias = false;
        double tFirst = Math.Floor(X2T(0) / minor) * minor;
        for (double t = tFirst; ; t += minor)
        {
            float x = MathF.Round(T2X(t)) + 0.5f;
            if (x > W) break;
            bool maj = Math.Abs(t / major - Math.Round(t / major)) < 1e-6;
            paint.Color = Math.Abs(t) < minor / 2 ? Th.Axis : maj ? Th.GridMajor : Th.Grid;
            c.DrawLine(x, RulerH, x, H, paint);
        }
        // Rows share the zoom with time: the grid stays square-ish at any zoom.
        double row = RowSnap;
        while (row * z < 12) row *= 5;
        double yFirst = Math.Floor(Y2W(RulerH) / row) * row;
        for (double wy = yFirst; ; wy += row)
        {
            float y = MathF.Round(W2Y(wy)) + 0.5f;
            if (y > H) break;
            bool maj = Math.Abs(wy / (row * 5) - Math.Round(wy / (row * 5))) < 1e-6;
            paint.Color = maj ? Th.GridMajor : Th.Grid;
            c.DrawLine(0, y, W, y, paint);
        }
        paint.IsAntialias = true; paint.Style = SKPaintStyle.Fill;

        // Speed zones tint their stretch of time across the whole canvas.
        foreach (var q in P.Zones)
        {
            float a = T2X(q.T0), b = T2X(q.T1);
            if (q.Export || b < 0 || a > W) continue;
            paint.Color = ZoneCol.A(q.Selected ? 0.06f : 0.035f);
            c.DrawRect(a, RulerH, b - a, H - RulerH, paint);
        }

        // Everything outside start..end is not part of the result.
        float xa = T2X(P.Start), xb = T2X(P.End);
        paint.Color = new SKColor(0, 0, 0, 80);
        if (xa > 0) c.DrawRect(0, RulerH, Math.Min(xa, W), H - RulerH, paint);
        if (xb < W && P.Nodes.Count > 0) c.DrawRect(Math.Max(xb, 0), RulerH, W - Math.Max(xb, 0), H - RulerH, paint);
    }

    void DrawFft(GRContext gr)
    {
        if (!fft.Active) return;
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        fft.Draw(c, 0, RulerH, W, H, gr);
        c.Restore();
    }

    // ---------- inline text ----------

    /// <summary>The text being typed, with its caret (or the select-all highlight). Returns the width.</summary>
    float DrawEdit(float x, float cy, float size, bool bold, SKColor col)
    {
        editBlink += dt;
        float w = ui.Measure(editText, size, bold);
        if (editAll && w > 0) ui.Fill(new SKRect(x - 2, cy - size * 0.72f, x + w + 2, cy + size * 0.72f), 3, Th.Accent.A(0.55f));
        ui.Text(editText, x, cy, size, col, bold);
        float cx = x + ui.Measure(editText[..Math.Min(caret, editText.Length)], size, bold);
        if (!editAll && editBlink % 1f < 0.55f) ui.Line(cx + 0.5f, cy - size * 0.7f, cx + 0.5f, cy + size * 0.7f, col, 1.3f);
        return w;
    }

    // ---------- comments ----------

    void DrawComments()
    {
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        foreach (var cm in P.Comments)
        {
            var r = CommentRect(cm);
            float pop = cm.Pop.To(1, dt);
            if (r.Right < -20 || r.Left > W + 20 || r.Bottom < RulerH - 20 || r.Top > H + 20) continue;
            var col = Th.Hues[cm.Hue % Th.Hues.Length];
            bool sel = selComment == cm, hot = hoverC == cm || grabC == cm;
            float sa = ui.Sp("cs" + cm.GetHashCode(), 0, 500, 1).To(sel ? 1 : hot ? 0.5f : 0, dt);
            float th = CommentTitleH, rad = 9;
            c.Save();
            c.Scale(pop, pop, Math.Clamp(r.MidX, 0, W), r.Top);
            ui.Fill(r, rad, col.A(0.07f + 0.03f * sa));
            c.Save();
            // An anti-aliased rounded clip makes a coverage mask per node; small cards (many on screen) take a plain
        // rect clip instead, their corners are a pixel or two.
        ui.ClipCard(r, rad);
            ui.Fill(new SKRect(r.Left, r.Top, r.Right, r.Top + th), 0, col.A(0.26f + 0.14f * sa));
            float ts = Math.Min(12.5f, th * 0.56f), tx = Math.Max(r.Left, 0) + 10;
            if (edit == cm) DrawEdit(tx, r.Top + th / 2, ts, true, Th.Text);
            else ui.Text(ui.Fit(cm.Text, Math.Max(20, r.Right - tx - 10), ts, true), tx, r.Top + th / 2, ts, Th.Text.A(0.92f), true);
            c.Restore();
            ui.Stroke(r, rad, col.A(0.45f + 0.5f * sa), 1 + 0.6f * sa);
            float ga = 0.35f + 0.6f * sa;
            ui.Line(r.Right - 12, r.Bottom - 4, r.Right - 4, r.Bottom - 12, col.A(ga), 1.4f);
            ui.Line(r.Right - 8, r.Bottom - 4, r.Right - 4, r.Bottom - 8, col.A(ga), 1.4f);
            c.Restore();
        }
        c.Restore();
    }

    // ---------- media ----------

    void DrawMedia()
    {
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        foreach (var m in P.Media)
        {
            var r = MediaRect(m);
            float pop = m.Pop.To(1, dt), sel = m.Sel.To(m.Selected ? 1 : 0, dt), hot = m.Hot.To(hoverM == m || grabM == m ? 1 : 0, dt);
            if (r.Right < -40 || r.Left > W + 40 || r.Bottom < RulerH - 40 || r.Top > H + 40) continue;
            float rad = Math.Min(10, Math.Min(r.Width, r.Height) / 6);
            c.Save();
            if (pop != 1) c.Scale(pop, pop, Math.Clamp(r.MidX, 0, W), r.MidY);
            ui.Glow(r, rad, 22, 6, new SKColor(0, 0, 0, 130));
            ui.Fill(r, rad, Th.NodeBg);
            c.Save();
            // An anti-aliased rounded clip makes a coverage mask per node; small cards (many on screen) take a plain
        // rect clip instead, their corners are a pixel or two.
        ui.ClipCard(r, rad);
            paint.Color = SKColors.White; paint.Style = SKPaintStyle.Fill; paint.FilterQuality = SKFilterQuality.Medium;
            bool drawn = m.Asset.Ready && m.Asset.DrawFrame(c, r, paint, time);
            paint.FilterQuality = SKFilterQuality.None;
            if (!drawn)
            {
                ui.Text(ui.Fit(m.Asset.Name, Math.Max(20, r.Width - 20), 11.5f, true), r.MidX, r.MidY - 8, 11.5f, Th.Text.A(0.8f), true, 0);
                ui.Text(m.Asset.Error != null ? "can't open" : "loading…", r.MidX, r.MidY + 10, 10.5f, Th.Dim, false, 0);
                if (m.Asset.Loading) Anim.Busy = true;
            }
            if (m.Asset.Animated) Anim.Busy = true;
            c.Restore();
            ui.Stroke(r, rad, Th.Mix(new SKColor(255, 255, 255, (byte)(20 + 40 * hot)), Th.Accent, sel), 1 + 0.6f * sel);
            if (Math.Max(hot, sel) > 0.02f && r.Width > 30)
            {
                float ga = Math.Max(hot, sel);
                ui.Line(r.Right - 12, r.Bottom - 4, r.Right - 4, r.Bottom - 12, Th.Text.A(0.8f * ga), 1.4f);
                ui.Line(r.Right - 8, r.Bottom - 4, r.Right - 4, r.Bottom - 8, Th.Text.A(0.8f * ga), 1.4f);
                if (r.Width > 120 && r.Height > 40)
                {
                    string nm = ui.Fit(m.Asset.Name, r.Width - 24, 10.5f, true);
                    float tw = ui.Measure(nm, 10.5f, true);
                    var lr = new SKRect(r.Left + 6, r.Top + 6, r.Left + 18 + tw, r.Top + 24);
                    ui.Fill(lr, 6, new SKColor(0, 0, 0, (byte)(150 * ga)));
                    ui.Text(nm, lr.Left + 6, lr.MidY, 10.5f, Th.Text.A(ga), true);
                }
            }
            c.Restore();
        }
        c.Restore();
    }

    // ---------- speed zones ----------

    void DrawZones()
    {
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        foreach (var q in P.Zones)
        {
            if (q.Export) continue; // drawn as frames
            var r = ZoneRect(q);
            float pop = q.Pop.To(1, dt), sel = q.Sel.To(q.Selected ? 1 : 0, dt), hot = q.Hot.To(hoverZ == q || grabZ == q ? 1 : 0, dt);
            if (r.Right < -40 || r.Left > W + 40 || r.Bottom < RulerH - 40 || r.Top > H + 40) continue;
            float rad = Math.Min(11, Math.Min(r.Height / 5, r.Width / 2));
            c.Save();
            if (pop != 1) c.Scale(pop, pop, Math.Clamp(r.MidX, 0, W), r.MidY);
            ui.Glow(r, rad, 18, 5, new SKColor(0, 0, 0, 120));
            if (sel > 0.01f) { var g = r; g.Inflate(2, 2); ui.Glow(g, rad, 20, 0, ZoneCol.A(0.5f * sel)); }
            ui.Fill(r, rad, Th.Mix(new SKColor(22, 22, 34), new SKColor(30, 30, 46), hot * 0.6f + sel * 0.4f));
        float hh = HeaderH(r);
            c.Save();
            // An anti-aliased rounded clip makes a coverage mask per node; small cards (many on screen) take a plain
        // rect clip instead, their corners are a pixel or two.
        ui.ClipCard(r, rad);
            ui.Fill(new SKRect(r.Left, r.Top, r.Right, r.Top + hh), 0, ZoneCol.A(0.30f + 0.12f * hot));
            DrawZoneCurve(q, r, Math.Max(hot, sel));
            c.Restore();
            ui.Stroke(r, rad, Th.Mix(ZoneCol.A(0.5f + 0.3f * hot), Th.Text, sel * 0.6f), 1 + 0.6f * sel);
            if (r.Width > 60 && hh >= 12)
            {
                c.Save(); c.ClipRect(r);
                float tx = Math.Clamp(r.Left + 10, 10, Math.Max(10, r.Right - 80)), cy = r.Top + hh / 2;
                Icon("speed", new SKRect(tx - 2, cy - 7, tx + 12, cy + 7), Th.Text.A(0.9f));
                var (lo, hi) = q.Range();
                string s = Math.Abs(hi - lo) < 0.005 ? $"{lo:0.00}×" : $"{lo:0.00}–{hi:0.00}×";
                float nw = ui.Text("speed zone", tx + 18, cy, 11.5f, Th.Text.A(0.85f + 0.15f * hot), true);
                ui.Text(s, tx + 26 + nw, cy, 10.5f, Th.Mix(ZoneCol, Th.Text, 0.4f));
                if (r.Width > 260)
                    ui.Text($"{Th.Time(q.Len, 1)} → plays {Th.Time(SpeedZone.PlayTime(new[] { q }, q.T0, q.T1), 1)}", Math.Min(r.Right, W) - 10, cy, 10.5f, Th.Dim, false, 1);
                c.Restore();
            }
            float ha = Math.Max(hot, sel * 0.7f);
            if (ha > 0.02f)
            {
                float gh = Math.Min(26, r.Height * 0.34f);
                ui.Fill(new SKRect(r.Left + 3, r.MidY - gh / 2, r.Left + 5.5f, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
                ui.Fill(new SKRect(r.Right - 5.5f, r.MidY - gh / 2, r.Right - 3, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
                ui.Fill(new SKRect(r.MidX - 12, r.Bottom - 4, r.MidX + 12, r.Bottom - 2), 1, Th.Text.A(0.4f * hot));
            }
            c.Restore();
        }
        c.Restore();
    }

    /// <summary>The speed curve: 1x through the middle, 2x at the top, 0.5x at the bottom; faster is green, slower orange.</summary>
    void DrawZoneCurve(SpeedZone q, SKRect r, float focus)
    {
        var c = ui.C;
        var (bt, bb) = CurveBand(r);
        if (bb - bt < 8 || r.Width < 6) return;
        float y1 = (bt + bb) / 2;
        using (var dash = SKPathEffect.CreateDash(new[] { 4f, 4f }, 0))
        {
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; paint.Color = Th.Text.A(0.22f); paint.PathEffect = dash;
            c.DrawLine(r.Left, y1, r.Right, y1, paint);
            paint.Color = Th.Text.A(0.08f);
            c.DrawLine(r.Left, bt, r.Right, bt, paint); c.DrawLine(r.Left, bb, r.Right, bb, paint);
            paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
        }
        if (r.Width > 90 && bb - bt > 50)
        {
            float lx = Math.Min(r.Right, W) - 8;
            ui.Text("2×", lx, bt + 6, 9, Th.Text.A(0.35f), false, 1);
            ui.Text("1×", lx, y1 - 7, 9, Th.Text.A(0.35f), false, 1);
            ui.Text("0.5×", lx, bb - 6, 9, Th.Text.A(0.35f), false, 1);
        }
        // Sample the curve once per pixel on screen.
        float xa = Math.Max(r.Left, -2), xb = Math.Min(r.Right, W + 2);
        if (xb - xa < 2) return;
        using var line = new SKPath();
        using var up = new SKPath(); using var dn = new SKPath();
        int n = (int)(xb - xa) + 1;
        for (int i = 0; i < n; i++)
        {
            float x = xa + i;
            double u = (x - r.Left) / r.Width;
            float y = CurvePos(r, u, q.ValueAt(u)).Y;
            if (i == 0) line.MoveTo(x, y); else line.LineTo(x, y);
        }
        // Fill between the curve and the 1x line, split into the faster and the slower part.
        using (var area = new SKPath(line))
        {
            area.LineTo(xb, y1); area.LineTo(xa, y1); area.Close();
            c.Save(); c.ClipRect(new SKRect(xa, bt - 2, xb, y1));
            paint.Color = FastCol.A(0.16f + 0.06f * focus); c.DrawPath(area, paint);
            c.Restore();
            c.Save(); c.ClipRect(new SKRect(xa, y1, xb, bb + 2));
            paint.Color = SlowCol.A(0.16f + 0.06f * focus); c.DrawPath(area, paint);
            c.Restore();
        }
        paint.Style = SKPaintStyle.Stroke; paint.StrokeJoin = SKStrokeJoin.Round;
        using (var mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4))
        {
            paint.MaskFilter = mf; paint.StrokeWidth = 4; paint.Color = ZoneCol.A(0.5f + 0.3f * focus);
            c.DrawPath(line, paint);
            paint.MaskFilter = null;
        }
        paint.StrokeWidth = 2; paint.Color = Th.Mix(ZoneCol, SKColors.White, 0.55f);
        c.DrawPath(line, paint);
        paint.Style = SKPaintStyle.Fill;

        // The playhead's current speed inside the zone.
        if (P.Cursor > q.T0 && P.Cursor < q.T1)
        {
            double u = (P.Cursor - q.T0) / q.Len;
            var p = CurvePos(r, u, q.ValueAt(u));
            paint.Color = SKColors.White; c.DrawCircle(p, 3.5f, paint);
        }

    }

    void Handle(SKPoint a, SKPoint b, SKColor col)
    {
        ui.Line(a.X, a.Y, b.X, b.Y, Th.Text.A(0.6f), 1.2f);
        var hr = new SKRect(b.X - 4, b.Y - 4, b.X + 4, b.Y + 4);
        ui.Fill(hr, 1.5f, SKColors.White);
        ui.Stroke(hr, 1.5f, col, 1.4f);
    }

    // ---------- nodes ----------

    static SKColor NodeColor(Node n)
    {
        uint h = 2166136261;
        foreach (char ch in n.Clip.Path) h = (h ^ ch) * 16777619;
        return n.Mute ? new SKColor(96, 102, 114) : SKColor.FromHsl(h % 360, 72, 64);
    }

    /// <summary>Color of the currently playing node(s) under the playhead, gain-weighted when overlapping.</summary>
    SKColor? ActiveTrackColor()
    {
        double t = P.Cursor;
        float r = 0, g = 0, b = 0, wSum = 0;
        foreach (var n in P.Nodes)
        {
            if (n.Mute || t < n.Pos || t >= n.End) continue;
            float w = MathF.Max(0.05f, Db.Gain(n.GainDb));
            var c = NodeColor(n);
            r += c.Red * w; g += c.Green * w; b += c.Blue * w; wSum += w;
        }
        if (wSum <= 0) return null;
        return new SKColor((byte)Math.Clamp(r / wSum, 0, 255), (byte)Math.Clamp(g / wSum, 0, 255), (byte)Math.Clamp(b / wSum, 0, 255));
    }

    void DrawNodes()
    {
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(0, RulerH, W, H));
        for (int i = ghosts.Count - 1; i >= 0; i--)
        {
            var (n, age) = ghosts[i];
            age += dt;
            if (age > 0.22f) { ghosts.RemoveAt(i); continue; }
            ghosts[i] = (n, age);
            float k = age / 0.22f;
            n.Pop.Snap(1 - 0.12f * k);
            using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * (1 - k))) };
            c.SaveLayer(lp);
            DrawNode(n);
            c.Restore();
            Anim.Busy = true;
        }
        bool playing = Player.Playing;
        double tA = X2T(-80), tB = X2T(W + 80), yA = Y2W(RulerH - 80), yB = Y2W(H + 80);
        foreach (var n in P.Nodes)
        {
            if (n.End < tA || n.Pos > tB || n.Bottom < yA || n.Y > yB)
            {
                if (n.Vx.X != 0 || n.Vy.X != 0) { n.Vx.Snap(0); n.Vy.Snap(0); }
                n.LastPos = n.Pos; n.LastY = n.Y; n.Placed = true;
                continue;
            }
            bool carried = (mode == Mode.Move && n.Selected) || (mode == Mode.CommentMove && origs.Any(o => o.n == n));
            bool dragging = carried || ((mode is Mode.TrimL or Mode.TrimR or Mode.NodeHeight) && n == grab);
            if (!n.Placed) { n.LastPos = n.Pos; n.LastY = n.Y; n.Placed = true; }
            if (dragging) { n.Vx.Snap(0); n.Vy.Snap(0); }
            else
            {
                // The card keeps its old place for a moment and springs to the new one (undo, snapping, nudges).
                if (n.Pos != n.LastPos) { float off = (float)(n.LastPos - n.Pos); if (Math.Abs(off * pps) < 3000) n.Vx.X += off; }
                if (n.Y != n.LastY) n.Vy.X += n.LastY - n.Y;
                n.Vx.To(0, dt); n.Vy.To(0, dt);
            }
            n.LastPos = n.Pos; n.LastY = n.Y;
            n.Pop.Step(dt);
            n.Lift.To(carried && moved ? 1 : 0, dt);
            n.Sel.To(n.Selected ? 1 : 0, dt);
            n.Hot.To(hover == n || grab == n || ctx == n ? 1 : 0, dt);
            n.Live.To(playing && !n.Mute && P.Cursor >= n.Pos && P.Cursor < n.End ? 1 : 0, dt);
            DrawNode(n);
        }
        c.Restore();
    }

    void DrawNode(Node n)
    {
        var c = ui.C;
        var r = NodeRect(n);
        if (r.Right < -60 || r.Left > W + 60 || r.Bottom < RulerH - 60 || r.Top > H + 60) return;
        // On screen: its waveform is wanted (a decode pass that keeps only peaks, cached on disk).
        n.Clip.Need(Clip.Peaks, r.Width > 40 ? 1 : 2);
        float lift = n.Lift.X, sel = n.Sel.X, hot = n.Hot.X, live = n.Live.X;
        var col = NodeColor(n);
        if (r.Height < 9 || r.Width < 4)
        {
            // Far out: a node is a few pixels, so it is a plain tinted bar (no shadow, clip, waveform or text).
            paint.Style = SKPaintStyle.Fill; paint.Shader = null; paint.IsAntialias = false;
            paint.Color = sel > 0.5f ? Th.Accent : live > 0.5f ? Th.Mix(col, SKColors.White, 0.5f) : col.A(n.Mute ? 0.35f : 0.75f);
            c.DrawRect(r.Left, r.Top, Math.Max(1, r.Width), Math.Max(1, r.Height), paint);
            paint.IsAntialias = true;
            return;
        }
        float rad = Math.Min(11, Math.Min(r.Height / 5, r.Width / 2));
        c.Save();
        float pop = n.Pop.X;
        if (pop != 1) c.Scale(pop, pop, Math.Clamp(r.MidX, 0, W), r.MidY);
        if (lift > 0.001f) c.Translate(0, -3 * lift);

        // One soft layer per card: the drop shadow, which a selection glow replaces (both would double the fill).
        if ((r.Height >= 24 || lift > 0.01f) && !(sel > 0.99f && r.Height >= 24)) ui.Glow(r, rad, 18 + 30 * lift, 5 + 14 * lift, new SKColor(0, 0, 0, (byte)((120 + 80 * lift) * (1 - sel))));
        if (live > 0.01f) ui.Glow(r, rad, r.Height >= 24 ? 26 : 10, 0, col.A(0.45f * live));
        // Glows are fill-rate: on small cards (lots of them on screen) the accent outline says "selected" well enough.
        if (sel > 0.01f && r.Height >= 24) { var g = r; g.Inflate(2, 2); ui.Glow(g, rad, 20, 0, Th.Accent.A(0.5f * sel)); }
        var bodyCol = Th.Mix(Th.NodeBg, new SKColor(36, 40, 50), hot * 0.6f + sel * 0.4f);
        ui.Fill(r, rad, bodyCol);

        float hh = HeaderH(r);
        c.Save();
        // An anti-aliased rounded clip makes a coverage mask per node; small cards (many on screen) take a plain
        // rect clip instead, their corners are a pixel or two.
        ui.ClipCard(r, rad);
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(0, r.Top), new SKPoint(0, r.Top + Math.Max(1, hh)), new[] { col.A(0.42f + 0.12f * hot), col.A(0.16f) }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            { var hr = ui.Visible(new SKRect(r.Left, r.Top, r.Right, r.Top + hh), 4); c.DrawRect(hr, paint); }
            paint.Shader = null;
        }

        var clip = n.Clip;
        float top = r.Top + hh + 3, bot = r.Bottom - 5;
        if (r.Width >= 5 && bot - top > 4)
        {
            if (clip.HasPeaks || clip.Ready)
            {
                int wn = BuildWave(n, r, top, bot);
                if (wn > 0)
                {
                    // Opaque (pre-mixed with the card): a zoomed-in card can fill the screen with columns, and an opaque
                    // fill is a plain copy where a translucent one is a blend per pixel.
                    DrawWave(wn, Th.Mix(bodyCol, col.WithAlpha(255), (n.Mute ? 0.5f : 0.92f) * col.Alpha / 255f).WithAlpha(255));
                    if (live > 0.01f)
                    {
                        c.Save();
                        c.ClipRect(new SKRect(r.Left, top - 2, T2X(P.Cursor), bot + 2));
                        DrawWave(wn, Th.Mix(col, SKColors.White, 0.65f).A(live));
                        c.Restore();
                    }
                }
            }
            if (clip.Loading && clip.PeakFrames < clip.Frames)
            {
                float xd = clip.Rate > 0 ? r.Left + (float)((clip.PeakFrames / (double)clip.Rate - n.SrcStart) / n.Rate * pps) : r.Left;
                xd = Math.Clamp(xd, r.Left, r.Right);
                paint.Color = new SKColor(0, 0, 0, 70);
                c.DrawRect(xd, top - 3, r.Right - xd, bot - top + 8, paint);
                float sw = 220, sx = Math.Max(xd, 0) + (time * 520) % (Math.Max(1, Math.Min(r.Right, W) - Math.Max(xd, 0)) + sw) - sw;
                using var sh = SKShader.CreateLinearGradient(new SKPoint(sx, 0), new SKPoint(sx + sw, 0), new[] { SKColors.Transparent, col.A(0.22f), SKColors.Transparent }, SKShaderTileMode.Clamp);
                paint.Shader = sh;
                c.DrawRect(xd, r.Top, r.Right - xd, r.Height, paint);
                paint.Shader = null;
                Anim.Busy = true;
            }
            else if (clip.Error != null && !clip.HasPeaks) ui.Text(clip.Missing ? "file not found" : "can't decode", r.MidX, (top + bot) / 2, 11, Th.Dim, false, 0);

            if (n.HasAuto && r.Width > 8)
            {
                // Its curves, thin, over the waveform.
                float xa = Math.Max(r.Left, -2), xb = Math.Min(r.Right, W + 2);
                for (int k = 0; k < Fx.Count; k++)
                {
                    if (n.Auto[k] is not { Count: > 0 } pts || xb - xa < 1) continue;
                    using var lpth = new SKPath();
                    for (float px = xa; px <= xb; px += 2)
                    {
                        double vv = Bez.ValueAt(pts, (px - r.Left) / r.Width);
                        float py = bot - (float)((vv - Fx.Min[k]) / (Fx.Max[k] - Fx.Min[k])) * (bot - top);
                        if (px == xa) lpth.MoveTo(px, py); else lpth.LineTo(px, py);
                    }
                    paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.5f; paint.Color = LaneCol[k].A(0.9f);
                    c.DrawPath(lpth, paint);
                    paint.Style = SKPaintStyle.Fill;
                }
            }

            float fi = (float)(n.FadeIn * pps), fo = (float)(n.FadeOut * pps);
            paint.Color = new SKColor(0, 0, 0, 105);
            if (fi > 2) { using var p = new SKPath(); p.MoveTo(r.Left, r.Top); p.LineTo(r.Left + fi, r.Top); p.LineTo(r.Left, r.Bottom); p.Close(); c.DrawPath(p, paint); ui.Line(r.Left, r.Bottom, r.Left + fi, r.Top, Th.Text.A(0.7f)); }
            if (fo > 2) { using var p = new SKPath(); p.MoveTo(r.Right, r.Top); p.LineTo(r.Right - fo, r.Top); p.LineTo(r.Right, r.Bottom); p.Close(); c.DrawPath(p, paint); ui.Line(r.Right - fo, r.Top, r.Right, r.Bottom, Th.Text.A(0.7f)); }
        }
        c.Restore();

        ui.Stroke(r, rad, Th.Mix(Th.Mix(Th.Line, col.A(0.9f), 0.25f + 0.3f * hot), Th.Accent, sel), 1 + 0.6f * sel);

        var mr = MuteRect(r);
        if (r.Width > 54 && hh >= 14)
        {
            c.Save();
            c.ClipRect(r);
            float tx = Math.Clamp(r.Left + 10, 10, Math.Max(10, r.Right - 70));
            float right = mr.IsEmpty ? Math.Min(r.Right, W) - 8 : mr.Left - 7;
            string badge = "";
            if (Math.Abs(n.Rate - 1) > 1e-4) badge += $"  {n.Rate:0.00}×" + (n.KeepPitch ? " ♪" : "");
            if (n.Semis != 0) badge += $"  {n.Semis:+0;-0} st";
            if (n.GainDb != 0) badge += $"  {n.GainDb:+0.0;-0.0} dB";
            string dur = Th.Time(n.Len, n.Len < 10 ? 2 : 1);
            float dw = ui.Measure(dur, 10.5f) + 12, room = right - tx - dw + 2;
            if (edit == n && ctx != n)
            {
                ui.Fill(new SKRect(tx - 5, r.Top + 2, Math.Max(tx + 60, right), r.Top + hh - 2), 4, new SKColor(10, 11, 14, 215));
                DrawEdit(tx, r.Top + hh / 2, 11.5f, true, Th.Text);
            }
            else
            {
                string name = ui.Fit(n.Name, Math.Max(0, room - ui.Measure(badge, 10.5f)), 11.5f, true);
                float nw = ui.Text(name, tx, r.Top + hh / 2, 11.5f, Th.Text.A(0.75f + 0.25f * Math.Max(sel, hot)), true);
                if (room > nw + 20) ui.Text(badge, tx + nw, r.Top + hh / 2, 10.5f, col);
                if (r.Width > 120) ui.Text(dur, right, r.Top + hh / 2, 10.5f, Th.Dim, false, 1);
            }
            c.Restore();
        }

        if (!mr.IsEmpty)
        {
            float ma = Math.Max(n.Mute ? 1 : 0, Math.Max(hot, sel * 0.6f));
            if (ma > 0.02f)
            {
                bool over = hover == n && hoverMute;
                ui.Fill(mr, 4, n.Mute ? MuteCol.A(ma) : Th.Mix(Th.Ctl, Th.CtlHot, over ? 1 : 0).A(0.9f * ma));
                Icon(n.Mute ? "muted" : "volume", new SKRect(mr.MidX - 6, mr.MidY - 6, mr.MidX + 6, mr.MidY + 6), n.Mute ? Ink : Th.Text.A((over ? 1 : 0.7f) * ma));
            }
        }

        // Handles appear on hover: fade knobs in the top corners, trim grips on the edges, height grip at the bottom.
        float ha = Math.Max(hot, sel * 0.7f);
        if (ha > 0.02f && r.Width > 44)
        {
            paint.Style = SKPaintStyle.Fill; paint.Color = Th.Text.A(ha);
            c.DrawCircle(r.Left + (float)(n.FadeIn * pps), r.Top + 6, 3.5f, paint);
            c.DrawCircle(r.Right - (float)(n.FadeOut * pps), r.Top + 6, 3.5f, paint);
            float gh = Math.Min(26, r.Height * 0.34f);
            ui.Fill(new SKRect(r.Left + 3, r.MidY - gh / 2, r.Left + 5.5f, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
            ui.Fill(new SKRect(r.Right - 5.5f, r.MidY - gh / 2, r.Right - 3, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
            if (r.Height > 26)
            {
                float gx = Math.Clamp(r.MidX, Math.Max(r.Left, 0) + 20, Math.Max(Math.Max(r.Left, 0) + 20, Math.Min(r.Right, W) - 20));
                ui.Fill(new SKRect(gx - 12, r.Bottom - 4, gx + 12, r.Bottom - 2), 1, Th.Text.A((hover == n && hoverZone == Mode.NodeHeight || grab == n && mode == Mode.NodeHeight ? 0.9f : 0.4f) * hot));
            }
        }
        c.Restore();
    }

    float waveX0;

    /// <summary>
    /// Draws what BuildWave left in wTop/wBot: one aliased rectangle per pixel column. The same envelope as a filled
    /// outline, but an anti-aliased polygon (or one path of thousands of strokes) with steep edges on every column is
    /// the slowest thing Skia can be asked to fill when zoomed in; separate rects are plain span fills (and one
    /// batch on the GPU).
    /// </summary>
    void DrawWave(int count, SKColor col)
    {
        paint.Shader = null; paint.Color = col; paint.Style = SKPaintStyle.Fill; paint.IsAntialias = false;
        var c = ui.C;
        var vb = c.LocalClipBounds;
        for (int i = 0; i < count; i++)
        {
            float t = Math.Max(wTop[i], vb.Top - 1), b = Math.Min(wBot[i], vb.Bottom + 1);
            if (b > t) c.DrawRect(waveX0 + i, t, 1, b - t, paint);
        }
        paint.IsAntialias = true;
    }

    /// <summary>Filled min/max envelope, one column per pixel, mapped back into the source through the node's speed.</summary>
    int BuildWave(Node n, SKRect r, float top, float bot, double ppsHere = 0, float clipL = -4, float clipR = float.NaN)
    {
        double pps = ppsHere > 0 ? ppsHere : this.pps;
        float xa = Math.Max(r.Left, clipL), xb = Math.Min(r.Right, float.IsNaN(clipR) ? W + 4 : clipR);
        int count = (int)(xb - xa) + 1;
        if (count < 2) return 0;
        if (wTop.Length < count) { wTop = new float[count + 512]; wBot = new float[count + 512]; }
        var clip = n.Clip;
        double k = n.Rate * clip.Rate, span = k / pps;
        float mid = (top + bot) / 2, amp = (bot - top) / 2 * 0.97f, gain = Math.Min(4f, Db.Gain(n.GainDb));
        float pmn = 0, pmx = 0;
        for (int i = 0; i < count; i++)
        {
            double f0 = n.SrcStart * clip.Rate + (xa + i - r.Left) / pps * k, f1 = f0 + span;
            clip.MinMax(f0, f1, out float mn, out float mx);
            float lo = mn, hi = mx;
            if (i > 0) { if (lo > pmx) lo = pmx; if (hi < pmn) hi = pmn; }
            pmn = mn; pmx = mx;
            wTop[i] = mid - Math.Clamp(hi * gain, -1, 1) * amp - 0.6f;
            wBot[i] = mid - Math.Clamp(lo * gain, -1, 1) * amp + 0.6f;
        }
        // At least one pixel tall, so silence is still a line.
        for (int i = 0; i < count; i++)
            if (wBot[i] - wTop[i] < 1) { float m = (wTop[i] + wBot[i]) / 2; wTop[i] = m - 0.5f; wBot[i] = m + 0.5f; }
        waveX0 = MathF.Floor(xa);
        return count;
    }

    // ---------- overlays ----------

    void DrawOverlays()
    {
        var c = ui.C;
        // Outside a chosen export range the canvas goes dim, so what will be exported is obvious.
        bool ranged = P.Nodes.Count > 0 && (P.Start > 1e-9 || !double.IsNaN(P.EndMark));
        float dimA = rangeDim.To(ranged ? 1 : 0, dt);
        if (dimA > 0.01f)
        {
            float xa = Math.Clamp(T2X(P.Start), 0, W), xb = Math.Clamp(T2X(P.End), 0, W);
            paint.Style = SKPaintStyle.Fill; paint.IsAntialias = false; paint.Color = new SKColor(4, 5, 8, (byte)(120 * dimA));
            if (xa > 0) c.DrawRect(0, RulerH, xa, H - RulerH, paint);
            if (xb < W) c.DrawRect(xb, RulerH, W - xb, H - RulerH, paint);
            paint.IsAntialias = true;
        }
        if (mode == Mode.Marquee && moved)
        {
            var r = SKRect.Create(Math.Min(mx, T2X(mqT)), Math.Min(my, W2Y(mqY)), Math.Abs(mx - T2X(mqT)), Math.Abs(my - W2Y(mqY)));
            ui.Fill(r, 4, Th.Accent.A(0.10f));
            ui.Stroke(r, 4, Th.Accent.A(0.8f));
        }
        DrawExportTabs();
        float sa = snapA.To(!double.IsNaN(snapLine) && mode != Mode.None ? 1 : 0, dt);
        if (!double.IsNaN(snapLine)) snapShown = snapLine;
        if (sa > 0.01f) ui.Line(T2X(snapShown), RulerH, T2X(snapShown), H, Th.Accent.A(0.7f * sa), 1);

        // Files in the air: preview cards with real lengths, straight from the headers.
        float da = dragA.To(dragFiles != null ? 1 : 0, dt);
        if (da > 0.01f && dragMeta.Count > 0)
        {
            bool first = P.Nodes.Count == 0 && P.Media.Count == 0;
            double t = first ? 0 : Math.Max(0, X2T(dragX));
            float wy = first ? 0 : (float)(Math.Round((Y2W(Math.Max(dragY, RulerH)) - Node.H / 2) / RowSnap) * RowSnap);
            foreach (var (name, sec) in dragMeta)
            {
                bool media = sec < 0;
                float x = T2X(t), y = W2Y(wy), w = media ? (float)(220 * 16 / 9.0 * z) : sec > 0 ? (float)(sec * pps) : 160;
                float hgt = (media ? 220 : Node.H) * (float)z;
                var r = new SKRect(x, y, x + Math.Max(8, w), y + Math.Max(10, hgt));
                ui.Fill(r, 10, Th.Accent.A(0.10f * da));
                using (var dash = SKPathEffect.CreateDash(new[] { 7f, 5f }, time * 30))
                {
                    paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.4f; paint.Color = Th.Accent.A(0.9f * da); paint.PathEffect = dash;
                    c.DrawRoundRect(r, 10, 10, paint);
                    paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
                }
                c.Save(); c.ClipRect(r);
                ui.Text(ui.Fit(name, Math.Max(40, r.Width - 20), 12, true), Math.Max(r.Left, 0) + 10, r.Top + 14, 12, Th.Text.A(da), true);
                ui.Text(media ? "image / video" : sec > 0 ? Th.Time(sec, 2) : "reading…", Math.Max(r.Left, 0) + 10, r.Top + 32, 11, Th.Accent.A(da));
                c.Restore();
                if (shift) wy += (media ? 220 : Node.H) + 12; else t += media ? 220 * 16 / 9.0 / TS : sec;
            }
            Anim.Busy = true;
        }

        float ea = emptyA.To(P.Nodes.Count == 0 && P.Media.Count == 0 && dragFiles == null && pending.Count == 0 ? 1 : 0, dt);
        if (ea > 0.01f)
        {
            float cx = W / 2, cy = (RulerH + H - DockSpace) / 2, breathe = 0.85f + 0.15f * MathF.Sin(time * 1.6f);
            ui.Text("Drop audio anywhere", cx, cy - 12, 26, Th.Text.A(ea * breathe), true, 0);
            ui.Text("images and videos too · wheel zooms · right-drag pans · right-click a node for its controls · F1 for all keys", cx, cy + 22, 12.5f, Th.Dim.A(ea), false, 0);
            if (ea > 0.5f) Anim.Busy = true;
        }
    }
    double snapShown;

    // ---------- ruler, markers, notes, playhead ----------

    void DrawRuler()
    {
        var c = ui.C;
        float xa = T2X(P.Start), xb = T2X(P.End), xc = T2X(P.Cursor);
        bool has = P.Nodes.Count > 0;

        if (has)
        {
            ui.Line(xa, RulerH, xa, H, Th.StartCol.A(0.55f), 1);
            ui.Line(xb, RulerH, xb, H, Th.EndCol.A(0.55f), 1);
        }
        foreach (var m in P.Marks)
        {
            float x = T2X(m.T);
            if (x < -2 || x > W + 2) continue;
            ui.Line(x, RulerH, x, H, Th.Hues[m.Hue % Th.Hues.Length].A(selMark == m ? 0.85f : 0.4f), selMark == m ? 1.4f : 1);
        }
        using (var mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5))
        {
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 3; paint.Color = Th.Accent.A(0.55f); paint.MaskFilter = mf;
            c.DrawLine(xc, RulerH, xc, H, paint);
            paint.MaskFilter = null; paint.Style = SKPaintStyle.Fill;
        }
        ui.Line(xc, RulerH, xc, H, SKColors.White.WithAlpha(235), 1.2f);

        paint.Style = SKPaintStyle.Fill; paint.Color = Th.Panel.A(0.94f);
        c.DrawRect(0, 0, W, RulerH, paint);
        ui.Line(0, RulerH - 0.5f, W, RulerH - 0.5f, new SKColor(255, 255, 255, 18));
        ui.Line(0, FlagH + 0.5f, W, FlagH + 0.5f, new SKColor(255, 255, 255, 9));

        double major = Steps[^1];
        foreach (double s in Steps) if (s * pps >= 110) { major = s; break; }
        int dec = major >= 1 ? 0 : major >= 0.1 ? 1 : major >= 0.01 ? 2 : major >= 0.001 ? 3 : 4;
        double minor = major / 5 * pps >= 14 ? major / 5 : major;
        for (double t = Math.Floor(X2T(0) / minor) * minor; ; t += minor)
        {
            float x = T2X(t);
            if (x > W) break;
            bool maj = Math.Abs(t / major - Math.Round(t / major)) < 1e-6;
            ui.Line(x, RulerH - (maj ? 9 : 4), x, RulerH, maj ? Th.Dim : Th.Dim.A(0.5f));
            if (maj && t >= -1e-9) ui.Text(Th.Time(Math.Abs(t) < 1e-9 ? 0 : t, dec), x + 5, FlagH + 11, 10.5f, Th.Dim);
        }

        // Speed zones on the ruler: where the tempo bends.
        foreach (var q in P.Zones)
        {
            float a = T2X(q.T0), b = T2X(q.T1);
            if (b < 0 || a > W) continue;
            if (q.Export) ui.Fill(new SKRect(a, RulerH - 13, b, RulerH - 10), 1.5f, ExCol(q).A(q.Selected ? 0.95f : 0.6f));
            else ui.Fill(new SKRect(a, RulerH - 8, b, RulerH - 4), 2, ZoneCol.A(q.Selected ? 0.95f : 0.6f));
        }

        if (has)
        {
            using (var sh = SKShader.CreateLinearGradient(new SKPoint(xa, 0), new SKPoint(Math.Max(xa + 1, xb), 0), new[] { Th.StartCol.A(0.75f), Th.EndCol.A(0.75f) }, SKShaderTileMode.Clamp))
            {
                paint.Shader = sh;
                c.DrawRect(xa, RulerH - 3, xb - xa, 3, paint);
                paint.Shader = null;
            }
            if (mode is Mode.Range or Mode.MarkA or Mode.MarkB && moved)
            {
                string len = Th.Time(P.End - P.Start, 2);
                if (SpeedZone.PlayTime(P.FrozenZones(), P.Start, P.End) is var pl && Math.Abs(pl - (P.End - P.Start)) > 0.005) len += "  →  " + Th.Time(pl, 2);
                float pw = ui.Measure(len, 11.5f, true) + 22, px = Math.Clamp((xa + xb) / 2, pw / 2 + 6, W - pw / 2 - 6);
                var pr = new SKRect(px - pw / 2, RulerH + 8, px + pw / 2, RulerH + 32);
                ui.Fill(pr, 12, new SKColor(10, 11, 15, 235));
                ui.Stroke(pr, 12, Th.Accent.A(0.6f));
                ui.Text(len, px, pr.MidY, 11.5f, Th.Text, true, 0);
            }
            Flag(xa, "START", Th.StartCol, false, mode == Mode.MarkA);
            Flag(xb, double.IsNaN(P.EndMark) ? "END · auto" : "END", Th.EndCol, true, mode == Mode.MarkB);
        }

        foreach (var m in P.Marks)
        {
            float pop = m.Pop.To(1, dt);
            var r = MarkRect(m);
            if (r.Right < -4 || r.Left > W + 4) continue;
            var col = Th.Hues[m.Hue % Th.Hues.Length];
            bool sel = selMark == m, hot = hoverMark == m || grabMark == m;
            c.Save();
            c.Scale(pop, pop, r.Left, r.Bottom);
            if (sel || hot) ui.Glow(r, 4, 12, 0, col.A(sel ? 0.8f : 0.45f));
            ui.Line(r.Left + 0.75f, 2, r.Left + 0.75f, RulerH, col, 1.5f);
            ui.Fill(r, 4, col);
            if (edit == m) DrawEdit(r.Left + 7, r.MidY, 10.5f, true, Ink);
            else if (m.Text != "") { c.Save(); c.ClipRect(r); ui.Text(m.Text, r.Left + 7, r.MidY, 10.5f, Ink, true); c.Restore(); }
            c.Restore();
        }

        using (var p = new SKPath())
        {
            p.MoveTo(xc - 7, RulerH - 16); p.LineTo(xc + 7, RulerH - 16); p.LineTo(xc + 7, RulerH - 8); p.LineTo(xc, RulerH - 1); p.LineTo(xc - 7, RulerH - 8); p.Close();
            paint.Color = SKColors.White;
            c.DrawPath(p, paint);
        }
    }

    void Flag(float x, string label, SKColor col, bool left, bool active)
    {
        float w = ui.Measure(label, 9.5f, true) + 12;
        float y0 = FlagH + 3, y1 = FlagH + 18;
        var r = left ? new SKRect(x - w, y0, x, y1) : new SKRect(x, y0, x + w, y1);
        bool hot = Math.Abs(mx - x) <= 9 && my <= RulerH && mode == Mode.None && hoverMark == null;
        float h = ui.Sp("flag" + label[0], 0, 500, 0.8f).To(hot || active ? 1 : 0, dt);
        if (h > 0.01f) ui.Glow(r, 4, 12, 0, col.A(0.6f * h));
        ui.Fill(r, 4, col);
        ui.Text(label, r.MidX, r.MidY, 9.5f, Ink, true, 0);
        ui.Line(x, y0, x, RulerH, col, 1.5f + h);
    }

    // ---------- glass ----------

    readonly SKPaint glassPaint = new() { IsAntialias = true, FilterQuality = SKFilterQuality.Low };
    SKImageFilter glassBlur; float glassSigma;

    /// <summary>
    /// Frosted glass: what is already drawn under r is copied off the surface, blurred and drawn back clipped to
    /// the rounded rect, then tinted, given a top sheen and a hairline outline. Without a surface (some test
    /// paths) it falls back to a translucent fill.
    /// </summary>
    void Glass(SKRect r, float rad, float alpha = 1, SKColor? outline = null)
    {
        if (alpha <= 0.01f || r.Width < 2 || r.Height < 2) return;
        var c = ui.C;
        ui.Glow(r, rad, 36, 12, new SKColor(0, 0, 0, (byte)(150 * alpha)));
        bool blurred = false;
        if (frameSurf != null)
        {
            var m = c.TotalMatrix;
            float scale = MathF.Sqrt(Math.Abs(m.ScaleX * m.ScaleY - m.SkewX * m.SkewY));
            float sigma = 18 * Math.Max(0.5f, scale);
            var dev = m.MapRect(r);
            dev.Inflate(sigma * 2, sigma * 2);
            var ir = SKRectI.Intersect(SKRectI.Round(dev), c.DeviceClipBounds);
            if (ir.Width > 2 && ir.Height > 2)
            {
                c.Flush();
                using var img = frameSurf.Snapshot(ir);
                if (img != null)
                {
                    if (glassBlur == null || glassSigma != sigma) { glassBlur?.Dispose(); glassBlur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp); glassSigma = sigma; }
                    c.Save();
                    // An anti-aliased rounded clip makes a coverage mask per node; small cards (many on screen) take a plain
        // rect clip instead, their corners are a pixel or two.
        ui.ClipCard(r, rad);
                    c.ResetMatrix();
                    glassPaint.ImageFilter = glassBlur;
                    glassPaint.Color = SKColors.White.WithAlpha((byte)(255 * alpha));
                    c.DrawImage(img, ir.Left, ir.Top, glassPaint);
                    glassPaint.ImageFilter = null;
                    c.Restore();
                    blurred = true;
                }
            }
        }
        ui.Fill(r, rad, new SKColor(24, 26, 34, (byte)((blurred ? 120 : 235) * alpha)));
        // Sheen: light from above, fading down the panel.
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(0, r.Top), new SKPoint(0, r.Top + Math.Min(r.Height, 60)), new[] { new SKColor(255, 255, 255, (byte)(22 * alpha)), SKColors.Transparent }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            c.DrawRoundRect(r, rad, rad, paint);
            paint.Shader = null;
        }
        var o = outline ?? new SKColor(255, 255, 255, 46);
        ui.Stroke(r, rad, o.A(alpha), 1.2f);
        var inner = r; inner.Inflate(-1.5f, -1.5f);
        ui.Stroke(inner, Math.Max(0, rad - 1.5f), new SKColor(255, 255, 255, (byte)(10 * alpha)), 1);
    }

    // ---------- icons ----------

    readonly SKPaint iconPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };

    /// <summary>Line icons drawn on a 24-unit grid and fitted into r.</summary>
    void Icon(string name, SKRect r, SKColor col)
    {
        var c = ui.C;
        float s = Math.Min(r.Width, r.Height) / 24f;
        c.Save();
        c.Translate(r.MidX - 12 * s, r.MidY - 12 * s);
        c.Scale(s, s);
        iconPaint.Color = col; iconPaint.StrokeWidth = Math.Max(1.7f, 1.2f / s); iconPaint.Style = SKPaintStyle.Stroke;
        using var p = new SKPath();
        void Fill() { iconPaint.Style = SKPaintStyle.Fill; c.DrawPath(p, iconPaint); iconPaint.Style = SKPaintStyle.Stroke; }
        switch (name)
        {
            case "play": p.MoveTo(8, 5); p.LineTo(19, 12); p.LineTo(8, 19); p.Close(); Fill(); break;
            case "stop": p.AddRoundRect(new SKRect(6.5f, 6.5f, 17.5f, 17.5f), 2, 2); Fill(); break;
            case "loop":
                p.AddArc(new SKRect(4, 6, 20, 18), -60, 300); c.DrawPath(p, iconPaint);
                p.Reset(); p.MoveTo(12.6f, 5.4f); p.LineTo(16.2f, 6.8f); p.LineTo(15.2f, 10.4f); c.DrawPath(p, iconPaint);
                break;
            case "volume":
                p.MoveTo(4, 9.5f); p.LineTo(8, 9.5f); p.LineTo(13, 5); p.LineTo(13, 19); p.LineTo(8, 14.5f); p.LineTo(4, 14.5f); p.Close(); c.DrawPath(p, iconPaint);
                p.Reset(); p.AddArc(new SKRect(11, 8, 19, 16), -50, 100); c.DrawPath(p, iconPaint);
                p.Reset(); p.AddArc(new SKRect(10, 4.5f, 22, 19.5f), -50, 100); c.DrawPath(p, iconPaint);
                break;
            case "muted":
                p.MoveTo(4, 9.5f); p.LineTo(8, 9.5f); p.LineTo(13, 5); p.LineTo(13, 19); p.LineTo(8, 14.5f); p.LineTo(4, 14.5f); p.Close(); c.DrawPath(p, iconPaint);
                c.DrawLine(16, 9.5f, 21, 14.5f, iconPaint); c.DrawLine(21, 9.5f, 16, 14.5f, iconPaint);
                break;
            case "gear":
                c.DrawCircle(12, 12, 3, iconPaint);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * MathF.PI / 4, ca = MathF.Cos(a), sa = MathF.Sin(a);
                    c.DrawLine(12 + ca * 6.2f, 12 + sa * 6.2f, 12 + ca * 8.8f, 12 + sa * 8.8f, iconPaint);
                }
                c.DrawCircle(12, 12, 6.2f, iconPaint);
                break;
            case "help":
                c.DrawCircle(12, 12, 9, iconPaint);
                p.MoveTo(9.3f, 9.5f); p.CubicTo(9.3f, 6.2f, 14.8f, 6.2f, 14.8f, 9.6f); p.CubicTo(14.8f, 11.6f, 12, 11.8f, 12, 14); c.DrawPath(p, iconPaint);
                iconPaint.Style = SKPaintStyle.Fill; c.DrawCircle(12, 17.3f, 1.2f, iconPaint); iconPaint.Style = SKPaintStyle.Stroke;
                break;
            case "full":
                p.MoveTo(4, 9); p.LineTo(4, 4); p.LineTo(9, 4); p.MoveTo(15, 4); p.LineTo(20, 4); p.LineTo(20, 9);
                p.MoveTo(20, 15); p.LineTo(20, 20); p.LineTo(15, 20); p.MoveTo(9, 20); p.LineTo(4, 20); p.LineTo(4, 15);
                c.DrawPath(p, iconPaint);
                break;
            case "open":
                p.MoveTo(3.5f, 7); p.LineTo(3.5f, 18.5f); p.LineTo(20.5f, 18.5f); p.LineTo(20.5f, 8.5f); p.LineTo(11.5f, 8.5f); p.LineTo(9.5f, 6); p.LineTo(3.5f, 6); p.Close();
                c.DrawPath(p, iconPaint);
                c.DrawLine(12, 11, 12, 16, iconPaint); c.DrawLine(9.5f, 13.5f, 14.5f, 13.5f, iconPaint);
                break;
            case "speed":
            case "zone":
                p.MoveTo(3, 16); p.CubicTo(8, 16, 9, 6, 14, 7); p.CubicTo(17, 7.5f, 18, 12, 21, 12); c.DrawPath(p, iconPaint);
                if (name == "zone") { c.DrawLine(3, 4, 3, 20, iconPaint); c.DrawLine(21, 4, 21, 20, iconPaint); }
                break;
            case "split":
                c.DrawCircle(6.5f, 6.5f, 3, iconPaint); c.DrawCircle(6.5f, 17.5f, 3, iconPaint);
                c.DrawLine(9, 8.3f, 20, 16, iconPaint); c.DrawLine(9, 15.7f, 20, 8, iconPaint);
                break;
            case "copy":
                p.AddRoundRect(new SKRect(8.5f, 8.5f, 19.5f, 19.5f), 2.5f, 2.5f); c.DrawPath(p, iconPaint);
                p.Reset(); p.MoveTo(15.5f, 6); p.LineTo(15.5f, 4.5f); p.LineTo(4.5f, 4.5f); p.LineTo(4.5f, 15.5f); p.LineTo(6, 15.5f); c.DrawPath(p, iconPaint);
                break;
            case "trash":
                c.DrawLine(4, 6.5f, 20, 6.5f, iconPaint);
                p.MoveTo(9, 6.5f); p.LineTo(9.8f, 3.8f); p.LineTo(14.2f, 3.8f); p.LineTo(15, 6.5f); c.DrawPath(p, iconPaint);
                p.Reset(); p.MoveTo(6, 6.5f); p.LineTo(7, 20); p.LineTo(17, 20); p.LineTo(18, 6.5f); c.DrawPath(p, iconPaint);
                c.DrawLine(10, 10, 10, 16.5f, iconPaint); c.DrawLine(14, 10, 14, 16.5f, iconPaint);
                break;
            case "close": c.DrawLine(6, 6, 18, 18, iconPaint); c.DrawLine(18, 6, 6, 18, iconPaint); break;
            case "magnet":
                p.MoveTo(17.5f, 4); p.LineTo(17.5f, 12); p.ArcTo(new SKRect(6.5f, 6.5f, 17.5f, 17.5f), 0, 180, false); p.LineTo(6.5f, 4);
                c.DrawPath(p, iconPaint);
                c.DrawLine(3.5f, 8, 9.5f, 8, iconPaint); c.DrawLine(14.5f, 8, 20.5f, 8, iconPaint);
                break;
            case "flat": c.DrawLine(3, 12, 21, 12, iconPaint); p.MoveTo(3, 7); p.CubicTo(9, 7, 9, 17, 15, 17); iconPaint.Color = col.A(0.4f); c.DrawPath(p, iconPaint); break;
            case "pitch":
                // A note that keeps its pitch: a quaver with a lock bar.
                c.DrawCircle(8.5f, 16.5f, 3, iconPaint);
                p.MoveTo(11.5f, 16.5f); p.LineTo(11.5f, 4.5f); p.LineTo(17.5f, 6.5f); c.DrawPath(p, iconPaint);
                break;
            case "rename": p.MoveTo(5, 19); p.LineTo(6, 15); p.LineTo(16, 5); p.LineTo(19, 8); p.LineTo(9, 18); p.Close(); c.DrawPath(p, iconPaint); break;
            case "drag":
                c.DrawLine(12, 4, 12, 15, iconPaint);
                p.MoveTo(7.5f, 10.5f); p.LineTo(12, 15); p.LineTo(16.5f, 10.5f); c.DrawPath(p, iconPaint);
                c.DrawLine(5, 19.5f, 19, 19.5f, iconPaint);
                break;
            case "folder":
                p.MoveTo(3.5f, 7); p.LineTo(3.5f, 18.5f); p.LineTo(20.5f, 18.5f); p.LineTo(20.5f, 8.5f); p.LineTo(11.5f, 8.5f); p.LineTo(9.5f, 6); p.LineTo(3.5f, 6); p.Close();
                c.DrawPath(p, iconPaint);
                c.DrawLine(3.5f, 11, 20.5f, 11, iconPaint);
                break;
            case "launch":
                p.MoveTo(11, 5); p.LineTo(5, 5); p.LineTo(5, 19); p.LineTo(19, 19); p.LineTo(19, 13); c.DrawPath(p, iconPaint);
                c.DrawLine(12, 12, 19.5f, 4.5f, iconPaint);
                p.Reset(); p.MoveTo(14, 4.5f); p.LineTo(19.5f, 4.5f); p.LineTo(19.5f, 10); c.DrawPath(p, iconPaint);
                break;
            case "range":
                c.DrawLine(4.5f, 5, 4.5f, 19, iconPaint); c.DrawLine(19.5f, 5, 19.5f, 19, iconPaint);
                c.DrawLine(7.5f, 12, 16.5f, 12, iconPaint);
                p.MoveTo(10, 9); p.LineTo(7.5f, 12); p.LineTo(10, 15); c.DrawPath(p, iconPaint);
                p.Reset(); p.MoveTo(14, 9); p.LineTo(16.5f, 12); p.LineTo(14, 15); c.DrawPath(p, iconPaint);
                break;
            case "save":
                p.MoveTo(5, 4.5f); p.LineTo(16.5f, 4.5f); p.LineTo(19.5f, 7.5f); p.LineTo(19.5f, 19.5f); p.LineTo(4.5f, 19.5f); p.LineTo(4.5f, 4.5f); c.DrawPath(p, iconPaint);
                p.Reset(); p.AddRect(new SKRect(8, 13, 16, 19.5f)); c.DrawPath(p, iconPaint);
                break;
        }
        c.Restore();
    }

    /// <summary>Round icon button with a hover plate and a tooltip. Returns true on click.</summary>
    bool IconButton(string id, SKRect r, string icon, string tip, bool on = false, bool enabled = true, SKColor? onCol = null)
    {
        bool hot = enabled && ui.Hot(r);
        if (hot && ui.Pressed) ui.Active = id;
        bool held = ui.Active == id && ui.Down;
        bool click = ui.Active == id && ui.Released && hot;
        float h = ui.Sp(id + "h").To(hot ? 1 : 0, dt), pr = ui.Sp(id + "p", 0, 900, 0.75f).To(held ? 1 : 0, dt), o = ui.Sp(id + "o").To(on ? 1 : 0, dt);
        var oc = onCol ?? Th.Accent;
        float rad = Math.Min(r.Width, r.Height) / 2;
        var c = ui.C;
        c.Save();
        float sc = 1 - 0.08f * pr;
        c.Scale(sc, sc, r.MidX, r.MidY);
        if (o > 0.01f) { ui.Glow(r, rad, 14, 0, oc.A(0.35f * o)); ui.Fill(r, rad, oc.A(0.9f * o)); }
        if (h > 0.01f) ui.Fill(r, rad, new SKColor(255, 255, 255, (byte)(22 * h * (1 - o * 0.5f))));
        var ic = enabled ? Th.Mix(Th.Mix(Th.Text.A(0.78f), Th.Text, h), Ink, o) : Th.Dim.A(0.45f);
        float isz = Math.Min(r.Width, r.Height) * 0.56f;
        Icon(icon, new SKRect(r.MidX - isz / 2, r.MidY - isz / 2, r.MidX + isz / 2, r.MidY + isz / 2), ic);
        c.Restore();
        if (hot && tip != null)
        {
            float ta = ui.Sp(id + "t", 0, 300, 1).To(1, dt);
            tips.Add((tip, inPanel ? ToScreen(r) : r, ta));
        }
        else ui.Sp(id + "t", 0, 300, 1).Snap(0);
        return click;
    }

    readonly List<(string text, SKRect r, float a)> tips = new();

    void DrawTips()
    {
        foreach (var (text, r, a) in tips)
        {
            if (a < 0.05f) continue;
            float w = ui.Measure(text, 11) + 16;
            float x = Math.Clamp(r.MidX - w / 2, 6, W - w - 6), y = r.Top - 30;
            var tr = new SKRect(x, y, x + w, y + 22);
            ui.Fill(tr, 7, new SKColor(8, 9, 12, (byte)(230 * a)));
            ui.Stroke(tr, 7, new SKColor(255, 255, 255, (byte)(24 * a)));
            ui.Text(text, tr.MidX, tr.MidY, 11, Th.Text.A(a), false, 0);
        }
        tips.Clear();
    }

    // ---------- panels ----------

    static string DbText(double v) => v <= -60 ? "-inf" : v.ToString("+0.0;-0.0;0.0") + " dB";

    void DrawPanels()
    {
        var c = ui.C;
        bool modal = settings || help;
        ui.Enabled = !modal && mode == Mode.None;

        DrawCtx();
        DrawVolume();
        DrawDock();

        if (downloading)
        {
            Anim.Busy = true;
            var r = new SKRect(W - 356, updRect.Top, W - 16, updRect.Bottom);
            Glass(r, 17);
            DrawProgress("updpill", new SKRect(r.Left + 12, r.Bottom - 10, r.Right - 12, r.Bottom - 6));
            ui.Text($"Chop {update?.Version}  ·  " + DownloadText(), r.Left + 14, r.Top + 13, 11, Th.Text);
        }
        else if (update != null)
        {
            string label = updateBusy ? updateStatus : updateReady ? "Restart to update" : "Update to " + update.Version;
            if (ui.Button("upd", updRect, label, false, true)) InstallUpdate();
        }

        // Toasts
        float ty = RulerH + 16, tcx = W / 2;
        for (int i = 0; i < toasts.Count; i++)
        {
            var (text, age) = toasts[i];
            age += dt; toasts[i] = (text, age);
            const float life = 3.4f;
            float a = Math.Min(1, age / 0.18f) * Math.Clamp((life - age) / 0.35f, 0, 1);
            float ease = 1 - MathF.Pow(1 - Math.Min(1, age / 0.3f), 3);
            float w = Math.Min(W - 24, ui.Measure(text, 12.5f) + 30);
            var r = new SKRect(tcx - w / 2, ty - 14 * (1 - ease), tcx + w / 2, ty - 14 * (1 - ease) + 32);
            ui.Glow(r, 16, 24, 6, new SKColor(0, 0, 0, (byte)(120 * a)));
            ui.Fill(r, 16, new SKColor(36, 40, 50).A(a));
            ui.Stroke(r, 16, new SKColor(255, 255, 255, (byte)(26 * a)));
            ui.Text(ui.Fit(text, w - 24, 12.5f), tcx, r.MidY, 12.5f, Th.Text.A(a), false, 0);
            ty += 38 * ease;
        }
        toasts.RemoveAll(t => t.age > 3.4f);
        DrawTips();

        ui.Enabled = true;
        float sa = settingsA.To(settings ? 1 : 0, dt), ha = helpA.To(help ? 1 : 0, dt);
        float scrim = Math.Max(sa, ha);
        if (scrim > 0.01f) { paint.Color = new SKColor(0, 0, 0, (byte)(130 * Math.Min(1, scrim))); paint.Style = SKPaintStyle.Fill; c.DrawRect(0, 0, W, H, paint); }
        if (sa > 0.01f) DrawSettings(sa);
        if (ha > 0.01f) DrawHelp(ha);
    }

    /// <summary>The glass dock at the bottom: open, speed zone, time, loop, play, drag out, volume, settings, help, full screen.</summary>
    void DrawDock()
    {
        var c = ui.C;
        var d = dockRect;
        Glass(d, d.Height / 2);
        bool playing = Player.Playing;
        float cy = d.MidY, bs = 38, gap = 6;
        bool can = P.Nodes.Count > 0 && P.End - P.Start > 0.005;

        // Centre: loop, play.
        var play = new SKRect(d.MidX - 25, cy - 25, d.MidX + 25, cy + 25);
        float pa = ui.Sp("playon", 0, 500, 0.8f).To(playing ? 1 : 0, dt);
        bool playHot = ui.Hot(play);
        if (playHot && ui.Pressed) ui.Active = "play";
        float ph = ui.Sp("playh").To(playHot ? 1 : 0, dt), pp = ui.Sp("playp", 0, 900, 0.75f).To(ui.Active == "play" && ui.Down ? 1 : 0, dt);
        if (ui.Active == "play" && ui.Released && playHot) TogglePlay();
        c.Save();
        float sc = (1 + 0.05f * ph) * (1 - 0.07f * pp);
        c.Scale(sc, sc, play.MidX, play.MidY);
        ui.Glow(play, 25, 22 + 10 * pa, 0, Th.Accent.A(0.35f + 0.3f * pa + 0.15f * ph));
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(0, play.Top), new SKPoint(0, play.Bottom), new[] { new SKColor(255, 130, 175), Th.Accent }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            c.DrawOval(play, paint);
            paint.Shader = null;
        }
        ui.Stroke(play, 25, new SKColor(255, 255, 255, 70), 1.2f);
        // Level ring around the button while playing.
        float lvl = Math.Clamp(Math.Max(meterL.X, meterR.X), 0, 1.2f);
        if (pa > 0.01f && lvl > 0.001f)
        {
            var ring = play; ring.Inflate(4, 4);
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 2.5f; paint.Color = Th.Mix(Th.Accent, SKColors.White, 0.4f).A(pa);
            float db = Math.Clamp((20 * MathF.Log10(Math.Max(1e-5f, lvl)) + 48) / 48, 0, 1);
            c.DrawArc(ring, -90, 360 * db, false, paint);
            paint.Style = SKPaintStyle.Fill;
        }
        Icon(playing ? "stop" : "play", new SKRect(play.MidX - 13 + (playing ? 0 : 1.5f), play.MidY - 13, play.MidX + 13 + (playing ? 0 : 1.5f), play.MidY + 13), Ink);
        c.Restore();
        if (playHot) tips.Add((playing ? "stop  Space" : "play  Space", play, 1));

        var loopR = new SKRect(play.Left - gap - bs - 4, cy - bs / 2, play.Left - gap - 4, cy + bs / 2);
        if (IconButton("loop", loopR, "loop", "loop  L", loop)) ToggleLoop();

        // Left: open files, speed zone, then the time readout up to the loop button.
        float x = d.Left + 13;
        if (IconButton("open", new SKRect(x, cy - bs / 2, x + bs, cy + bs / 2), "open", "open files  Ctrl+O")) OpenFiles();
        x += bs + gap;
        var zr = new SKRect(x, cy - bs / 2, x + bs, cy + bs / 2);
        if (ui.Hot(zr) && ui.Pressed) { zonePressX = mx; zonePressY = my; zoneDrag = false; }
        bool zClick = IconButton("zone", zr, "zone", "speed zone: click, or drag it onto the canvas  Z", false, true, ZoneCol);
        if (ui.Active == "zone" && ui.Down && !zoneDrag && (Math.Abs(mx - zonePressX) > 6 || Math.Abs(my - zonePressY) > 6)) zoneDrag = true;
        if (zClick && !zoneDrag) AddZone();
        if (zoneDrag && ui.Released)
        {
            zoneDrag = false;
            if (my > RulerH && my < d.Top - 4) AddZoneAt(mx, my);
        }
        x += bs + gap;
        if (IconButton("exz", new SKRect(x, cy - bs / 2, x + bs, cy + bs / 2), "range", "export zone around the selection  E · or Alt-drag a frame on the canvas", false, P.Nodes.Count > 0, Th.Hues[0])) AddExportZone();
        x += bs + gap;
        if (IconButton("snap", new SKRect(x, cy - bs / 2, x + bs, cy + bs / 2), "magnet", Cfg.I.Snap ? "snapping on (Shift: off while dragging)" : "snapping off (Shift: on while dragging)", Cfg.I.Snap))
        { Cfg.I.Snap = !Cfg.I.Snap; Cfg.I.Save(); }
        x += bs + 12;
        float timeRight = loopR.Left - 12;
        if (timeRight - x > 90)
        {
            ui.Text(Th.Time(P.Cursor, timeRight - x > 128 ? 3 : 1), x, cy - 6, 17, Th.Text, true);
            double len = ResultLen;
            string sub = P.Nodes.Count == 0 ? "no audio" : $"{Th.Time(P.End - P.Start, 1)}" + (P.FrozenZones().Length > 0 ? $" → {Th.Time(len, 1)}" : "");
            ui.Text(ui.Fit(sub, timeRight - x, 10.5f), x, cy + 13, 10.5f, Th.Dim);
        }

        // Right: drag out, then the round buttons.
        float rx = d.Right - 13 - bs;
        if (IconButton("full", new SKRect(rx, cy - bs / 2, rx + bs, cy + bs / 2), "full", "full screen  F11")) Host?.ToggleFullscreen();
        rx -= bs + gap;
        if (IconButton("help", new SKRect(rx, cy - bs / 2, rx + bs, cy + bs / 2), "help", "keys  F1")) help = true;
        rx -= bs + gap;
        if (IconButton("set", new SKRect(rx, cy - bs / 2, rx + bs, cy + bs / 2), "gear", "settings")) settings = true;
        rx -= bs + gap;
        volBtnRect = new SKRect(rx, cy - bs / 2, rx + bs, cy + bs / 2);
        if (IconButton("vol", volBtnRect, Db.Gain(Cfg.I.MonitorDb) <= 0 || Db.Gain(P.MasterDb) <= 0 ? "muted" : "volume", "volume", volOpen)) volOpen = !volOpen;
        rx -= 10;

        float dl = play.Right + gap + 4;
        if (rx - dl > 70)
        {
            var dr = new SKRect(dl, cy - 19, rx, cy + 19);
            if (ui.Hot(dr) && ui.Pressed) { dragPressX = mx; dragPressY = my; dragStarted = false; }
            bool hot = can && ui.Hot(dr);
            if (hot && ui.Pressed) ui.Active = "drag";
            bool click = ui.Active == "drag" && ui.Released && hot;
            float h = ui.Sp("dragh").To(hot ? 1 : 0, dt);
            ui.Fill(dr, 19, can ? Th.Mix(new SKColor(255, 255, 255, 18), new SKColor(255, 255, 255, 34), h) : new SKColor(255, 255, 255, 8));
            ui.Stroke(dr, 19, can ? Th.Accent.A(0.35f + 0.4f * h) : new SKColor(255, 255, 255, 20), 1.2f);
            float iw = 16;
            string lbl = can && dr.Width > 150 ? "DRAG OUT  " + Th.Time(ResultLen, 1) : dr.Width > 110 ? "DRAG OUT" : "";
            float tw = lbl == "" ? 0 : ui.Measure(lbl, 11.5f, true);
            float sx = dr.MidX - (iw + (tw > 0 ? 8 + tw : 0)) / 2;
            Icon("drag", new SKRect(sx, cy - 8, sx + iw, cy + 8), can ? Th.Text : Th.Dim.A(0.5f));
            if (tw > 0) ui.Text(lbl, sx + iw + 8, cy, 11.5f, can ? Th.Text : Th.Dim.A(0.5f), true);
            if (ui.Active == "drag" && ui.Down && !dragStarted && (Math.Abs(mx - dragPressX) > 5 || Math.Abs(my - dragPressY) > 5)) { dragStarted = true; DragOut(); }
            if (click && !dragStarted) CopyOut();
            if (hot) tips.Add(("drag into a DAW or a folder · click: copy as a file", dr, 1));
        }

        // A zone being dragged out of the dock: a ghost under the pointer until it is dropped.
        if (zoneDrag)
        {
            Anim.Busy = true;
            float gw = (float)(Math.Clamp(240 / pps, 0.5, 60) * pps), gh = 150 * (float)z;
            var g = new SKRect(mx - gw / 2, my - gh / 2, mx + gw / 2, my + gh / 2);
            ui.Fill(g, 10, ZoneCol.A(0.16f));
            using (var dash = SKPathEffect.CreateDash(new[] { 7f, 5f }, time * 30))
            {
                paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.4f; paint.Color = ZoneCol.A(0.95f); paint.PathEffect = dash;
                c.DrawRoundRect(g, 10, 10, paint);
                paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
            }
            ui.Text("speed zone", g.MidX, g.MidY, 12, Th.Text, true, 0);
        }
    }

    bool zoneDrag; float zonePressX, zonePressY;

    void DrawVolume()
    {
        float a = volA.X;
        if (a < 0.01f) return;
        var c = ui.C;
        var r = volRect;
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        Glass(r, 18, a);
        bool was = ui.Enabled;
        ui.Enabled = was && a > 0.9f;
        float x = r.Left + 14, w = r.Width - 28, y = r.Top + 14;
        MeterH(new SKRect(x, y, x + w, y + 5), meterL.X, peakHoldL);
        MeterH(new SKRect(x, y + 8, x + w, y + 13), meterR.X, peakHoldR);
        y += 24;
        double m = P.MasterDb;
        if (ui.Slider("master", new SKRect(x, y, x + w, y + 34), "master", ref m, -60, 12, 0, 0.5, DbText, 1)) { P.Push("master"); P.MasterDb = m; Changed(false); }
        y += 40;
        double mon = Cfg.I.MonitorDb;
        if (ui.Slider("monitor", new SKRect(x, y, x + w, y + 34), "app volume", ref mon, -60, 12, 0, 0.5, DbText, 1)) { Cfg.I.MonitorDb = mon; Player.SetMonitor(Db.Gain(mon)); Cfg.I.Save(); }
        ui.Enabled = was;
    }

    /// <summary>
    /// Controls of the right-clicked node (or speed zone), on glass right under it: name and actions, the static
    /// speed / pitch / gain, and a curve editor that runs along the node's own length for gain, pan, low-pass and
    /// high-pass automation (a zone shows its speed curve there).
    /// </summary>
    void DrawCtx()
    {
        float a = ctxA.X;
        if (a < 0.01f || ctxShown == null || ctxRect.IsEmpty) { ctxNameRect = SKRect.Empty; edPts = null; return; }
        var c = ui.C;
        bool was = ui.Enabled;
        ui.Enabled = was && ctx != null && a > 0.9f;
        // Draw and hit-test in panel units: the canvas is scaled, the pointer is mapped back.
        c.Save();
        c.Translate(ctxO.X, ctxO.Y); c.Scale(ctxK);
        float smx = mx, smy = my, sux = ui.Mx, suy = ui.My;
        mx = ui.Mx = (smx - ctxO.X) / ctxK; my = ui.My = (smy - ctxO.Y) / ctxK;
        inPanel = true;
        try { DrawCtxLocal(a); }
        finally
        {
            inPanel = false;
            mx = smx; my = smy; ui.Mx = sux; ui.My = suy;
            c.Restore();
            ctxNameRect = ctxNameRect.IsEmpty ? ctxNameRect : ToScreen(ctxNameRect);
            ui.Enabled = was;
        }
    }

    bool inPanel;

    void DrawCtxLocal(float a)
    {
        var c = ui.C;
        var r = ToLocal(ctxRect);
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        // A thin stem ties the panel to what it belongs to.
        var anchor = ToLocal(ctxShown is Node an ? NodeRect(an) : ZoneRect((SpeedZone)ctxShown));
        float sx0 = Math.Clamp(anchor.MidX, r.Left + 30, r.Right - 30);
        if (r.Top > anchor.Bottom) ui.Line(sx0, anchor.Bottom, sx0, r.Top, (ctxShown is Node sn ? NodeColor(sn) : ZoneCol).A(0.6f * a), 1.5f);
        Glass(r, 20, a, (ctxShown is Node n0 ? NodeColor(n0) : ZoneCol).A(0.6f));
        c.SaveLayer(lp);
        float x = r.Left + 18, right = r.Right - 14, y1 = r.Top + 28, bs = 32, gap = 4;

        float bx = right - bs;
        if (IconButton("cx", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "close", "close  Esc")) ctx = null;
        bx -= bs + gap + 8;
        if (ctxShown is Node n)
        {
            if (edLane < 0 || edLane >= Fx.Count) edLane = Fx.Gain;
            var sel = Selected;
            if (!sel.Contains(n)) sel = new List<Node> { n };
            if (IconButton("cdel", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "trash", "delete  Del")) { edIdx = -1; DeleteSelected(); ctx = null; }
            bx -= bs + gap;
            if (IconButton("cdup", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "copy", "duplicate  Ctrl+D")) Duplicate();
            bx -= bs + gap;
            bool canSplit = P.Cursor > n.Pos + 1e-4 && P.Cursor < n.End - 1e-4;
            if (IconButton("csplit", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "split", "split at the playhead  S", false, canSplit)) Split(false, sel.Count > 1 ? null : n);
            bx -= bs + gap;
            if (IconButton("cmute", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), n.Mute ? "muted" : "volume", n.Mute ? "unmute  Ctrl+M" : "mute  Ctrl+M", n.Mute, true, MuteCol)) { bool mu = !n.Mute; ApplyNodes(null, s => s.Mute = mu, false); }
            bx -= bs + gap;
            if (IconButton("crn", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "rename", "rename  F2")) BeginEdit(n, n.Name);
            bx -= bs + gap + 8;
            if (IconButton("crange", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "range", "export range = " + (sel.Count > 1 ? "these nodes" : "this node") + "  R")) RangeToSelection();
            bx -= bs + gap;
            if (IconButton("cext", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "launch", "open the file in its default app")) OpenFile(n.Clip.Path);
            bx -= bs + gap;
            if (IconButton("crev", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "folder", "show the file in " + FileManager + "  Ctrl+R · copy path  Ctrl+Shift+C")) RevealFile(n.Clip.Path);
            bx -= 12;

            paint.Color = NodeColor(n); paint.Style = SKPaintStyle.Fill;
            c.DrawCircle(x + 5, y1, 5, paint);
            ctxNameRect = new SKRect(x + 16, y1 - 15, bx, y1 + 15);
            string dur = (sel.Count > 1 ? sel.Count + " nodes · " : "") + Th.Time(n.Len, 2);
            float dw = ui.Measure(dur, 11) + 14;
            if (edit == n)
            {
                ui.Fill(ctxNameRect, 8, new SKColor(8, 9, 12, 220));
                ui.Stroke(ctxNameRect, 8, Th.Accent.A(0.8f));
                DrawEdit(ctxNameRect.Left + 8, y1, 13.5f, true, Th.Text);
            }
            else
            {
                bool nh = ui.Hot(ctxNameRect);
                if (nh) ui.Fill(ctxNameRect, 8, new SKColor(255, 255, 255, 14));
                ui.Text(ui.Fit(n.Name, ctxNameRect.Width - dw - 16, 13.5f, true), ctxNameRect.Left + 8, y1, 13.5f, Th.Text, true);
                ui.Text(dur, ctxNameRect.Right - 8, y1, 11, Th.Dim, false, 1);
                if (nh && ui.Pressed && ui.Enabled) { BeginEdit(n, n.Name); ui.Active = "cname"; }
            }

            // Static settings: speed (+ keep pitch), pitch, gain.
            float y2 = y1 + 46;
            float sw = (r.Width - 36 - 34 - 3 * 10) / 3, sx = x;
            double v = n.Rate;
            if (ui.Slider("speed", new SKRect(sx, y2 - 17, sx + sw, y2 + 17), "speed", ref v, 0.5, 2, 1, 0.01, s => s.ToString("0.00") + "×", 0.02)) ApplyNodes("rate", s => s.SetRate(v), true);
            sx += sw + 4;
            if (IconButton("keep", new SKRect(sx, y2 - 17, sx + 34, y2 + 17), "pitch", n.KeepPitch ? "keep pitch: on" : "keep pitch: off (nightcore)", n.KeepPitch)) { bool k = !n.KeepPitch; ApplyNodes(null, s => s.KeepPitch = k, true); }
            sx += 34 + 10;
            double st = n.Semis;
            if (ui.Slider("pitch", new SKRect(sx, y2 - 17, sx + sw, y2 + 17), "pitch", ref st, -12, 12, 0, 1, s => s.ToString("+0;-0;0") + " st")) ApplyNodes("pitch", s => s.Semis = (int)st, true);
            sx += sw + 10;
            double g = n.GainDb;
            if (ui.Slider("gain", new SKRect(sx, y2 - 17, r.Right - 18, y2 + 17), "gain", ref g, -60, 12, 0, 0.5, DbText, 1)) ApplyNodes("gain", s => s.GainDb = g, false);

            // Curve tabs.
            float y3 = y2 + 40, tx = x;
            ui.Text("CURVES", tx, y3, 9.5f, Th.Dim, true);
            tx += ui.Measure("CURVES", 9.5f, true) + 14;
            for (int i = 0; i < Fx.Count; i++)
            {
                bool has = n.Auto[i] is { Count: > 0 }, on = edLane == i;
                float tw = ui.Measure(Fx.Names[i], 11.5f, on) + 34;
                var tr = new SKRect(tx, y3 - 13, tx + tw, y3 + 13);
                bool hot = ui.Hot(tr);
                if (hot && ui.Pressed) { ui.Active = "lane" + i; if (edLane != i) { edLane = i; edIdx = -1; } }
                float o = ui.Sp("lane" + i, on ? 1 : 0, 520, 0.8f).To(on ? 1 : 0, dt), h = ui.Sp("laneh" + i).To(hot ? 1 : 0, dt);
                ui.Fill(tr, 13, Th.Mix(new SKColor(255, 255, 255, (byte)(10 + 14 * h)), LaneCol[i].A(0.85f), o));
                paint.Color = has ? (on ? Ink : LaneCol[i]) : (on ? Ink.WithAlpha(140) : Th.Dim.A(0.6f)); paint.Style = SKPaintStyle.Fill;
                if (has) c.DrawCircle(tr.Left + 13, y3, 3.5f, paint); else { paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.2f; c.DrawCircle(tr.Left + 13, y3, 3.2f, paint); paint.Style = SKPaintStyle.Fill; }
                ui.Text(Fx.Names[i], tr.Left + 23, y3, 11.5f, Th.Mix(Th.Text.A(0.8f + 0.2f * h), Ink, o), on);
                tx += tw + 6;
            }
            var cur = n.Auto[edLane];
            float rb = r.Right - 18 - 30;
            if (IconButton("lreset", new SKRect(rb, y3 - 15, rb + 30, y3 + 15), "flat", "remove the " + Fx.Names[edLane] + " curve", false, cur is { Count: > 0 }))
            { P.Push(); n.Auto[edLane] = null; edIdx = -1; Changed(true); }

            // The editor runs along the node: the same time under the same x as the track above.
            var area = new SKRect(x - 4, y3 + 22, r.Right - 14, r.Bottom - 14);
            var nr = ToLocal(NodeRect(n));
            bool aligned = nr.Width >= 220;
            float u0 = aligned ? nr.Left : area.Left + 8, u1 = aligned ? nr.Right : area.Right - 8;
            int lane = edLane;
            CurveEditor("ced", area, u0, u1, n.Auto[lane], () => n.Auto[lane] ??= new List<ZPt>(), Fx.Min[lane], Fx.Max[lane], Fx.Def[lane],
                vv => Fx.Format(lane, vv), LaneCol[lane], n.Len, n.Pos, nn => DrawEditorWave(n, area, u0, u1), lane == Fx.Pan ? new[] { "R", "C", "L" } : null);
        }
        else if (ctxShown is SpeedZone q)
        {
            ctxNameRect = SKRect.Empty;
            if (IconButton("zdel", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "trash", "delete zone  Del")) { P.Push(); P.Zones.Remove(q); ctx = null; Changed(true); }
            bx -= bs + gap;
            if (IconButton("zflat", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "flat", "flatten to 1×")) FlattenZone(q);
            bx -= bs + gap;
            if (IconButton("zrange", new SKRect(bx, y1 - bs / 2, bx + bs, y1 + bs / 2), "range", "export range = this zone  R")) SetRange(q.T0, q.T1, true);
            bx -= 12;
            Icon("zone", new SKRect(x - 2, y1 - 9, x + 16, y1 + 9), ZoneCol);
            var (lo, hi) = q.Range();
            float nw = ui.Text("Speed zone", x + 24, y1, 13.5f, Th.Text, true);
            string info = $"{lo:0.00}–{hi:0.00}×  ·  {Th.Time(q.T0, 1)} – {Th.Time(q.T1, 1)}  ·  plays {Th.Time(SpeedZone.PlayTime(new[] { q }, q.T0, q.T1), 2)} instead of {Th.Time(q.Len, 2)}";
            ui.Text(ui.Fit(info, bx - x - nw - 40, 11), x + 36 + nw, y1, 11, Th.Dim);
            var area = new SKRect(x - 4, y1 + 26, r.Right - 14, r.Bottom - 14);
            var zr = ToLocal(ZoneRect(q));
            bool aligned = zr.Width >= 220;
            float u0 = aligned ? zr.Left : area.Left + 8, u1 = aligned ? zr.Right : area.Right - 8;
            CurveEditor("zed", area, u0, u1, q.Pts, () => q.Pts, SpeedZone.MinV, SpeedZone.MaxV, 0,
                vv => Math.Pow(2, vv).ToString("0.00") + "×", ZoneCol, q.Len, q.T0, null, null);
        }
        c.Restore();
    }

    /// <summary>The node's waveform, faint, behind its curve.</summary>
    void DrawEditorWave(Node n, SKRect area, float u0, float u1)
    {
        if (!n.Clip.HasPeaks && !n.Clip.Ready) return;
        var fake = new SKRect(u0, area.Top, u1, area.Bottom);
        int wn = BuildWave(n, fake, area.Top + 6, area.Bottom - 6, (u1 - u0) / Math.Max(1e-6, n.Len), area.Left, area.Right);
        if (wn > 0) DrawWave(wn, NodeColor(n).A(0.16f));
    }

    /// <summary>
    /// A Bezier curve over u in 0..1 drawn into area, with u0..u1 the screen x of u = 0 and 1. Click on empty space
    /// adds a point (the first click creates the curve), drag points, drag the selected point's handles (Alt breaks
    /// the tangent), double-click a point to remove it. With fewer than two points the curve is off (list emptied).
    /// </summary>
    void CurveEditor(string id, SKRect area, float u0, float u1, List<ZPt> pts, Func<List<ZPt>> ensure, double min, double max, double def,
        Func<double, string> fmt, SKColor col, double len, double t0, Action<object> background, string[] axis)
    {
        var c = ui.C;
        if (!ReferenceEquals(edPts, pts)) { edIdx = -1; edDrag = 0; }
        edPts = pts; edArea = area; edU0 = u0; edU1 = u1;
        float top = area.Top + 12, bot = area.Bottom - 12;
        float Y(double v) => bot - (float)((v - min) / (max - min)) * (bot - top);
        double V(float y) => Math.Clamp(min + (bot - y) / Math.Max(1, bot - top) * (max - min), min, max);
        float X(double u) => u0 + (float)u * (u1 - u0);
        double U(float x) => Math.Clamp((x - u0) / Math.Max(1, u1 - u0), 0, 1);
        bool has = pts is { Count: > 0 };

        ui.Fill(area, 12, new SKColor(0, 0, 0, 95));
        ui.Stroke(area, 12, new SKColor(255, 255, 255, 16));
        c.Save();
        using (var rr = new SKRoundRect(area, 12)) c.ClipRoundRect(rr, SKClipOperation.Intersect, true);
        background?.Invoke(null);
        // Outside the node / zone: dimmed.
        paint.Style = SKPaintStyle.Fill; paint.Color = new SKColor(0, 0, 0, 90);
        if (u0 > area.Left) c.DrawRect(area.Left, area.Top, u0 - area.Left, area.Height, paint);
        if (u1 < area.Right) c.DrawRect(u1, area.Top, area.Right - u1, area.Height, paint);

        float yd = Y(def);
        using (var dash = SKPathEffect.CreateDash(new[] { 4f, 4f }, 0))
        {
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; paint.PathEffect = dash;
            paint.Color = Th.Text.A(0.25f); c.DrawLine(area.Left, yd, area.Right, yd, paint);
            paint.Color = Th.Text.A(0.07f); c.DrawLine(area.Left, top, area.Right, top, paint); c.DrawLine(area.Left, bot, area.Right, bot, paint);
            paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
        }
        float lx = area.Right - 8;
        ui.Text(axis?[0] ?? fmt(max), lx, top + 1, 9.5f, Th.Text.A(0.4f), false, 1);
        if (Math.Abs(yd - top) > 14 && Math.Abs(yd - bot) > 14) ui.Text(axis?[1] ?? fmt(def), lx, yd - 7, 9.5f, Th.Text.A(0.4f), false, 1);
        ui.Text(axis?[2] ?? fmt(min), lx, bot - 1, 9.5f, Th.Text.A(0.4f), false, 1);

        // Playhead.
        if (len > 0 && P.Cursor >= t0 && P.Cursor <= t0 + len)
        {
            float px = X((P.Cursor - t0) / len);
            ui.Line(px, area.Top, px, area.Bottom, SKColors.White.WithAlpha(150), 1);
        }

        float xa = Math.Max(area.Left, u0), xb = Math.Min(area.Right, u1);
        if (!has)
        {
            using var dash = SKPathEffect.CreateDash(new[] { 6f, 5f }, 0);
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 2; paint.Color = col.A(0.5f); paint.PathEffect = dash;
            if (xb > xa) c.DrawLine(xa, yd, xb, yd, paint);
            paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
            ui.Text("click to draw a curve", (Math.Max(xa, area.Left + 60) + Math.Min(xb, area.Right - 60)) / 2, (top + bot) / 2 + (yd < (top + bot) / 2 ? 16 : -16), 11.5f, Th.Dim, false, 0);
        }
        else if (xb - xa >= 1)
        {
            using var line = new SKPath();
            int cnt = (int)(xb - xa) + 1;
            for (int i = 0; i < cnt; i++)
            {
                float px = xa + i;
                float py = Y(Bez.ValueAt(pts, U(px)));
                if (i == 0) line.MoveTo(px, py); else line.LineTo(px, py);
            }
            using (var fill = new SKPath(line))
            {
                fill.LineTo(xb, yd); fill.LineTo(xa, yd); fill.Close();
                paint.Color = col.A(0.16f); c.DrawPath(fill, paint);
            }
            paint.Style = SKPaintStyle.Stroke; paint.StrokeJoin = SKStrokeJoin.Round;
            using (var mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4)) { paint.MaskFilter = mf; paint.StrokeWidth = 4; paint.Color = col.A(0.55f); c.DrawPath(line, paint); paint.MaskFilter = null; }
            paint.StrokeWidth = 2; paint.Color = Th.Mix(col, SKColors.White, 0.45f); c.DrawPath(line, paint);
            paint.Style = SKPaintStyle.Fill;
        }

        // ----- interaction -----
        var mp = new SKPoint(mx, my);
        int hoverIdx = -1, hoverHandle = 0;
        if (has)
        {
            if (edIdx >= pts.Count) edIdx = -1;
            if (edIdx >= 0)
            {
                var sp = pts[edIdx];
                if (edIdx > 0 && SKPoint.Distance(new SKPoint(X(sp.U + sp.InU), Y(sp.V + sp.InV)), mp) < 8) hoverHandle = -1;
                else if (edIdx < pts.Count - 1 && SKPoint.Distance(new SKPoint(X(sp.U + sp.OutU), Y(sp.V + sp.OutV)), mp) < 8) hoverHandle = 1;
            }
            float bd = 10;
            for (int i = 0; i < pts.Count; i++)
            {
                float d = SKPoint.Distance(new SKPoint(X(pts[i].U), Y(pts[i].V)), mp);
                if (d < bd) { bd = d; hoverIdx = i; }
            }
        }
        bool hotArea = ui.Enabled && area.Contains(mx, my) && mx >= u0 - 10 && mx <= u1 + 10;
        if (hotArea && ui.Pressed)
        {
            ui.Active = id; edPushed = false;
            if (hoverHandle != 0) edDrag = hoverHandle < 0 ? -1 : 2;
            else if (hoverIdx >= 0)
            {
                if (ui.Double)
                {
                    P.Push(); pts.RemoveAt(hoverIdx);
                    if (pts.Count < 2) pts.Clear(); else Bez.Smooth(pts);
                    edIdx = -1; edDrag = 0; Changed(true);
                }
                else { edIdx = hoverIdx; edDrag = 1; }
            }
            else
            {
                P.Push(); edPushed = true;
                var list = ensure();
                double u = U(mx), v = V(my);
                if (list.Count == 0) { list.Add(new ZPt(0, def)); list.Add(new ZPt(1, def)); }
                int i = list.FindIndex(q => q.U > u);
                if (i < 0) i = list.Count;
                // Clicking right on an end point's place moves that end instead of stacking a point on it.
                if (i > 0 && Math.Abs(list[i - 1].U - u) < 0.004) { i--; var e = list[i]; e.V = v; list[i] = e; }
                else list.Insert(i, new ZPt(u, v));
                Bez.Smooth(list);
                edPts = pts = list; has = true;
                edIdx = i; edDrag = 1;
                Changed(true);
            }
        }
        if (ui.Active == id && ui.Down && edDrag != 0 && has && edIdx >= 0 && edIdx < pts.Count)
        {
            var p = pts[edIdx];
            var old = p;
            if (edDrag == 1)
            {
                double lo = edIdx > 0 ? pts[edIdx - 1].U + 0.002 : 0, hi = edIdx < pts.Count - 1 ? pts[edIdx + 1].U - 0.002 : 1;
                // The two end points stay at the ends: they only move up and down.
                p.U = edIdx == 0 ? 0 : edIdx == pts.Count - 1 ? 1 : Math.Clamp(U(mx), lo, Math.Max(lo, hi));
                double v = V(my);
                if (Math.Abs(Y(v) - yd) < 5 && !alt) v = def; // a soft catch on the neutral line
                p.V = v;
            }
            else
            {
                double du = U(mx) - p.U, dv = V(my) - p.V;
                bool inH = edDrag == -1;
                double oLen = inH ? Math.Sqrt(p.OutU * p.OutU + p.OutV * p.OutV) : Math.Sqrt(p.InU * p.InU + p.InV * p.InV);
                if (inH) { p.InU = Math.Min(0, du); p.InV = dv; } else { p.OutU = Math.Max(0, du); p.OutV = dv; }
                p.Auto = false;
                if (!alt)
                {
                    double dl = Math.Max(1e-9, Math.Sqrt(du * du + dv * dv));
                    if (oLen < 1e-6) oLen = dl;
                    if (inH) { p.OutU = -du / dl * oLen; p.OutV = -dv / dl * oLen; } else { p.InU = -du / dl * oLen; p.InV = -dv / dl * oLen; }
                }
            }
            if (p.U != old.U || p.V != old.V || p.InU != old.InU || p.InV != old.InV || p.OutU != old.OutU || p.OutV != old.OutV)
            {
                if (!edPushed) { P.Push(); edPushed = true; }
                pts[edIdx] = p;
                Bez.Smooth(pts);
                Changed(true);
            }
        }
        if (ui.Active == id && ui.Released) edDrag = 0;

        // Points, handles, value label.
        if (has)
        {
            for (int i = 0; i < pts.Count; i++)
            {
                var pt = pts[i];
                var pp = new SKPoint(X(pt.U), Y(pt.V));
                bool selPt = edIdx == i, act = selPt || hoverIdx == i;
                if (selPt)
                {
                    if (i > 0) Handle(pp, new SKPoint(X(pt.U + pt.InU), Y(pt.V + pt.InV)), col);
                    if (i < pts.Count - 1) Handle(pp, new SKPoint(X(pt.U + pt.OutU), Y(pt.V + pt.OutV)), col);
                }
                float rd = act ? 6.5f : 5f;
                paint.Color = col; c.DrawCircle(pp, rd + 1.5f, paint);
                paint.Color = selPt ? col : SKColors.White; c.DrawCircle(pp, rd - 1, paint);
            }
            int li = edDrag == 1 && edIdx >= 0 ? edIdx : hoverIdx;
            if (li >= 0 && li < pts.Count)
            {
                var pt = pts[li];
                string sv = fmt(pt.V) + "  ·  " + Th.Time(t0 + pt.U * len, 2);
                float tw = ui.Measure(sv, 10.5f, true);
                float px = X(pt.U), py = Y(pt.V);
                float lx2 = Math.Clamp(px + 10, area.Left + 4, area.Right - tw - 12);
                float ly = py < (top + bot) / 2 ? py + 16 : py - 16;
                ui.Fill(new SKRect(lx2 - 5, ly - 9, lx2 + tw + 5, ly + 9), 5, new SKColor(8, 9, 12, 225));
                ui.Text(sv, lx2, ly, 10.5f, col, true);
            }
        }
        c.Restore();
        if (hotArea && !ui.Down) Anim.Busy = true;
    }

    void MeterH(SKRect r, float level, float hold)
    {
        ui.Fill(r, 3, Th.Ctl);
        float Norm(float v) => v <= 0.0001f ? 0 : Math.Clamp((20 * MathF.Log10(v) + 54) / 60, 0, 1);
        float t = Norm(level), th = Norm(hold);
        if (t > 0.005f)
        {
            var f = new SKRect(r.Left, r.Top, r.Left + r.Width * t, r.Bottom);
            using var sh = SKShader.CreateLinearGradient(new SKPoint(r.Left, 0), new SKPoint(r.Right, 0), new[] { new SKColor(94, 230, 160), new SKColor(240, 214, 90), new SKColor(255, 84, 96) }, new[] { 0f, 0.82f, 0.98f }, SKShaderTileMode.Clamp);
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            ui.C.DrawRoundRect(f, 3, 3, paint);
            paint.Shader = null;
        }
        if (th > 0.01f) ui.Fill(new SKRect(r.Left + r.Width * th - 1, r.Top, r.Left + r.Width * th + 1, r.Bottom), 0, hold > 1 ? new SKColor(255, 84, 96) : Th.Text.A(0.8f));
    }

    void DrawSettings(float a)
    {
        var c = ui.C;
        float chh = Math.Min(H - 20, 610);
        var card = SKRect.Create((W - 500) / 2, (H - chh) / 2, 500, chh);
        if (ui.Pressed && settings && !card.Contains(mx, my)) { settings = false; ui.Pressed = false; }
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        c.SaveLayer(lp);
        c.Scale(0.92f + 0.08f * a, 0.92f + 0.08f * a, card.MidX, card.MidY);
        ui.Card(card, 22);
        var cfg = Cfg.I;
        float x0 = card.Left + 26, x1 = card.Left + 190, right = card.Right - 26, y = card.Top + 34;
        ui.Text("Settings", x0, y, 20, Th.Text, true);
        y += 44;
        bool dirty = false;

        ui.Text("Export folder", x0, y, 12.5f, Th.Dim);
        ui.Text(ui.Fit(cfg.ExportDir, right - x1 - 90, 12), x1, y, 12, Th.Text);
        if (ui.Button("dir", new SKRect(right - 78, y - 15, right, y + 15), "change"))
            Host?.PickFolder(p => { lock (Sync) { Cfg.I.ExportDir = p; Cfg.I.Save(); } Host?.Frame(); });
        y += 46;

        ui.Text("Format", x0, y, 12.5f, Th.Dim);
        if (Writer.Mp3Available)
        {
            int f = ui.Segments("sfmt", new SKRect(x1, y - 15, x1 + 150, y + 15), new[] { "WAV", "MP3" }, cfg.Format == "MP3" ? 1 : 0);
            if ((f == 1) != (cfg.Format == "MP3")) { cfg.Format = f == 1 ? "MP3" : "WAV"; dirty = true; }
        }
        else ui.Text("WAV (MP3 export needs Windows)", x1, y, 12, Th.Text);
        y += 46;

        ui.Text("WAV bit depth", x0, y, 12.5f, Th.Dim);
        int[] bitsV = { 16, 24, 32 };
        int bi = ui.Segments("sbits", new SKRect(x1, y - 15, x1 + 220, y + 15), new[] { "16", "24", "32 float" }, Math.Max(0, Array.IndexOf(bitsV, cfg.WavBits)));
        if (bitsV[bi] != cfg.WavBits) { cfg.WavBits = bitsV[bi]; dirty = true; }
        y += 46;

        ui.Text("MP3 bitrate", x0, y, 12.5f, Th.Dim);
        int[] kb = { 128, 192, 256, 320 };
        int ki = ui.Segments("skbps", new SKRect(x1, y - 15, x1 + 260, y + 15), new[] { "128", "192", "256", "320" }, Math.Max(0, Array.IndexOf(kb, cfg.Mp3Kbps)));
        if (kb[ki] != cfg.Mp3Kbps) { cfg.Mp3Kbps = kb[ki]; dirty = true; }
        y += 50;

        ui.Text("Normalize the export to 0 dBFS", x0, y, 12.5f, Th.Text);
        bool nm = ui.Switch("snorm", new SKRect(right - 46, y - 13, right, y + 13), cfg.Normalize);
        if (nm != cfg.Normalize) { cfg.Normalize = nm; dirty = true; }
        y += 40;
        ui.Text("Background FFT", x0, y, 12.5f, Th.Text);
        bool fftOn = ui.Switch("sfft", new SKRect(right - 46, y - 13, right, y + 13), cfg.BackgroundFft);
        if (fftOn != cfg.BackgroundFft) { cfg.BackgroundFft = fftOn; dirty = true; }
        y += 40;
        ui.Text("Check for updates on start", x0, y, 12.5f, Th.Text);
        bool cu = ui.Switch("scheck", new SKRect(right - 46, y - 13, right, y + 13), cfg.CheckUpdates);
        if (cu != cfg.CheckUpdates) { cfg.CheckUpdates = cu; dirty = true; }
        y += 40;
        ui.Text("Install updates automatically", x0, y, 12.5f, Th.Text);
        bool ai = ui.Switch("sauto", new SKRect(right - 46, y - 13, right, y + 13), cfg.AutoInstall);
        if (ai != cfg.AutoInstall) { cfg.AutoInstall = ai; dirty = true; }
        y += 46;

        if (downloading)
        {
            Anim.Busy = true;
            ui.Text($"Downloading {update?.Version}  ·  " + DownloadText(), x0, y - 6, 12, Th.Text);
            DrawProgress("updset", new SKRect(x0, y + 10, right, y + 16));
        }
        else ui.Text($"Version {Updater.Current}" + (updateStatus != "" ? "  ·  " + updateStatus : ""), x0, y, 12, Th.Dim);
        if (downloading) { }
        else if (update != null && !updateBusy) { if (ui.Button("supd", new SKRect(right - 150, y - 15, right, y + 15), updateReady ? "restart to update" : "update now", false, true)) InstallUpdate(); }
        else if (ui.Button("schk", new SKRect(right - 110, y - 15, right, y + 15), "check now", false, false, !updateBusy)) CheckUpdate(true);

        if (ui.Button("ssave", new SKRect(x0, card.Bottom - 54, x0 + 130, card.Bottom - 22), "save audio as…  Ctrl+Alt+S", false, false, P.Nodes.Count > 0)) { settings = false; SaveAs(); }
        if (ui.Button("sdone", new SKRect(right - 96, card.Bottom - 54, right, card.Bottom - 22), "done", false, true)) settings = false;
        c.Restore();
        if (dirty) { cfg.Save(); SchedulePre(); }
    }

    /// <summary>Progress bar that eases towards the real value, with a sheen running along it.</summary>
    void DrawProgress(string id, SKRect r)
    {
        float f = ui.Sp(id, 0, 200, 1).To(DownloadFrac, dt);
        ui.Fill(r, r.Height / 2, Th.Ctl);
        if (f <= 0.001f) return;
        var fr = new SKRect(r.Left, r.Top, r.Left + Math.Max(r.Height, r.Width * f), r.Bottom);
        ui.Glow(fr, r.Height / 2, 10, 0, Th.Accent.A(0.5f));
        ui.Fill(fr, r.Height / 2, Th.Accent);
        float sx = fr.Left + (time * 160) % (fr.Width + 80) - 40;
        ui.C.Save();
        using (var rr = new SKRoundRect(fr, r.Height / 2)) ui.C.ClipRoundRect(rr, SKClipOperation.Intersect, true);
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(sx - 40, 0), new SKPoint(sx + 40, 0), new[] { SKColors.Transparent, SKColors.White.WithAlpha(110), SKColors.Transparent }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            ui.C.DrawRect(fr, paint);
            paint.Shader = null;
        }
        ui.C.Restore();
    }

    static readonly (string keys, string what)[] HelpRows =
    {
        ("drop files", "audio becomes nodes · images, GIFs and videos too (Shift: stack as a column)"),
        ("wheel", "zoom, like a node editor · Shift: scroll time · Ctrl / Alt: scroll up and down"),
        ("right / middle drag", "pan"),
        ("F", "frame everything (or the selection)"),
        ("drag a node", "move · Alt: leave a copy"),
        ("drag node edges", "trim · bottom edge: taller node, bigger waveform"),
        ("drag corner dots", "fade in / out"),
        ("right click or double-click a node", "its panel underneath: speed, pitch, gain and curves for gain, pan, low-pass, high-pass"),
        ("in a curve", "click: add a point · drag it · drag the selected point's handles (Alt: break) · double-click: remove"),
        ("Z,  or drag the zone button", "speed zone: the project plays faster / slower there, pitch kept · right click: its curve"),
        ("magnet in the dock", "snapping on / off (Shift flips it while dragging)"),
        ("S", "cut the node under the mouse (or at the playhead)"),
        ("speaker on a node,  Ctrl+M", "mute"),
        ("F2,  double-click a name", "rename a node, a note or a comment"),
        ("M", "note at the playhead · drag its flag · double-click: rename"),
        ("C", "comment frame around the selection · drag its title to move the group"),
        ("drag on empty space", "box select"),
        ("click empty / ruler", "move the playhead"),
        ("E,  Alt-drag empty space", "export zone around the selection / draw one: its tab has play and DRAG (drag out, or click to copy the file)"),
        ("Ctrl+Shift+E", "render every export zone into the export folder · double-click a tab: rename"),
        ("drag the ruler", "select the main range, outside it goes dim · Alt-drag the ruler: scrub"),
        ("R,  double-click the ruler", "range = the selected nodes / zone,  range = everything"),
        ("drag START / END flags", "where playback and export begin and stop"),
        ("[  or  I,   ]  or  O", "set start / end at the playhead"),
        ("Space,  L", "play / stop,  loop"),
        ("Del,  Ctrl+D", "delete, duplicate"),
        ("Ctrl+Z,  Ctrl+Y", "undo, redo"),
        ("DRAG OUT", "drag the result out · click or Ctrl+C: copy as a file"),
        ("Ctrl+S,  Ctrl+Shift+S,  Ctrl+N", "save the project (.chop), save it as, new canvas · the canvas also autosaves and comes back on restart"),
        ("Ctrl+O,  drop a .chop", "add files / open a project (Ctrl+Z: back to the previous canvas)"),
        ("Ctrl+Alt+S,  Ctrl+E", "save the audio as…, show the last export in " + FileManager),
        ("Ctrl+R,  Ctrl+Shift+C", "show the node's file in " + FileManager + ",  copy its path"),
        ("Esc,  F11", "close panels / deselect, full screen"),
    };

    void DrawHelp(float a)
    {
        var c = ui.C;
        float rowH = Math.Min(24, (H - 130) / HelpRows.Length);
        float ch = 76 + HelpRows.Length * rowH + 16;
        float cw = Math.Min(W - 24, 780);
        var card = SKRect.Create((W - cw) / 2, (H - ch) / 2, cw, ch);
        if (ui.Pressed && help) { help = false; ui.Pressed = false; }
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        c.SaveLayer(lp);
        c.Scale(0.92f + 0.08f * a, 0.92f + 0.08f * a, card.MidX, card.MidY);
        ui.Card(card, 22);
        float y = card.Top + 34;
        ui.Text("How it works", card.Left + 26, y, 20, Th.Text, true);
        y += 40;
        foreach (var (keys, what) in HelpRows)
        {
            ui.Text(keys, card.Left + 26, y, 12.5f, Th.Accent, true);
            ui.Text(ui.Fit(what, card.Width - 270, 12.5f), card.Left + 250, y, 12.5f, Th.Text);
            y += rowH;
        }
        c.Restore();
    }
}
