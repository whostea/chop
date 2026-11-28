using SkiaSharp;

namespace Chop;

sealed partial class Stage
{
    SKRect updRect;
    readonly SKPaint paint = new() { IsAntialias = true };
    float[] wTop = new float[4096], wBot = new float[4096];
    bool dragStarted; float dragPressX, dragPressY;

    static readonly double[] Steps = { 0.0005, 0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600, 7200, 21600 };
    static readonly SKColor Ink = new(12, 14, 18), MuteCol = new(255, 176, 84);

    void LayoutPanels()
    {
        inspA.To(P.Nodes.Any(n => n.Selected) || selMark != null || selComment != null ? 1 : 0, dt);
        updRect = new SKRect(W - 206, RulerH + 12, W - 16, RulerH + 46);
        overUi = mx < SB || (update != null && updRect.Contains(mx, my));
    }

    // ---------- background ----------

    void DrawGrid()
    {
        var c = ui.C;
        double major = Steps[^1];
        foreach (double s in Steps) if (s * pps >= 110) { major = s; break; }
        double minor = major / 5 * pps >= 14 ? major / 5 : major / 2 * pps >= 14 ? major / 2 : major;
        float x0 = T2X(0);
        if (x0 > SB) { paint.Style = SKPaintStyle.Fill; paint.Color = new SKColor(0, 0, 0, 70); c.DrawRect(SB, RulerH, x0 - SB, H - RulerH, paint); }

        paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; paint.IsAntialias = false;
        double tFirst = Math.Floor(X2T(SB) / minor) * minor;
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
            c.DrawLine(SB, y, W, y, paint);
        }
        paint.IsAntialias = true; paint.Style = SKPaintStyle.Fill;

