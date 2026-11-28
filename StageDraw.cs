using SkiaSharp;

namespace Chop;

sealed partial class Stage
{
    SKRect barRect, inspRect, updRect;
    readonly SKPaint paint = new() { IsAntialias = true };
    float[] wTop = new float[4096], wBot = new float[4096];
    bool dragStarted; float dragPressX, dragPressY;

    static readonly double[] Steps = { 0.0005, 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600, 7200, 21600 };

    void LayoutPanels()
    {
        float bw = Math.Min(W - 32, 1080), bh = 58;
        barRect = new SKRect((W - bw) / 2, H - 16 - bh, (W + bw) / 2, H - 16);
        float a = inspA.To(P.Nodes.Any(n => n.Selected) ? 1 : 0, dt);
        float iw = Math.Min(W - 32, 860), ih = 50;
        float iy = barRect.Top - 10 - ih + (1 - a) * 26;
        inspRect = new SKRect((W - iw) / 2, iy, (W + iw) / 2, iy + ih);
        updRect = new SKRect(W - 206, RulerH + 12, W - 16, RulerH + 46);
        overUi = barRect.Contains(mx, my) || (a > 0.5f && inspRect.Contains(mx, my)) || (update != null && updRect.Contains(mx, my));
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
        double row = RowSnap * zy >= 12 ? RowSnap : RowSnap * 5;
        double yFirst = Math.Floor(Y2W(RulerH) / row) * row;
        for (double wy = yFirst; ; wy += row)
        {
            float y = MathF.Round(W2Y(wy)) + 0.5f;
            if (y > H) break;
            bool maj = Math.Abs(wy / (RowSnap * 5) - Math.Round(wy / (RowSnap * 5))) < 1e-6;
            paint.Color = maj ? Th.GridMajor : Th.Grid;
            c.DrawLine(0, y, W, y, paint);
        }
        paint.IsAntialias = true; paint.Style = SKPaintStyle.Fill;

        // Everything outside start..end is not part of the result.
        float xa = T2X(P.Start), xb = T2X(P.End);
        paint.Color = new SKColor(0, 0, 0, 80);
        if (xa > 0) c.DrawRect(0, RulerH, Math.Min(xa, W), H - RulerH, paint);
        if (xb < W && P.Nodes.Count > 0) c.DrawRect(Math.Max(xb, 0), RulerH, W - Math.Max(xb, 0), H - RulerH, paint);
    }

    // ---------- nodes ----------