        // Everything outside start..end is not part of the result.
        float xa = T2X(P.Start), xb = T2X(P.End);
        paint.Color = new SKColor(0, 0, 0, 80);
        if (xa > SB) c.DrawRect(SB, RulerH, Math.Min(xa, W) - SB, H - RulerH, paint);
        if (xb < W && P.Nodes.Count > 0) c.DrawRect(Math.Max(xb, SB), RulerH, W - Math.Max(xb, SB), H - RulerH, paint);
    }

    void DrawFft(GRContext gr)
    {
        if (!fft.Active) return;
        var c = ui.C;
        c.Save();
        c.ClipRect(new SKRect(SB, RulerH, W, H));
        fft.Draw(c, SB, RulerH, W, H, gr);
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
        c.ClipRect(new SKRect(SB, RulerH, W, H));
        foreach (var cm in P.Comments)
        {
            var r = CommentRect(cm);
            float pop = cm.Pop.To(1, dt);
            if (r.Right < SB - 20 || r.Left > W + 20 || r.Bottom < RulerH - 20 || r.Top > H + 20) continue;
            var col = Th.Hues[cm.Hue % Th.Hues.Length];
            bool sel = selComment == cm, hot = hoverC == cm || grabC == cm;
            float sa = ui.Sp("cs" + cm.GetHashCode(), 0, 500, 1).To(sel ? 1 : hot ? 0.5f : 0, dt);
            float th = CommentTitleH, rad = 9;
            c.Save();
            c.Scale(pop, pop, Math.Clamp(r.MidX, SB, W), r.Top);
            ui.Fill(r, rad, col.A(0.07f + 0.03f * sa));
            c.Save();
            using (var rr = new SKRoundRect(r, rad)) c.ClipRoundRect(rr, SKClipOperation.Intersect, true);
            ui.Fill(new SKRect(r.Left, r.Top, r.Right, r.Top + th), 0, col.A(0.26f + 0.14f * sa));
            float ts = Math.Min(12.5f, th * 0.56f), tx = Math.Max(r.Left, SB) + 10;
            if (edit == cm) DrawEdit(tx, r.Top + th / 2, ts, true, Th.Text);
            else ui.Text(ui.Fit(cm.Text, Math.Max(20, r.Right - tx - 10), ts, true), tx, r.Top + th / 2, ts, Th.Text.A(0.92f), true);
            c.Restore();
            ui.Stroke(r, rad, col.A(0.45f + 0.5f * sa), 1 + 0.6f * sa);
            // Resize grip in the bottom-right corner.
            float ga = 0.35f + 0.6f * sa;
            ui.Line(r.Right - 12, r.Bottom - 4, r.Right - 4, r.Bottom - 12, col.A(ga), 1.4f);
            ui.Line(r.Right - 8, r.Bottom - 4, r.Right - 4, r.Bottom - 8, col.A(ga), 1.4f);
            c.Restore();
        }
        c.Restore();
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
        c.ClipRect(new SKRect(SB, RulerH, W, H));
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
            bool carried = (mode == Mode.Move && n.Selected) || (mode == Mode.CommentMove && origs.Any(o => o.n == n));
            bool dragging = carried || ((mode is Mode.TrimL or Mode.TrimR or Mode.Curve) && n == grab);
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
            // Only a node that is being carried lifts; trimming must leave its edges exactly where they are.
            n.Lift.To(carried && moved ? 1 : 0, dt);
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
        if (r.Right < SB - 60 || r.Left > W + 60 || r.Bottom < RulerH - 60 || r.Top > H + 60) return;
        float lift = n.Lift.X, sel = n.Sel.X, hot = n.Hot.X, live = n.Live.X;
        var col = NodeColor(n);
        float rad = Math.Min(11, Math.Min(r.Height / 5, r.Width / 2));
        c.Save();
        // Appearing nodes pop in; a carried node rises by a couple of pixels. Neither moves the edges while trimming.
        float pop = n.Pop.X;
        if (pop != 1) c.Scale(pop, pop, Math.Clamp(r.MidX, SB, W), r.MidY);
        if (lift > 0.001f) c.Translate(0, -3 * lift);

        ui.Glow(r, rad, 18 + 30 * lift, 5 + 14 * lift, new SKColor(0, 0, 0, (byte)(120 + 80 * lift)));
        if (live > 0.01f) ui.Glow(r, rad, 26, 0, col.A(0.45f * live));
        if (sel > 0.01f) { var g = r; g.Inflate(2, 2); ui.Glow(g, rad, 20, 0, Th.Accent.A(0.5f * sel)); }
        ui.Fill(r, rad, Th.Mix(Th.NodeBg, new SKColor(36, 40, 50), hot * 0.6f + sel * 0.4f));

        float hh = HeaderH(r);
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
                float xd = clip.Ready && clip.Rate > 0 ? r.Left + (float)(n.TimeAtSrc(clip.Decoded / (double)clip.Rate) * pps) : r.Left;
                xd = Math.Clamp(xd, r.Left, r.Right);
                paint.Color = new SKColor(0, 0, 0, 70);
                c.DrawRect(xd, top - 3, r.Right - xd, bot - top + 8, paint);
                float sw = 220, sx = Math.Max(xd, SB) + (time * 520) % (Math.Min(r.Right, W) - Math.Max(xd, SB) + sw) - sw;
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

            if (n.HasCurve || (curveMode && (hot > 0.3f || sel > 0.3f))) DrawCurve(n, r, Math.Max(hot, sel));
        }
        c.Restore();

        ui.Stroke(r, rad, Th.Mix(Th.Mix(Th.Line, col.A(0.9f), 0.25f + 0.3f * hot), Th.Accent, sel), 1 + 0.6f * sel);

        var mr = MuteRect(r);
        if (r.Width > 54 && hh >= 14)
        {
            c.Save();
            c.ClipRect(r);
            float tx = Math.Clamp(r.Left + 10, SB + 10, Math.Max(SB + 10, r.Right - 70));
            float right = mr.IsEmpty ? Math.Min(r.Right, W) - 8 : mr.Left - 7;
            string badge = "";
            if (n.HasCurve) { var (lo, hi) = n.RateRange(); badge += $"  {lo:0.00}–{hi:0.00}×" + (n.KeepPitch ? " ♪" : ""); }
            else if (Math.Abs(n.Rate - 1) > 1e-4) badge += $"  {n.Rate:0.00}×" + (n.KeepPitch ? " ♪" : "");
            if (n.Semis != 0) badge += $"  {n.Semis:+0;-0} st";
            if (n.GainDb != 0) badge += $"  {n.GainDb:+0.0;-0.0} dB";
            string dur = Th.Time(n.Len, n.Len < 10 ? 2 : 1);
            float dw = ui.Measure(dur, 10.5f) + 12, room = right - tx - dw + 2;
            if (edit == n)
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

        // Mute chip on the node itself: always lit when muted, otherwise it shows up on hover.
        if (!mr.IsEmpty && edit != n)
        {
            float ma = Math.Max(n.Mute ? 1 : 0, Math.Max(hot, sel * 0.6f));
            if (ma > 0.02f)
            {
                bool over = hover == n && hoverMute;
                ui.Fill(mr, 4, n.Mute ? MuteCol.A(ma) : Th.Mix(Th.Ctl, Th.CtlHot, over ? 1 : 0).A(0.9f * ma));
                ui.Text("M", mr.MidX, mr.MidY, 10, n.Mute ? Ink : Th.Text.A((over ? 1 : 0.7f) * ma), true, 0);
            }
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

    /// <summary>The speed curve over the waveform: 1x runs through the middle, up is faster.</summary>
    void DrawCurve(Node n, SKRect r, float focus)
    {
        var c = ui.C;
        float y1 = CurveY(r, 1);
        if (curveMode)
        {
            using var dash = SKPathEffect.CreateDash(new[] { 4f, 4f }, 0);
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = 1; paint.Color = Th.Text.A(0.28f); paint.PathEffect = dash;
            c.DrawLine(r.Left, y1, r.Right, y1, paint);
            paint.PathEffect = null; paint.Style = SKPaintStyle.Fill;
            float lx = Math.Max(r.Left, SB) + 6;
            var (bt, bb) = CurveBand(r);
            if (r.Width > 90 && bb - bt > 40)
            {
                ui.Text("1.5×", Math.Min(r.Right, W) - 8, bt + 5, 9, Th.Text.A(0.4f), false, 1);
                ui.Text("0.67×", Math.Min(r.Right, W) - 8, bb - 5, 9, Th.Text.A(0.4f), false, 1);
            }
        }
        if (!n.HasCurve) return;
        var lineCol = curveMode ? SKColors.White : Th.Text.A(0.55f);
        using (var p = new SKPath())
        {
            var pts = n.Curve;
            p.MoveTo(r.Left, CurveY(r, pts[0].F));
            foreach (var pt in pts) p.LineTo(r.Left + (float)(pt.U * pps), CurveY(r, pt.F));
            p.LineTo(Math.Max(r.Right, r.Left + (float)(pts[^1].U * pps)), CurveY(r, pts[^1].F));
            paint.Style = SKPaintStyle.Stroke; paint.StrokeWidth = curveMode ? 2 : 1.3f; paint.StrokeJoin = SKStrokeJoin.Round;
            if (curveMode)
            {
                using var mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 4);
                paint.MaskFilter = mf; paint.Color = Th.Accent.A(0.8f); paint.StrokeWidth = 4;
                c.DrawPath(p, paint);
                paint.MaskFilter = null; paint.StrokeWidth = 2;
            }
            paint.Color = lineCol;
            c.DrawPath(p, paint);
            paint.Style = SKPaintStyle.Fill;
        }
        if (!curveMode) return;
        for (int i = 0; i < n.Curve.Count; i++)
        {
            var pt = n.Curve[i];
            float px = r.Left + (float)(pt.U * pps), py = CurveY(r, pt.F);
            bool act = (grab == n && mode == Mode.Curve && curveIdx == i) || (hover == n && hoverPt == i);
            float rd = act ? 6.5f : 4.5f;
            paint.Color = Th.Accent; c.DrawCircle(px, py, rd + 1.5f, paint);
            paint.Color = SKColors.White; c.DrawCircle(px, py, rd - 1, paint);
            if (act || focus > 0.6f)
            {
                string s = (n.Rate * pt.F).ToString("0.00") + "×";
                float tw = ui.Measure(s, 10.5f, true);
                float lx = Math.Clamp(px + 9, Math.Max(r.Left, SB) + 4, Math.Max(Math.Max(r.Left, SB) + 4, Math.Min(r.Right, W) - tw - 8));
                float ly = py < y1 ? py + 13 : py - 13;
                ui.Fill(new SKRect(lx - 4, ly - 8, lx + tw + 4, ly + 8), 4, new SKColor(10, 11, 14, (byte)(act ? 230 : 170)));
                ui.Text(s, lx, ly, 10.5f, act ? Th.Accent : Th.Text, true);
            }
        }
    }

    /// <summary>Filled min/max envelope, one column per pixel, mapped back into the source through the node's speed.</summary>
    SKPath WavePath(Node n, SKRect r, float top, float bot)
    {
        float xa = Math.Max(r.Left, SB - 4), xb = Math.Min(r.Right, W + 4);
        int count = (int)(xb - xa) + 1;
        if (count < 2) return null;
        if (wTop.Length < count) { wTop = new float[count + 512]; wBot = new float[count + 512]; }
        var clip = n.Clip;
        double k = n.Rate * clip.Rate, span = k / pps;
        bool curve = n.HasCurve;
        float mid = (top + bot) / 2, amp = (bot - top) / 2 * 0.97f, gain = Math.Min(4f, Db.Gain(n.GainDb));
        float pmn = 0, pmx = 0;
        double next = curve ? n.SrcAt((xa - r.Left) / pps) * clip.Rate : 0;
        for (int i = 0; i < count; i++)
        {
            double f0, f1;
            if (curve) { f0 = next; f1 = next = n.SrcAt((xa + i + 1 - r.Left) / pps) * clip.Rate; }
            else { f0 = n.SrcStart * clip.Rate + (xa + i - r.Left) / pps * k; f1 = f0 + span; }
            clip.MinMax(f0, f1, out float mn, out float mx);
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
            double t = P.Nodes.Count == 0 ? 0 : Math.Max(0, X2T(Math.Max(dragX, SB)));
            float wy = P.Nodes.Count == 0 ? 0 : (float)(Math.Round((Y2W(Math.Max(dragY, RulerH)) - Node.H / 2) / RowSnap) * RowSnap);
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
                ui.Text(ui.Fit(name, Math.Max(40, r.Width - 20), 12, true), Math.Max(r.Left, SB) + 10, r.Top + 14, 12, Th.Text.A(da), true);
                ui.Text(sec > 0 ? Th.Time(sec, 2) : "reading…", Math.Max(r.Left, SB) + 10, r.Top + 32, 11, Th.Accent.A(da));
                c.Restore();
                if (shift) wy += Node.H + 12; else t += sec;
            }
            Anim.Busy = true;
        }

        float ea = emptyA.To(P.Nodes.Count == 0 && dragFiles == null && pending.Count == 0 ? 1 : 0, dt);
        if (ea > 0.01f)
        {
            float cx = (SB + W) / 2, cy = (RulerH + H) / 2, breathe = 0.85f + 0.15f * MathF.Sin(time * 1.6f);
            ui.Text("Drop audio anywhere", cx, cy - 12, 26, Th.Text.A(ea * breathe), true, 0);
            ui.Text("X is time · stack files in a column to play them together · right-drag to pan, wheel to zoom · F1 for all shortcuts", cx, cy + 22, 12.5f, Th.Dim.A(ea), false, 0);
            if (ea > 0.5f) Anim.Busy = true;
        }

        if (curveMode)
        {
            // A reminder that dragging inside a node now bends its speed instead of moving it.
            string s = "SPEED CURVE  ·  drag in a node: bend · double / right click a point: remove · V: done";
            float w = ui.Measure(s, 11, true) + 24, cx = (SB + W) / 2;
            var r = new SKRect(cx - w / 2, H - 40, cx + w / 2, H - 14);
            ui.Fill(r, 13, Th.Accent.A(0.92f));
            ui.Text(s, cx, r.MidY, 11, Ink, true, 0);
        }
    }
    double snapShown;

    // ---------- ruler, markers, notes, playhead ----------

    void DrawRuler()
    {
        var c = ui.C;
        float xa = T2X(P.Start), xb = T2X(P.End), xc = T2X(P.Cursor);
        bool has = P.Nodes.Count > 0;

        // Marker and note lines run through the whole canvas.
        if (has)
        {
            ui.Line(xa, RulerH, xa, H, Th.StartCol.A(0.55f), 1);
            ui.Line(xb, RulerH, xb, H, Th.EndCol.A(0.55f), 1);
        }
        foreach (var m in P.Marks)
        {
            float x = T2X(m.T);
            if (x < SB - 2 || x > W + 2) continue;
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
        c.DrawRect(SB, 0, W - SB, RulerH, paint);
        ui.Line(SB, RulerH - 0.5f, W, RulerH - 0.5f, new SKColor(255, 255, 255, 18));
        ui.Line(SB, FlagH + 0.5f, W, FlagH + 0.5f, new SKColor(255, 255, 255, 9));

        double major = Steps[^1];
        foreach (double s in Steps) if (s * pps >= 110) { major = s; break; }
        int dec = major >= 1 ? 0 : major >= 0.1 ? 1 : major >= 0.01 ? 2 : major >= 0.001 ? 3 : 4;
        double minor = major / 5 * pps >= 14 ? major / 5 : major;
        for (double t = Math.Floor(X2T(SB) / minor) * minor; ; t += minor)
        {
            float x = T2X(t);
            if (x > W) break;
            bool maj = Math.Abs(t / major - Math.Round(t / major)) < 1e-6;
            ui.Line(x, RulerH - (maj ? 9 : 4), x, RulerH, maj ? Th.Dim : Th.Dim.A(0.5f));
            if (maj && t >= -1e-9) ui.Text(Th.Time(Math.Abs(t) < 1e-9 ? 0 : t, dec), x + 5, FlagH + 11, 10.5f, Th.Dim);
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

        // Notes: flags in the top band of the ruler.
        foreach (var m in P.Marks)
        {
            float pop = m.Pop.To(1, dt);
            var r = MarkRect(m);
            if (r.Right < SB - 4 || r.Left > W + 4) continue;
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
        float y0 = FlagH + 3, y1 = FlagH + 18;
        var r = left ? new SKRect(x - w, y0, x, y1) : new SKRect(x, y0, x + w, y1);
        bool hot = Math.Abs(mx - x) <= 9 && my <= RulerH && mode == Mode.None && hoverMark == null;
        float h = ui.Sp("flag" + label[0], 0, 500, 0.8f).To(hot || active ? 1 : 0, dt);
        if (h > 0.01f) ui.Glow(r, 4, 12, 0, col.A(0.6f * h));
        ui.Fill(r, 4, col);
        ui.Text(label, r.MidX, r.MidY, 9.5f, Ink, true, 0);
        ui.Line(x, y0, x, RulerH, col, 1.5f + h);
    }

    // ---------- panels ----------

    static string DbText(double v) => v <= -60 ? "-inf" : v.ToString("+0.0;-0.0;0.0") + " dB";

    void DrawPanels()
    {
        var c = ui.C;
        bool modal = settings || help;
        ui.Enabled = !modal && mode == Mode.None;

        DrawSide();

        if (downloading)
        {
            Anim.Busy = true;
            var r = new SKRect(W - 336, updRect.Top, W - 16, updRect.Bottom);
            ui.Card(r, 17);
            DrawProgress("updpill", new SKRect(r.Left + 12, r.Bottom - 10, r.Right - 12, r.Bottom - 6));
            ui.Text($"Chop {update?.Version}  ·  " + DownloadText(), r.Left + 14, r.Top + 13, 11, Th.Text);
        }
        else if (update != null)
        {
            string label = updateBusy ? updateStatus : updateReady ? "Restart to update" : "Update to " + update.Version;
            if (ui.Button("upd", updRect, label, false, true)) InstallUpdate();
        }

        // Toasts
        float ty = RulerH + 16, tcx = (SB + W) / 2;
        for (int i = 0; i < toasts.Count; i++)
        {
            var (text, age) = toasts[i];
            age += dt; toasts[i] = (text, age);
            const float life = 3.4f;
            float a = Math.Min(1, age / 0.18f) * Math.Clamp((life - age) / 0.35f, 0, 1);
            float ease = 1 - MathF.Pow(1 - Math.Min(1, age / 0.3f), 3);
            float w = ui.Measure(text, 12.5f) + 30;
            var r = new SKRect(tcx - w / 2, ty - 14 * (1 - ease), tcx + w / 2, ty - 14 * (1 - ease) + 32);
            ui.Glow(r, 16, 24, 6, new SKColor(0, 0, 0, (byte)(120 * a)));
            ui.Fill(r, 16, new SKColor(36, 40, 50).A(a));
            ui.Stroke(r, 16, new SKColor(255, 255, 255, (byte)(26 * a)));
            ui.Text(text, tcx, r.MidY, 12.5f, Th.Text.A(a), false, 0);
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

    void Section(string label, float x, float y, string hint = null)
    {
        ui.Text(label, x, y, 9.5f, Th.Dim, true);
        if (hint != null) ui.Text(hint, x + SideW - 32, y, 9.5f, Th.Dim.A(0.7f), false, 1);
    }

    /// <summary>The side panel: transport, levels, export, whatever is selected, and the list of notes.</summary>
    void DrawSide()
    {
        if (SB < 1) return;
        var c = ui.C;
        float ox = SB - SideW, x = ox + 16, w = SideW - 32, gap = 6;
        var panel = new SKRect(ox, 0, ox + SideW, H);
        // Shadow falling onto the canvas, then the panel itself.
        using (var sh = SKShader.CreateLinearGradient(new SKPoint(SB, 0), new SKPoint(SB + 22, 0), new[] { new SKColor(0, 0, 0, 110), SKColors.Transparent }, SKShaderTileMode.Clamp))
        {
            paint.Shader = sh; paint.Style = SKPaintStyle.Fill;
            c.DrawRect(SB, 0, 22, H, paint);
            paint.Shader = null;
        }
        ui.Fill(panel, 0, Th.Panel);
        ui.Line(SB - 0.5f, 0, SB - 0.5f, H, new SKColor(255, 255, 255, 20));
        c.Save();
        c.ClipRect(panel);
        bool was = ui.Enabled;
        ui.Enabled = was && sideA.X > 0.9f;

        // Logo
        float y = 28;
        for (int i = 0; i < 4; i++)
        {
            float bh = new[] { 8f, 16f, 11f, 6f }[i] * (1 + 0.25f * (Player.Playing ? MathF.Sin(time * 9 + i * 1.7f) : 0));
            ui.Fill(new SKRect(x + i * 5, y - bh / 2, x + i * 5 + 3, y + bh / 2), 1.5f, Th.Accent);
        }
        ui.Text("Chop", x + 28, y, 18, Th.Text, true);
        ui.Text("v" + Updater.Current, x + w, y + 1, 10.5f, Th.Dim, false, 1);

        // Time
        y = 74;
        bool playing = Player.Playing;
        ui.Text(Th.Time(P.Cursor), x, y, 31, Th.Text, true);
        ui.Text($"{Th.Time(P.Start, 1)} → {Th.Time(P.End, 1)}   ·   {Th.Time(P.End - P.Start, 1)}", x + 1, y + 27, 11, Th.Dim);

        // Transport
        y = 122;
        var pr = new SKRect(x, y, x + 168, y + 46);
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
        if (ui.Button("loop", new SKRect(x + 174, y, x + w, y + 46), "loop", loop)) { loop = !loop; Cfg.I.Loop = loop; Cfg.I.Save(); ApplyRange(); }

        // Meters
        y = 180;
        MeterH(new SKRect(x, y, x + w, y + 6), meterL.X, peakHoldL);
        MeterH(new SKRect(x, y + 9, x + w, y + 15), meterR.X, peakHoldR);

        y = 206;
        double m = P.MasterDb;
        if (ui.Slider("master", new SKRect(x, y, x + w, y + 34), "master", ref m, -60, 12, 0, 0.5, DbText, 1)) { P.Push("master"); P.MasterDb = m; Changed(false); }
        y += 40;
        double mon = Cfg.I.MonitorDb;
        if (ui.Slider("monitor", new SKRect(x, y, x + w, y + 34), "app volume", ref mon, -60, 12, 0, 0.5, DbText, 1)) { Cfg.I.MonitorDb = mon; Player.SetMonitor(Db.Gain(mon)); Cfg.I.Save(); }

        // Export
        y += 56;
        Section("EXPORT", x, y, "start → end");
        y += 14;
        float bw = (w - gap * 2) / 3;
        if (ui.Button("norm", new SKRect(x, y, x + bw, y + 32), "normalize", Cfg.I.Normalize, false, true, 11.5f)) { Cfg.I.Normalize = !Cfg.I.Normalize; Cfg.I.Save(); SchedulePre(); }
        if (ui.Button("fmt", new SKRect(x + bw + gap, y, x + bw * 2 + gap, y + 32), Ext == ".mp3" ? "MP3" : "WAV", false, false, Writer.Mp3Available)) { Cfg.I.Format = Cfg.I.Format == "MP3" ? "WAV" : "MP3"; Cfg.I.Save(); SchedulePre(); }
        bool can = P.Nodes.Count > 0 && P.End - P.Start > 0.005;
        if (ui.Button("saveas", new SKRect(x + (bw + gap) * 2, y, x + w, y + 32), "save as", false, false, can)) SaveAs();
        y += 38;
        // Drag the rendered result out; a plain click copies it as a file.
        var dr = new SKRect(x, y, x + w, y + 46);
        if (ui.Hot(dr) && ui.Pressed) { dragPressX = mx; dragPressY = my; dragStarted = false; }
        bool click = ui.Button("drag", dr, can ? $"DRAG OUT   {Th.Time(P.End - P.Start, 2)}" : "DRAG OUT", false, can, can, 12.5f);
        if (ui.Active == "drag" && ui.Down && !dragStarted && (Math.Abs(mx - dragPressX) > 5 || Math.Abs(my - dragPressY) > 5)) { dragStarted = true; DragOut(); }
        if (click && !dragStarted) CopyOut();

        // Selection
        y += 68;
        Section("SELECTION", x, y, curveMode ? "speed curve on" : null);
        y += 14;
        y = DrawSelection(x, y, w, gap);

        // Notes
        float bottom = H - 58;
        y += 22;
        if (bottom - y > 40)
        {
            Section("NOTES", x, y, "M at the playhead");
            y += 12;
            if (P.Marks.Count == 0) ui.Text("no notes yet", x, y + 12, 11.5f, Th.Dim.A(0.6f));
            Mark kill = null;
            for (int i = 0; i < P.Marks.Count && y + 26 <= bottom; i++, y += 26)
            {
                var mk = P.Marks[i];
                var row = new SKRect(x - 6, y, x + w + 6, y + 24);
                bool hot = ui.Hot(row), sel = selMark == mk;
                float ha = ui.Sp("mr" + i, 0, 600, 1).To(sel ? 1 : hot ? 0.6f : 0, dt);
                if (ha > 0.01f) ui.Fill(row, 7, Th.Ctl.A(ha));
                paint.Color = Th.Hues[mk.Hue % Th.Hues.Length]; paint.Style = SKPaintStyle.Fill;
                c.DrawCircle(x + 5, row.MidY, 4, paint);
                ui.Text(Th.Time(mk.T, 1), x + 18, row.MidY, 11, Th.Dim);
                string label = edit == mk ? editText : mk.Text;
                ui.Text(ui.Fit(label == "" ? "—" : label, w - 100, 11.5f), x + 76, row.MidY, 11.5f, Th.Text.A(label == "" ? 0.4f : 0.95f));
                var xr = new SKRect(row.Right - 26, y + 2, row.Right - 4, y + 22);
                if (hot && ui.Button("mx" + i, xr, "×", false, false, true, 13)) kill = mk;
                else if (hot && ui.Pressed && !xr.Contains(mx, my))
                {
                    ClearSelection(); selMark = mk; Seek(mk.T);
                    if (ui.Double) BeginEdit(mk, mk.Text);
                    ui.Active = "mrow";
                }
            }
            if (kill != null) { P.Push(); P.Marks.Remove(kill); if (selMark == kill) selMark = null; P.Touch(); }
        }

        // Bottom row
        float by = H - 46, tw = (w - gap * 2) / 3;
        if (ui.Button("set", new SKRect(x, by, x + tw, by + 32), "settings", false, false, true, 11.5f)) settings = true;
        if (ui.Button("help", new SKRect(x + tw + gap, by, x + tw * 2 + gap, by + 32), "keys  F1", false, false, true, 11.5f)) help = true;
        if (ui.Button("full", new SKRect(x + (tw + gap) * 2, by, x + w, by + 32), "full  F11", false, false, true, 11.5f)) Host?.ToggleFullscreen();

        ui.Enabled = was;
        c.Restore();
    }

    /// <summary>Controls for the selected nodes (or the selected note / comment). Returns the y below them.</summary>
    float DrawSelection(float x, float y, float w, float gap)
    {
        var c = ui.C;
        var sel = Selected;
        float a = inspA.X;
        if (sel.Count == 0 && selMark == null && selComment == null)
        {
            ui.Text("nothing selected", x, y + 12, 12, Th.Dim.A(0.75f));
            ui.Text("click a node · S cuts under the mouse", x, y + 32, 11, Th.Dim.A(0.5f));
            ui.Text("M note · C comment · V speed curve", x, y + 50, 11, Th.Dim.A(0.5f));
            return y + 62;
        }
        using var lp = new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * Math.Clamp(a, 0, 1))) };
        c.SaveLayer(lp);
        c.Translate(-10 * (1 - Math.Clamp(a, 0, 1)), 0);
        float half = (w - gap) / 2;

        if (sel.Count == 0)
        {
            // A note or a comment frame.
            object target = (object)selMark ?? selComment;
            string text = selMark != null ? selMark.Text : selComment.Text;
            var col = Th.Hues[(selMark?.Hue ?? selComment.Hue) % Th.Hues.Length];
            paint.Color = col; paint.Style = SKPaintStyle.Fill;
            c.DrawCircle(x + 6, y + 14, 5, paint);
            if (edit == target) DrawEdit(x + 20, y + 14, 13, true, Th.Text);
            else ui.Text(ui.Fit(text == "" ? (selMark != null ? "note" : "comment") : text, w - 24, 13, true), x + 20, y + 14, 13, Th.Text, true);
            y += 34;
            ui.Text(selMark != null ? "note at " + Th.Time(selMark.T, 2) : "comment frame · drag its title to move what is inside", x, y, 11, Th.Dim);
            y += 18;
            if (ui.Button("srn", new SKRect(x, y, x + half, y + 32), "rename  F2", false, false, true, 11.5f)) Rename();
            if (ui.Button("sdel", new SKRect(x + half + gap, y, x + w, y + 32), "delete", false, false, true, 11.5f)) DeleteSelected();
            y += 32;
            // Colour
            y += 10;
            for (int i = 0; i < Th.Hues.Length; i++)
            {
                var hr = new SKRect(x + i * 30, y, x + i * 30 + 22, y + 22);
                bool cur = (selMark?.Hue ?? selComment.Hue) % Th.Hues.Length == i;
                if (cur) ui.Stroke(new SKRect(hr.Left - 3, hr.Top - 3, hr.Right + 3, hr.Bottom + 3), 8, Th.Text.A(0.8f), 1.4f);
                ui.Fill(hr, 6, Th.Hues[i]);
                if (ui.Hot(hr) && ui.Pressed && !cur)
                {
                    P.Push();
                    if (selMark != null) selMark.Hue = i; else selComment.Hue = i;
                    P.Touch(); ui.Active = "hue";
                }
            }
            y += 22;
            c.Restore();
            return y;
        }

        var first = sel[0];
        var nameR = new SKRect(x - 4, y, x + w + 4, y + 28);
        bool nameHot = ui.Hot(nameR);
        if (nameHot && edit != first) ui.Fill(nameR, 7, Th.Ctl.A(0.7f));
        string dur = sel.Count > 1 ? "" : Th.Time(first.Len, 2);
        if (edit == first)
        {
            ui.Fill(nameR, 7, new SKColor(10, 11, 14));
            ui.Stroke(nameR, 7, Th.Accent.A(0.8f));
            DrawEdit(x + 4, nameR.MidY, 13, true, Th.Text);
        }
        else
        {
            string label = sel.Count > 1 ? sel.Count + " nodes" : first.Name;
            ui.Text(ui.Fit(label, w - ui.Measure(dur, 11) - 16, 13, true), x + 4, nameR.MidY, 13, Th.Text, true);
            ui.Text(dur, x + w, nameR.MidY, 11, Th.Dim, false, 1);
            if (nameHot && ui.Pressed && sel.Count == 1) { BeginEdit(first, first.Name); ui.Active = "name"; }
        }
        y += 34;

        double v = first.Rate;
        if (ui.Slider("speed", new SKRect(x, y, x + w, y + 34), "speed", ref v, 0.5, 2, 1, 0.01, s => s.ToString("0.00") + "×", 0.02)) ApplyNodes("rate", n => n.SetRate(v), true);
        y += 40;
        float third = (w - gap * 2) / 3;
        if (ui.Button("keep", new SKRect(x, y, x + third, y + 32), "keep pitch", first.KeepPitch, false, true, 11.5f)) { bool k = !first.KeepPitch; ApplyNodes(null, n => n.KeepPitch = k, true); }
        if (ui.Button("curve", new SKRect(x + third + gap, y, x + third * 2 + gap, y + 32), "curve  V", curveMode, false, true, 11.5f)) curveMode = !curveMode;
        bool anyCurve = sel.Any(n => n.HasCurve);
        if (ui.Button("flat", new SKRect(x + (third + gap) * 2, y, x + w, y + 32), "flatten", false, false, anyCurve, 11.5f))
            ApplyNodes(null, n => { if (!n.HasCurve) return; double se = n.SrcAt(n.Len); n.Curve.Clear(); Refit(n, se, false); }, true);
        y += 38;
        double st = first.Semis;
        if (ui.Slider("pitch", new SKRect(x, y, x + w, y + 34), "pitch", ref st, -12, 12, 0, 1, s => s.ToString("+0;-0;0") + " st")) ApplyNodes("pitch", n => n.Semis = (int)st, true);
        y += 40;
        double g = first.GainDb;
        if (ui.Slider("gain", new SKRect(x, y, x + w, y + 34), "gain", ref g, -60, 12, 0, 0.5, DbText, 1)) ApplyNodes("gain", n => n.GainDb = g, false);
        y += 40;
        float q = (w - gap * 3) / 4;
        if (ui.Button("mute", new SKRect(x, y, x + q, y + 32), "mute", first.Mute, false, true, 11.5f)) { bool mu = !first.Mute; ApplyNodes(null, n => n.Mute = mu, false); }
        if (ui.Button("split", new SKRect(x + q + gap, y, x + q * 2 + gap, y + 32), "split", false, false, true, 11.5f)) Split(false);
        if (ui.Button("dup", new SKRect(x + (q + gap) * 2, y, x + q * 3 + gap * 2, y + 32), "copy", false, false, true, 11.5f)) Duplicate();
        if (ui.Button("del", new SKRect(x + (q + gap) * 3, y, x + w, y + 32), "delete", false, false, true, 11.5f)) DeleteSelected();
        y += 32;
        c.Restore();
        return y;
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
        var card = SKRect.Create((W - 500) / 2, (H - 510) / 2, 500, 510);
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
        ("drop files", "add nodes (hold Shift: stack as a column)"),
        ("right / middle drag", "pan the canvas"),
        ("wheel", "zoom time · Ctrl: node height · Shift / Alt: scroll"),
        ("F", "frame everything (or the selection)"),
        ("drag a node", "move · Alt: leave a copy · Shift: no snapping"),
        ("drag node edges", "trim"),
        ("drag corner dots", "fade in / out"),
        ("S", "cut the node under the mouse (or at the playhead)"),
        ("M chip on a node,  Ctrl+M", "mute"),
        ("F2,  double-click a name", "rename a node, a note or a comment"),
        ("M", "note at the playhead · drag its flag · double-click: rename"),
        ("C", "comment frame around the selection · drag its title to move the group"),
        ("V", "speed curve: drag inside a node to bend its speed over time"),
        ("drag on empty space", "box select"),
        ("click empty / ruler", "move the playhead"),
        ("drag START / END flags", "where playback and export begin and stop"),
        ("[  or  I,   ]  or  O", "set start / end at the playhead"),
        ("double-click a flag", "reset it · double-click a node body: markers around it"),
        ("Space,  L", "play / stop,  loop"),
        ("Del,  Ctrl+D", "delete, duplicate"),
        ("Ctrl+Z,  Ctrl+Y", "undo, redo"),
        ("DRAG OUT", "drag the result out · click or Ctrl+C: copy as a file"),
        ("Ctrl+S,  Ctrl+E,  Ctrl+O", "save as, open export folder, open files"),
        ("Tab,  F11", "hide the side panel, full screen"),
    };

    void DrawHelp(float a)
    {
        var c = ui.C;
        float rowH = Math.Min(24, (H - 130) / HelpRows.Length);
        float ch = 76 + HelpRows.Length * rowH + 16;
        var card = SKRect.Create((W - 720) / 2, (H - ch) / 2, 720, ch);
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
            ui.Text(what, card.Left + 250, y, 12.5f, Th.Text);
            y += rowH;
        }
        c.Restore();
    }
}