    static SKColor NodeColor(Node n)
    {
        uint h = 2166136261;
        foreach (char ch in n.Clip.Path) h = (h ^ ch) * 16777619;
        return n.Mute ? new SKColor(96, 102, 114) : SKColor.FromHsl(h % 360, 72, 64);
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
        foreach (var n in P.Nodes)
        {
            bool dragging = (mode == Mode.Move && n.Selected) || ((mode == Mode.TrimL || mode == Mode.TrimR) && n == grab);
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
            n.Lift.To(dragging && moved ? 1 : 0, dt);
            n.Sel.To(n.Selected ? 1 : 0, dt);
            n.Hot.To(hover == n || grab == n ? 1 : 0, dt);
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
        float lift = n.Lift.X, sel = n.Sel.X, hot = n.Hot.X, live = n.Live.X;
        float sc = n.Pop.X * (1 + 0.02f * lift);
        var col = NodeColor(n);
        float rad = Math.Min(11, Math.Min(r.Height / 5, r.Width / 2));
        c.Save();
        c.Scale(sc, sc, Math.Clamp(r.MidX, 0, W), r.MidY);

        ui.Glow(r, rad, 18 + 26 * lift, 5 + 10 * lift, new SKColor(0, 0, 0, (byte)(120 + 70 * lift)));
        if (live > 0.01f) ui.Glow(r, rad, 26, 0, col.A(0.45f * live));
        if (sel > 0.01f) { var g = r; g.Inflate(2, 2); ui.Glow(g, rad, 20, 0, Th.Accent.A(0.5f * sel)); }
        ui.Fill(r, rad, Th.Mix(Th.NodeBg, new SKColor(36, 40, 50), hot * 0.6f + sel * 0.4f));

        float hh = Math.Clamp(r.Height * 0.26f, 0, 22);
        c.Save();
        using (var rr = new SKRoundRect(r, rad)) c.ClipRoundRect(rr, SKClipOperation.Intersect, true);
        // Header tinted with the file's own colour.
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(0, r.Top), new SKPoint(0, r.Top + hh), new[] { col.A(0.42f + 0.12f * hot), col.A(0.16f) }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            c.DrawRect(r.Left, r.Top, r.Width, hh, paint);
            paint.Shader = null;
        }

        var clip = n.Clip;
        float top = r.Top + hh + 3, bot = r.Bottom - 5;
        if (r.Width >= 5 && bot - top > 6)
        {
            if (clip.Ready)
            {
                using var path = WavePath(n, r, top, bot);
                if (path != null)
                {
                    paint.Color = col.A(n.Mute ? 0.5f : 0.92f);
                    c.DrawPath(path, paint);
                    if (live > 0.01f)
                    {
                        // The part already played lights up.
                        c.Save();
                        c.ClipRect(new SKRect(r.Left, top - 2, T2X(P.Cursor), bot + 2));
                        paint.Color = Th.Mix(col, SKColors.White, 0.65f).A(live);
                        c.DrawPath(path, paint);
                        c.Restore();
                    }
                }
            }
            if (clip.Loading)
            {
                // Not decoded yet: dimmed, with a light band sweeping across.
                float xd = clip.Ready && clip.Rate > 0 ? r.Left + (float)((clip.Decoded / (double)clip.Rate - n.SrcStart) / n.Rate * pps) : r.Left;
                xd = Math.Clamp(xd, r.Left, r.Right);
                paint.Color = new SKColor(0, 0, 0, 70);
                c.DrawRect(xd, top - 3, r.Right - xd, bot - top + 8, paint);
                float sw = 220, sx = Math.Max(xd, 0) + (time * 520) % (Math.Min(r.Right, W) - Math.Max(xd, 0) + sw) - sw;
                using var sh = SKShader.CreateLinearGradient(new SKPoint(sx, 0), new SKPoint(sx + sw, 0), new[] { SKColors.Transparent, col.A(0.22f), SKColors.Transparent }, SKShaderTileMode.Clamp);
                paint.Shader = sh;
                c.DrawRect(xd, r.Top, r.Right - xd, r.Height, paint);
                paint.Shader = null;
                Anim.Busy = true;
            }
            else if (!clip.Ready) ui.Text("can't decode", r.MidX, (top + bot) / 2, 11, Th.Dim, false, 0);

            // Fades: the attenuated corner is shaded, with the gain line on top.
            float fi = (float)(n.FadeIn * pps), fo = (float)(n.FadeOut * pps);
            paint.Color = new SKColor(0, 0, 0, 105);
            if (fi > 2) { using var p = new SKPath(); p.MoveTo(r.Left, r.Top); p.LineTo(r.Left + fi, r.Top); p.LineTo(r.Left, r.Bottom); p.Close(); c.DrawPath(p, paint); ui.Line(r.Left, r.Bottom, r.Left + fi, r.Top, Th.Text.A(0.7f)); }
            if (fo > 2) { using var p = new SKPath(); p.MoveTo(r.Right, r.Top); p.LineTo(r.Right - fo, r.Top); p.LineTo(r.Right, r.Bottom); p.Close(); c.DrawPath(p, paint); ui.Line(r.Right - fo, r.Top, r.Right, r.Bottom, Th.Text.A(0.7f)); }
        }
        c.Restore();

        ui.Stroke(r, rad, Th.Mix(Th.Mix(Th.Line, col.A(0.9f), 0.25f + 0.3f * hot), Th.Accent, sel), 1 + 0.6f * sel);

        if (r.Width > 54 && hh >= 14)
        {
            c.Save();
            c.ClipRect(r);
            float tx = Math.Clamp(r.Left + 10, 10, Math.Max(10, r.Right - 70));
            string badge = "";
            if (Math.Abs(n.Rate - 1) > 1e-4) badge += $"  {n.Rate:0.00}×" + (n.KeepPitch ? " ♪" : "");
            if (n.Semis != 0) badge += $"  {n.Semis:+0;-0} st";
            if (n.GainDb != 0) badge += $"  {n.GainDb:+0.0;-0.0} dB";
            if (n.Mute) badge += "  muted";
            string dur = Th.Time(n.Len, n.Len < 10 ? 2 : 1);
            float dw = ui.Measure(dur, 10.5f) + 12, room = Math.Min(r.Right, W) - tx - dw - 6;
            string name = ui.Fit(clip.Name, Math.Max(0, room - ui.Measure(badge, 10.5f)), 11.5f, true);
            float nw = ui.Text(name, tx, r.Top + hh / 2, 11.5f, Th.Text.A(0.75f + 0.25f * Math.Max(sel, hot)), true);
            if (room > nw + 20) ui.Text(badge, tx + nw, r.Top + hh / 2, 10.5f, col);
            if (r.Width > 120) ui.Text(dur, Math.Min(r.Right, W) - 8, r.Top + hh / 2, 10.5f, Th.Dim, false, 1);
            c.Restore();
        }

        // Handles appear on hover: fade knobs in the top corners, trim grips on the edges.
        float ha = Math.Max(hot, sel * 0.7f);
        if (ha > 0.02f && r.Width > 44)
        {
            paint.Style = SKPaintStyle.Fill; paint.Color = Th.Text.A(ha);
            c.DrawCircle(r.Left + (float)(n.FadeIn * pps), r.Top + 6, 3.5f, paint);
            c.DrawCircle(r.Right - (float)(n.FadeOut * pps), r.Top + 6, 3.5f, paint);
            float gh = Math.Min(26, r.Height * 0.34f);
            ui.Fill(new SKRect(r.Left + 3, r.MidY - gh / 2, r.Left + 5.5f, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
            ui.Fill(new SKRect(r.Right - 5.5f, r.MidY - gh / 2, r.Right - 3, r.MidY + gh / 2), 1.2f, Th.Text.A(0.55f * hot));
        }
        c.Restore();
    }

    /// <summary>Filled min/max envelope, one column per pixel, mapped back into the source through the node's rate.</summary>
    SKPath WavePath(Node n, SKRect r, float top, float bot)
    {
        float xa = Math.Max(r.Left, -4), xb = Math.Min(r.Right, W + 4);
        int count = (int)(xb - xa) + 1;
        if (count < 2) return null;
        if (wTop.Length < count) { wTop = new float[count + 512]; wBot = new float[count + 512]; }
        var clip = n.Clip;
        double k = n.Rate * clip.Rate, span = k / pps;
        float mid = (top + bot) / 2, amp = (bot - top) / 2 * 0.97f, gain = Math.Min(4f, Db.Gain(n.GainDb));
        float pmn = 0, pmx = 0;
        for (int i = 0; i < count; i++)
        {
            double f0 = n.SrcStart * clip.Rate + (xa + i - r.Left) / pps * k;
            clip.MinMax(f0, f0 + span, out float mn, out float mx);
            float lo = mn, hi = mx;
            // Join neighbouring columns so the outline never breaks when zoomed in.
            if (i > 0) { if (lo > pmx) lo = pmx; if (hi < pmn) hi = pmn; }
            pmn = mn; pmx = mx;
            wTop[i] = mid - Math.Clamp(hi * gain, -1, 1) * amp - 0.6f;
            wBot[i] = mid - Math.Clamp(lo * gain, -1, 1) * amp + 0.6f;
        }
        var path = new SKPath();
        path.MoveTo(xa, wTop[0]);
        for (int i = 1; i < count; i++) path.LineTo(xa + i, wTop[i]);
        for (int i = count - 1; i >= 0; i--) path.LineTo(xa + i, wBot[i]);
        path.Close();
        return path;
    }

    // ---------- overlays ----------

    void DrawOverlays()
    {
        var c = ui.C;
        if (mode == Mode.Marquee && moved)
        {
            var r = SKRect.Create(Math.Min(mx, T2X(mqT)), Math.Min(my, W2Y(mqY)), Math.Abs(mx - T2X(mqT)), Math.Abs(my - W2Y(mqY)));
            ui.Fill(r, 4, Th.Accent.A(0.10f));
            ui.Stroke(r, 4, Th.Accent.A(0.8f));
        }
        float sa = snapA.To(!double.IsNaN(snapLine) && mode != Mode.None ? 1 : 0, dt);
        if (!double.IsNaN(snapLine)) snapShown = snapLine;
        if (sa > 0.01f) ui.Line(T2X(snapShown), RulerH, T2X(snapShown), H, Th.Accent.A(0.7f * sa), 1);

        // Files in the air: preview cards with real lengths, straight from the headers.
        float da = dragA.To(dragFiles != null ? 1 : 0, dt);
        if (da > 0.01f && dragMeta.Count > 0)
        {
            double t = P.Nodes.Count == 0 ? 0 : Math.Max(0, X2T(dragX));
            float wy = P.Nodes.Count == 0 ? 0 : (float)(Math.Round((Y2W(dragY) - Node.H / 2) / RowSnap) * RowSnap);
            foreach (var (name, sec) in dragMeta)
            {
                float x = T2X(t), y = W2Y(wy), w = sec > 0 ? (float)(sec * pps) : 160;
                var r = new SKRect(x, y, x + Math.Max(8, w), y + Node.H * (float)zy);
                ui.Fill(r, 10, Th.Accent.A(0.10f * da));
                using (var dash = SKPathEffect.CreateDash(new[] { 7f, 5f }, time * 30))
                {
                    paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1.4f; paint.Color = Th.Accent.A(0.9f * da); paint.PathEffect = dash;
                    c.DrawRoundRect(r, 10, 10, paint);
                    paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
                }
                c.Save(); c.ClipRect(r);
                ui.Text(ui.Fit(name, Math.Max(40, r.Width - 20), 12, true), Math.Max(r.Left, 0) + 10, r.Top + 14, 12, Th.Text.A(da), true);
                ui.Text(sec > 0 ? Th.Time(sec, 2) : "reading…", Math.Max(r.Left, 0) + 10, r.Top + 32, 11, Th.Accent.A(da));
                c.Restore();
                if (shift) wy += Node.H + 12; else t += sec;
            }
            Anim.Busy = true;
        }

        float ea = emptyA.To(P.Nodes.Count == 0 && dragFiles == null && pending.Count == 0 ? 1 : 0, dt);
        if (ea > 0.01f)
        {
            float cy = (RulerH + barRect.Top) / 2, breathe = 0.85f + 0.15f * MathF.Sin(time * 1.6f);
            ui.Text("Drop audio anywhere", W / 2, cy - 12, 26, Th.Text.A(ea * breathe), true, 0);
            ui.Text("X is time · stack files in a column to play them together · right-drag to pan, wheel to zoom · F1 for all shortcuts", W / 2, cy + 22, 12.5f, Th.Dim.A(ea), false, 0);
            if (ea > 0.5f) Anim.Busy = true;
        }
    }
    double snapShown;

    // ---------- ruler, markers, playhead ----------

    void DrawRuler()
    {
        var c = ui.C;
        float xa = T2X(P.Start), xb = T2X(P.End), xc = T2X(P.Cursor);
        bool has = P.Nodes.Count > 0;

        // Marker lines run through the whole canvas.
        if (has)
        {
            ui.Line(xa, RulerH, xa, H, Th.StartCol.A(0.55f), 1);
            ui.Line(xb, RulerH, xb, H, Th.EndCol.A(0.55f), 1);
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
            if (maj && t >= -1e-9) ui.Text(Th.Time(Math.Abs(t) < 1e-9 ? 0 : t, dec), x + 5, 12, 10.5f, Th.Dim);
        }

        if (has)
        {
            // The stretch that will play and be exported.
            using (var sh = SKShader.CreateLinearGradient(new SKPoint(xa, 0), new SKPoint(Math.Max(xa + 1, xb), 0), new[] { Th.StartCol.A(0.75f), Th.EndCol.A(0.75f) }, SKShaderTileMode.Clamp))
            {
                paint.Shader = sh;
                c.DrawRect(xa, RulerH - 3, xb - xa, 3, paint);
                paint.Shader = null;
            }
            Flag(xa, "START", Th.StartCol, false, mode == Mode.MarkA);
            Flag(xb, double.IsNaN(P.EndMark) ? "END · auto" : "END", Th.EndCol, true, mode == Mode.MarkB);
        }

        // Playhead cap.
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
        var r = left ? new SKRect(x - w, 2, x, 17) : new SKRect(x, 2, x + w, 17);
        bool hot = Math.Abs(mx - x) <= 9 && my <= RulerH && mode == Mode.None;
        float h = ui.Sp("flag" + label[0], 0, 500, 0.8f).To(hot || active ? 1 : 0, dt);
        if (h > 0.01f) ui.Glow(r, 4, 12, 0, col.A(0.6f * h));
        ui.Fill(r, 4, col);
        ui.Text(label, r.MidX, r.MidY, 9.5f, new SKColor(12, 14, 18), true, 0);
        ui.Line(x, 2, x, RulerH, col, 1.5f + h);
    }

    // ---------- panels ----------

    static string DbText(double v) => v <= -60 ? "-inf" : v.ToString("+0.0;-0.0;0.0") + " dB";

    void DrawPanels()
    {
        var c = ui.C;
        bool modal = settings || help;
        ui.Enabled = !modal && mode == Mode.None;

        DrawInspector();
        DrawBar();

        if (update != null)
        {
            string label = updateBusy ? updateStatus : updateReady ? "Restart to update" : "Update to " + update.Version;
            if (ui.Button("upd", updRect, label, false, true)) InstallUpdate();
        }

        // Toasts
        float ty = RulerH + 16;
        for (int i = 0; i < toasts.Count; i++)
        {
            var (text, age) = toasts[i];
            age += dt; toasts[i] = (text, age);
            const float life = 3.4f;
            float a = Math.Min(1, age / 0.18f) * Math.Clamp((life - age) / 0.35f, 0, 1);
            float ease = 1 - MathF.Pow(1 - Math.Min(1, age / 0.3f), 3);
            float w = ui.Measure(text, 12.5f) + 30;
            var r = new SKRect((W - w) / 2, ty - 14 * (1 - ease), (W + w) / 2, ty - 14 * (1 - ease) + 32);
            ui.Glow(r, 16, 24, 6, new SKColor(0, 0, 0, (byte)(120 * a)));
            ui.Fill(r, 16, new SKColor(36, 40, 50).A(a));
            ui.Stroke(r, 16, new SKColor(255, 255, 255, (byte)(26 * a)));
            ui.Text(text, W / 2, r.MidY, 12.5f, Th.Text.A(a), false, 0);
            ty += 38 * ease;
        }
        toasts.RemoveAll(t => t.age > 3.4f);

        ui.Enabled = true;
        float sa = settingsA.To(settings ? 1 : 0, dt), ha = helpA.To(help ? 1 : 0, dt);
        float scrim = Math.Max(sa, ha);
        if (scrim > 0.01f) { paint.Color = new SKColor(0, 0, 0, (byte)(130 * Math.Min(1, scrim))); paint.Style = SKPaintStyle.Fill; c.DrawRect(0, 0, W, H, paint); }
        if (sa > 0.01f) DrawSettings(sa);
        if (ha > 0.01f) DrawHelp(ha);
    }

    void DrawBar()
    {
        var c = ui.C;
        var b = barRect;
        ui.Card(b, 20);
        float pad = 9, gap = 8, h = b.Height - pad * 2, x = b.Left + pad, y = b.Top + pad;
        SKRect Next(float w) { var r = new SKRect(x, y, x + w, y + h); x += w + gap; return r; }

        // Play / stop
        var pr = Next(54);
        bool playing = Player.Playing;
        if (ui.Button("play", pr, "", playing)) TogglePlay();
        float pa = ui.Sp("playicon", 0, 600, 0.7f).To(playing ? 1 : 0, dt);
        paint.Style = SKPaintStyle.Fill; paint.Color = Th.Mix(Th.Text, new SKColor(20, 10, 14), pa);
        using (var p = new SKPath())
        {
            // The triangle morphs into a square.
            float s = 7.5f, cx = pr.MidX + 1.5f * (1 - pa), cy = pr.MidY;
            p.MoveTo(cx - s, cy - s); p.LineTo(cx + s, cy - s * pa); p.LineTo(cx + s, cy + s * pa); p.LineTo(cx - s, cy + s); p.Close();
            c.DrawPath(p, paint);
        }
        if (ui.Button("loop", Next(52), "loop", loop)) { loop = !loop; Cfg.I.Loop = loop; Cfg.I.Save(); ApplyRange(); }

        // Time readout
        var tr = Next(148);
        ui.Text(Th.Time(P.Cursor), tr.Left + 6, tr.MidY - 8, 16, Th.Text, true);
        ui.Text($"{Th.Time(P.Start, 1)} → {Th.Time(P.End, 1)}", tr.Left + 6, tr.MidY + 11, 10.5f, Th.Dim);

        // Peak meters
        var mr = Next(14);
        Meter(new SKRect(mr.Left, mr.Top, mr.Left + 5.5f, mr.Bottom), meterL.X, peakHoldL);
        Meter(new SKRect(mr.Left + 8.5f, mr.Top, mr.Left + 14, mr.Bottom), meterR.X, peakHoldR);

        double m = P.MasterDb;
        if (ui.Slider("master", Next(152), "master", ref m, -60, 12, 0, 0.5, DbText, 1)) { P.Push("master"); P.MasterDb = m; Changed(false); }
        double mon = Cfg.I.MonitorDb;
        if (ui.Slider("monitor", Next(152), "app", ref mon, -60, 12, 0, 0.5, DbText, 1)) { Cfg.I.MonitorDb = mon; Player.SetMonitor(Db.Gain(mon)); Cfg.I.Save(); }

        if (ui.Button("norm", Next(52), "norm", Cfg.I.Normalize)) { Cfg.I.Normalize = !Cfg.I.Normalize; Cfg.I.Save(); SchedulePre(); }
        if (ui.Button("fmt", Next(52), Ext == ".mp3" ? "MP3" : "WAV", false, false, Writer.Mp3Available)) { Cfg.I.Format = Cfg.I.Format == "MP3" ? "WAV" : "MP3"; Cfg.I.Save(); SchedulePre(); }

        float right = b.Right - pad;
        var help_ = new SKRect(right - 34, y, right, y + h); right -= 34 + gap;
        var set = new SKRect(right - 76, y, right, y + h); right -= 76 + gap;
        if (ui.Button("help", help_, "?")) help = true;
        if (ui.Button("set", set, "settings")) settings = true;

        // Drag the rendered result out; a plain click copies it as a file.
        var dr = new SKRect(x, y, Math.Max(x + 120, right), y + h);
        bool can = P.Nodes.Count > 0 && P.End - P.Start > 0.005;
        if (ui.Hot(dr) && ui.Pressed) { dragPressX = mx; dragPressY = my; dragStarted = false; }
        bool click = ui.Button("drag", dr, can ? $"DRAG OUT   {Th.Time(P.End - P.Start, 2)}" : "DRAG OUT", false, can, can, 12.5f);
        if (ui.Active == "drag" && ui.Down && !dragStarted && (Math.Abs(mx - dragPressX) > 5 || Math.Abs(my - dragPressY) > 5)) { dragStarted = true; DragOut(); }
        if (click && !dragStarted) CopyOut();
    }

    void Meter(SKRect r, float level, float hold)
    {
        ui.Fill(r, 2.5f, Th.Ctl);
        float Norm(float v) => v <= 0.0001f ? 0 : Math.Clamp((20 * MathF.Log10(v) + 54) / 60, 0, 1);
        float t = Norm(level), th = Norm(hold);
        if (t > 0.005f)
        {
            var f = new SKRect(r.Left, r.Bottom - r.Height * t, r.Right, r.Bottom);
            using var sh = SKShader.CreateLinearGradient(new SKPoint(0, r.Bottom), new SKPoint(0, r.Top), new[] { new SKColor(94, 230, 160), new SKColor(240, 214, 90), new SKColor(255, 84, 96) }, new[] { 0f, 0.82f, 0.98f }, SKShaderTileMode.Clamp);
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            ui.C.DrawRoundRect(f, 2.5f, 2.5f, paint);
            paint.Shader = null;
        }
        if (th > 0.01f) ui.Fill(new SKRect(r.Left, r.Bottom - r.Height * th - 1, r.Right, r.Bottom - r.Height * th + 1), 0, hold > 1 ? new SKColor(255, 84, 96) : Th.Text.A(0.8f));
    }

    void DrawInspector()
    {
        float a = inspA.X;
        if (a < 0.02f) return;
        var c = ui.C;
        var sel = Selected;
        var first = sel.FirstOrDefault() ?? lastInspected;
        if (first == null) return;
        lastInspected = first;
        bool was = ui.Enabled;
        ui.Enabled = was && a > 0.6f && sel.Count > 0;
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        c.SaveLayer(lp);
        var b = inspRect;
        c.Scale(0.96f + 0.04f * a, 0.96f + 0.04f * a, b.MidX, b.Bottom);
        ui.Card(b, 18);
        float pad = 8, gap = 8, h = b.Height - pad * 2, x = b.Left + pad, y = b.Top + pad;
        SKRect Next(float w) { var r = new SKRect(x, y, x + w, y + h); x += w + gap; return r; }

        var lr = Next(150);
        string label = sel.Count > 1 ? sel.Count + " nodes" : first.Clip.Name;
        ui.Text(ui.Fit(label, lr.Width - 8, 12.5f, true), lr.Left + 6, lr.MidY, 12.5f, Th.Text, true);

        double v = first.Rate;
        if (ui.Slider("speed", Next(170), "speed", ref v, 0.5, 2, 1, 0.01, s => s.ToString("0.00") + "×", 0.02)) ApplyNodes("rate", n => n.SetRate(v), true);
        if (ui.Button("keep", Next(92), "keep pitch", first.KeepPitch)) { bool k = !first.KeepPitch; ApplyNodes(null, n => n.KeepPitch = k, true); }
        double st = first.Semis;
        if (ui.Slider("pitch", Next(138), "pitch", ref st, -12, 12, 0, 1, s => s.ToString("+0;-0;0") + " st")) ApplyNodes("pitch", n => n.Semis = (int)st, true);
        double g = first.GainDb;
        if (ui.Slider("gain", Next(150), "gain", ref g, -60, 12, 0, 0.5, DbText, 1)) ApplyNodes("gain", n => n.GainDb = g, false);
        if (ui.Button("mute", Next(56), "mute", first.Mute)) { bool mu = !first.Mute; ApplyNodes(null, n => n.Mute = mu, false); }
        if (ui.Button("del", new SKRect(x, y, Math.Max(x + 44, b.Right - pad), y + h), "delete")) DeleteSelected();
        c.Restore();
        ui.Enabled = was;
    }
    Node lastInspected;

    void DrawSettings(float a)
    {
        var c = ui.C;
        var card = SKRect.Create((W - 500) / 2, (H - 470) / 2, 500, 470);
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

        ui.Text("Check for updates on start", x0, y, 12.5f, Th.Text);
        bool cu = ui.Switch("scheck", new SKRect(right - 46, y - 13, right, y + 13), cfg.CheckUpdates);
        if (cu != cfg.CheckUpdates) { cfg.CheckUpdates = cu; dirty = true; }
        y += 40;
        ui.Text("Install updates automatically", x0, y, 12.5f, Th.Text);
        bool ai = ui.Switch("sauto", new SKRect(right - 46, y - 13, right, y + 13), cfg.AutoInstall);
        if (ai != cfg.AutoInstall) { cfg.AutoInstall = ai; dirty = true; }
        y += 46;

        ui.Text($"Version {Updater.Current}" + (updateStatus != "" ? "  ·  " + updateStatus : ""), x0, y, 12, Th.Dim);
        if (update != null && !updateBusy) { if (ui.Button("supd", new SKRect(right - 150, y - 15, right, y + 15), updateReady ? "restart to update" : "update now", false, true)) InstallUpdate(); }
        else if (ui.Button("schk", new SKRect(right - 110, y - 15, right, y + 15), "check now", false, false, !updateBusy)) CheckUpdate(true);

        if (ui.Button("sdone", new SKRect(right - 96, card.Bottom - 54, right, card.Bottom - 22), "done", false, true)) settings = false;
        c.Restore();
        if (dirty) { cfg.Save(); SchedulePre(); }
    }

    static readonly (string keys, string what)[] HelpRows =
    {
        ("drop files", "add nodes (hold Shift: stack as a column)"),
        ("right / middle drag", "pan the canvas"),
        ("wheel", "zoom time · Ctrl: node height · Shift / Alt: scroll"),
        ("F", "frame everything (or the selection)"),
        ("drag a node", "move · Alt: leave a copy · Shift: no snapping"),
        ("drag node edges", "trim"),
        ("drag corner dots", "fade in / out"),
        ("drag on empty space", "box select"),
        ("click empty / ruler", "move the playhead"),
        ("drag START / END flags", "where playback and export begin and stop"),
        ("[  or  I,   ]  or  O", "set start / end at the playhead"),
        ("double-click a flag", "reset it · double-click a node: markers around it"),
        ("Space,  L", "play / stop,  loop"),
        ("S", "split at the playhead"),
        ("Del,  Ctrl+D,  M", "delete, duplicate, mute"),
        ("Ctrl+Z,  Ctrl+Y", "undo, redo"),
        ("DRAG OUT", "drag the result out · click or Ctrl+C: copy as a file"),
        ("Ctrl+S,  Ctrl+E,  Ctrl+O", "save as, open export folder, open files"),
    };

    void DrawHelp(float a)
    {
        var c = ui.C;
        float ch = 70 + HelpRows.Length * 24 + 20;
        var card = SKRect.Create((W - 640) / 2, (H - ch) / 2, 640, ch);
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
            ui.Text(what, card.Left + 230, y, 12.5f, Th.Text);
            y += 24;
        }
        c.Restore();
    }
}
