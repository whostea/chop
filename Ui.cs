using SkiaSharp;

namespace Chop;

static class Th
{
    public static readonly SKColor Bg = new(11, 12, 15), Grid = new(19, 21, 26), GridMajor = new(27, 30, 37), Axis = new(46, 51, 63);
    public static readonly SKColor Panel = new(21, 23, 29), Ctl = new(35, 39, 48), CtlHot = new(48, 53, 65), Line = new(52, 58, 71);
    public static readonly SKColor Text = new(222, 226, 234), Dim = new(124, 132, 148), Accent = new(255, 92, 147);
    public static readonly SKColor StartCol = new(94, 230, 160), EndCol = new(255, 176, 84), NodeBg = new(26, 29, 36);

    /// <summary>Colours for notes and comment frames.</summary>
    public static readonly SKColor[] Hues = { new(255, 206, 92), new(92, 200, 255), new(120, 230, 150), new(178, 140, 255), new(255, 120, 170), new(255, 150, 90) };

    public static SKColor Mix(SKColor a, SKColor b, float t)
    {
        t = Math.Clamp(t, 0, 1);
        return new SKColor((byte)(a.Red + (b.Red - a.Red) * t), (byte)(a.Green + (b.Green - a.Green) * t), (byte)(a.Blue + (b.Blue - a.Blue) * t), (byte)(a.Alpha + (b.Alpha - a.Alpha) * t));
    }

    public static SKColor A(this SKColor c, float alpha) => c.WithAlpha((byte)Math.Clamp(c.Alpha * alpha, 0, 255));

    public static string Time(double sec, int dec = 3)
    {
        if (double.IsNaN(sec) || sec < 0) sec = 0;
        int m = (int)(sec / 60);
        double s = sec - m * 60;
        if (Math.Round(s, dec) >= 60) { m++; s = 0; } // avoid "0:60.000" from rounding
        return m + ":" + s.ToString(dec == 0 ? "00" : "00." + new string('0', dec));
    }
}

/// <summary>
/// Tiny immediate-mode UI on a Skia canvas: every widget is drawn and hit-tested in the same call,
/// and each one owns a few springs (hover, press, value) so everything eases instead of snapping.
/// </summary>
sealed class Ui
{
    public SKCanvas C;
    public float Mx, My, Dt, Wheel;
    public bool Down, Pressed, Released, Double, RPressed, Enabled = true;
    /// <summary>Widget that captured the mouse on press; released at the end of the frame the button goes up.</summary>
    public string Active;

    readonly Dictionary<string, Spring> springs = new();
    readonly SKPaint p = new() { IsAntialias = true }, tp = new() { IsAntialias = true, SubpixelText = true };
    static readonly SKTypeface Regular = Face(SKFontStyleWeight.Normal), Bold = Face(SKFontStyleWeight.SemiBold);

    static SKTypeface Face(SKFontStyleWeight w)
    {
        foreach (string f in new[] { "Inter", "SF Pro Text", "Segoe UI Variable Text", "Segoe UI", "Helvetica Neue", "Noto Sans", "DejaVu Sans" })
        {
            var t = SKTypeface.FromFamilyName(f, w, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            if (t != null && t.FamilyName.Equals(f, StringComparison.OrdinalIgnoreCase)) return t;
        }
        return SKTypeface.FromFamilyName(null, w, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright) ?? SKTypeface.Default;
    }

    public Spring Sp(string id, float init = 0, float k = 420, float d = 1)
    {
        if (!springs.TryGetValue(id, out var s)) springs[id] = s = new Spring(init, k, d);
        return s;
    }

    public bool Hot(SKRect r) => Enabled && r.Contains(Mx, My);

    public void EndFrame() { if (!Down) Active = null; }

    // ---------- drawing ----------

    /// <summary>
    /// A card zoomed far in can be millions of pixels wide; Skia still walks (and, for blurs and anti-aliased
    /// clips, rasterizes) the whole shape. Cut it to what is visible plus a margin wide enough that its rounded
    /// corners and shadow never show the cut.
    /// </summary>
    public SKRect Visible(SKRect r, float margin)
    {
        var b = C.LocalClipBounds;
        if (b.IsEmpty) return r;
        float l = b.Left - margin, t = b.Top - margin, rt = b.Right + margin, bt = b.Bottom + margin;
        if (r.Left >= l && r.Top >= t && r.Right <= rt && r.Bottom <= bt) return r;
        return new SKRect(Math.Max(r.Left, l), Math.Max(r.Top, t), Math.Min(r.Right, rt), Math.Min(r.Bottom, bt));
    }

    /// <summary>Clip to a rounded card (anti-aliased only when it is big enough for the corners to matter).</summary>
    public void ClipCard(SKRect r, float rad)
    {
        r = Visible(r, rad + 4);
        if (r.Height > 48 && r.Width > 48) { using var rr = new SKRoundRect(r, rad); C.ClipRoundRect(rr, SKClipOperation.Intersect, true); }
        else C.ClipRect(r);
    }

    public void Fill(SKRect r, float rad, SKColor c)
    {
        r = Visible(r, rad + 4);
        p.Style = SKPaintStyle.Fill; p.Color = c; p.Shader = null; p.MaskFilter = null;
        C.DrawRoundRect(r, rad, rad, p);
    }

    public void Stroke(SKRect r, float rad, SKColor c, float w = 1)
    {
        r = Visible(r, rad + w + 4);
        p.Style = SKPaintStyle.Stroke; p.StrokeWidth = w; p.Color = c; p.Shader = null; p.MaskFilter = null;
        C.DrawRoundRect(r, rad, rad, p);
        p.Style = SKPaintStyle.Fill;
    }

    public void Line(float x0, float y0, float x1, float y1, SKColor c, float w = 1)
    {
        p.Style = SKPaintStyle.Stroke; p.StrokeWidth = w; p.Color = c; p.Shader = null; p.MaskFilter = null;
        C.DrawLine(x0, y0, x1, y1, p);
        p.Style = SKPaintStyle.Fill;
    }

    /// <summary>
    /// Soft drop shadow / glow behind a rounded rect. A real blur per call costs a blur of the whole area every frame,
    /// which hundreds of nodes can't afford, so each (blur, radius) pair is blurred once into a small white nine-patch
    /// and stretched over the rect, tinted by a colour filter.
    /// </summary>
    public void Glow(SKRect r, float rad, float blur, float dy, SKColor c)
    {
        if (c.Alpha == 0 || r.Width <= 0 || r.Height <= 0) return;
        r = Visible(r, rad + blur * 2 + Math.Abs(dy) + 8);
        int b = Math.Max(1, (int)MathF.Round(blur));
        float rq = MathF.Round(Math.Max(0, rad) * 2) / 2;
        var (img, pad, corner) = GlowImage(b, rq);
        r.Offset(0, dy);
        var dst = new SKRect(r.Left - pad, r.Top - pad, r.Right + pad, r.Bottom + pad);
        // An alpha-only image is drawn as a mask in the paint's colour: no colour filter needed.
        p.Style = SKPaintStyle.Fill; p.Color = c; p.Shader = null; p.MaskFilter = null;
        // Only the ring: the middle of a glow sits under the card it belongs to, and on a card bigger than the screen
        // that middle would be a full-screen blend for nothing. Corners as they are, edges stretched along their length.
        float k = pad + corner;
        float kx = Math.Min(k, dst.Width / 2), ky = Math.Min(k, dst.Height / 2);
        int sz = img.Width;
        float s0 = k, s1 = sz - k;
        float x0 = dst.Left, x1 = dst.Left + kx, x2 = dst.Right - kx, x3 = dst.Right;
        float y0 = dst.Top, y1 = dst.Top + ky, y2 = dst.Bottom - ky, y3 = dst.Bottom;
        void Part(float sl, float st, float sr, float sb, float dl, float dt, float dr, float db)
        {
            if (dr - dl < 0.01f || db - dt < 0.01f) return;
            C.DrawImage(img, new SKRect(sl, st, sr, sb), new SKRect(dl, dt, dr, db), p);
        }
        Part(0, 0, kx, ky, x0, y0, x1, y1);                       // corners
        Part(sz - kx, 0, sz, ky, x2, y0, x3, y1);
        Part(0, sz - ky, kx, sz, x0, y2, x1, y3);
        Part(sz - kx, sz - ky, sz, sz, x2, y2, x3, y3);
        Part(s0, 0, s0 + 1, ky, x1, y0, x2, y1);                  // edges
        Part(s0, sz - ky, s0 + 1, sz, x1, y2, x2, y3);
        Part(0, s0, kx, s0 + 1, x0, y1, x1, y2);
        Part(sz - kx, s0, sz, s0 + 1, x2, y1, x3, y2);
        // The middle only shows when the card is small next to its blur (it then isn't covered well by the card).
        if (pad > Math.Min(r.Width, r.Height) / 2) Part(s0, s0, s0 + 1, s0 + 1, x1, y1, x2, y2);
    }

    static readonly Dictionary<(int, float), (SKImage, int, int)> glows = new();

    static (SKImage img, int pad, int corner) GlowImage(int blur, float rad)
    {
        if (glows.TryGetValue((blur, rad), out var g)) return g;
        float sigma = blur * 0.5f;
        int pad = (int)MathF.Ceiling(sigma * 3) + 1, corner = (int)MathF.Ceiling(rad);
        int size = 2 * (pad + corner) + 1;
        using var surf = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Alpha8, SKAlphaType.Premul));
        surf.Canvas.Clear(SKColors.Transparent);
        using (var mf = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma))
        using (var bp = new SKPaint { IsAntialias = true, Color = SKColors.White, MaskFilter = mf })
            surf.Canvas.DrawRoundRect(new SKRect(pad, pad, size - pad, size - pad), rad, rad, bp);
        g = (surf.Snapshot(), pad, corner);
        if (glows.Count > 512) glows.Clear();
        glows[(blur, rad)] = g;
        return g;
    }

    public float Measure(string s, float size, bool bold = false)
    {
        tp.Typeface = bold ? Bold : Regular; tp.TextSize = size;
        return tp.MeasureText(s);
    }

    /// <summary>Draws text vertically centred on cy. align: -1 left, 0 centre, 1 right. Returns the width.</summary>
    public float Text(string s, float x, float cy, float size, SKColor c, bool bold = false, int align = -1)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        tp.Typeface = bold ? Bold : Regular; tp.TextSize = size; tp.Color = c;
        float w = tp.MeasureText(s);
        var m = tp.FontMetrics;
        float bx = align < 0 ? x : align == 0 ? x - w / 2 : x - w;
        C.DrawText(s, bx, cy - (m.Ascent + m.Descent) / 2, tp);
        return w;
    }

    /// <summary>Shortens text with an ellipsis so it fits maxW.</summary>
    public string Fit(string s, float maxW, float size, bool bold = false)
    {
        if (string.IsNullOrEmpty(s)) return s;
        // Names don't change between frames: remember the answer per width (rounded), binary search otherwise.
        var key = (s, (int)maxW, size, bold);
        if (fits.TryGetValue(key, out var hit)) return hit;
        string res;
        if (Measure(s, size, bold) <= maxW) res = s;
        else
        {
            int lo = 0, hi = s.Length - 1;
            while (lo < hi) { int m = (lo + hi + 1) / 2; if (Measure(s[..m] + "…", size, bold) <= maxW) lo = m; else hi = m - 1; }
            res = lo <= 1 ? "" : s[..lo] + "…";
        }
        if (fits.Count > 8192) fits.Clear();
        fits[key] = res;
        return res;
    }

    readonly Dictionary<(string, int, float, bool), string> fits = new();

    /// <summary>Floating panel: shadow, translucent body, hairline highlight.</summary>
    public void Card(SKRect r, float rad, float alpha = 1)
    {
        Glow(r, rad, 34, 10, new SKColor(0, 0, 0, (byte)(130 * alpha)));
        Fill(r, rad, Th.Panel.A(0.96f * alpha));
        Stroke(r, rad, new SKColor(255, 255, 255, (byte)(22 * alpha)));
    }

    // ---------- widgets ----------

    public bool Button(string id, SKRect r, string label, bool on = false, bool primary = false, bool enabled = true, float size = 12.5f)
    {
        bool hot = enabled && Hot(r);
        if (hot && Pressed) Active = id;
        bool held = Active == id && Down;
        bool click = Active == id && Released && hot;
        float h = Sp(id + "h").To(hot ? 1 : 0, Dt), pr = Sp(id + "p", 0, 900, 0.75f).To(held ? 1 : 0, Dt), o = Sp(id + "o").To(on || primary ? 1 : 0, Dt);
        float sc = 1 - 0.06f * pr;
        C.Save();
        C.Scale(sc, sc, r.MidX, r.MidY);
        float rad = Math.Min(10, r.Height / 2);
        var col = Th.Mix(Th.Mix(Th.Ctl, Th.CtlHot, h), Th.Mix(Th.Accent, new SKColor(255, 130, 172), h), o);
        if (o > 0.01f) Glow(r, rad, 16, 3, Th.Accent.A(0.35f * o));
        Fill(r, rad, enabled ? col : Th.Ctl.A(0.5f));
        Text(label, r.MidX, r.MidY, size, enabled ? Th.Mix(Th.Text, new SKColor(20, 10, 14), o) : Th.Dim.A(0.6f), o > 0.5f, 0);
        C.Restore();
        return click;
    }

    /// <summary>Value bar: drag to change, wheel for fine steps, double or right click to reset.</summary>
    public bool Slider(string id, SKRect r, string label, ref double v, double min, double max, double def, double step, Func<double, string> fmt, double snap = 0)
    {
        bool hot = Hot(r), changed = false;
        double nv = v;
        if (hot && Pressed) { Active = id; if (Double) nv = def; }
        if (hot && RPressed) nv = def;
        bool held = Active == id && Down;
        if (held && !Double)
        {
            nv = min + (max - min) * Math.Clamp((Mx - r.Left - 6) / Math.Max(1, r.Width - 12), 0, 1);
            if (snap > 0 && Math.Abs(nv - def) < snap) nv = def;
        }
        if (hot && Wheel != 0) { nv = v + Math.Sign(Wheel) * step; Wheel = 0; }
        nv = Math.Clamp(Math.Round(nv / step) * step, min, max);
        if (nv != v) { v = nv; changed = true; }

        float h = Sp(id + "h").To(hot || held ? 1 : 0, Dt), pr = Sp(id + "p", 0, 700, 0.8f).To(held ? 1 : 0, Dt);
        float t = Sp(id + "v", (float)((v - min) / (max - min)), 520, 0.85f).To((float)((v - min) / (max - min)), Dt);
        float t0 = (float)((def - min) / (max - min));
        float rad = Math.Min(10, r.Height / 2);
        Fill(r, rad, Th.Mix(Th.Ctl, Th.CtlHot, h * 0.6f));
        C.Save();
        using (var rr = new SKRoundRect(r, rad)) C.ClipRoundRect(rr, SKClipOperation.Intersect, true);
        float x0 = r.Left + 6 + (r.Width - 12) * Math.Min(t, t0), x1 = r.Left + 6 + (r.Width - 12) * Math.Max(t, t0);
        bool moved = Math.Abs(v - def) > step / 2;
        if (x1 - x0 > 0.5f) Fill(new SKRect(x0, r.Top, x1, r.Bottom), 0, Th.Accent.A(0.42f + 0.2f * h));
        C.Restore();
        float tx = r.Left + 6 + (r.Width - 12) * t, th = r.Height * (0.78f + 0.12f * h + 0.1f * pr);
        if (moved || h > 0.01f) Glow(new SKRect(tx - 2, r.MidY - th / 2, tx + 2, r.MidY + th / 2), 2, 10, 0, Th.Accent.A(0.6f * Math.Max(h, moved ? 0.5f : 0)));
        // The thumb is split in two so it never crosses the label or the value text.
        float tg = Math.Min(8, th / 2 - 2);
        Fill(new SKRect(tx - 1.5f, r.MidY - th / 2, tx + 1.5f, r.MidY - tg), 1.5f, moved ? Th.Accent : Th.Dim);
        Fill(new SKRect(tx - 1.5f, r.MidY + tg, tx + 1.5f, r.MidY + th / 2), 1.5f, moved ? Th.Accent : Th.Dim);
        Text(label, r.Left + 12, r.MidY, 11.5f, Th.Dim);
        Text(fmt(v), r.Right - 12, r.MidY, 12, Th.Text, false, 1);
        return changed;
    }

    /// <summary>Segmented choice with a pill that slides to the selected item.</summary>
    public int Segments(string id, SKRect r, string[] items, int sel)
    {
        float rad = Math.Min(10, r.Height / 2), w = r.Width / items.Length;
        Fill(r, rad, Th.Ctl);
        float x = Sp(id + "x", sel, 520, 0.8f).To(sel, Dt);
        var pill = new SKRect(r.Left + x * w + 2, r.Top + 2, r.Left + (x + 1) * w - 2, r.Bottom - 2);
        Glow(pill, rad - 2, 12, 2, Th.Accent.A(0.3f));
        Fill(pill, rad - 2, Th.Accent);
        for (int i = 0; i < items.Length; i++)
        {
            var ir = new SKRect(r.Left + i * w, r.Top, r.Left + (i + 1) * w, r.Bottom);
            string iid = id + i;
            if (Hot(ir) && Pressed) Active = iid;
            if (Active == iid && Released && Hot(ir)) sel = i;
            float near = 1 - Math.Min(1, Math.Abs(x - i));
            Text(items[i], ir.MidX, ir.MidY, 12, Th.Mix(Hot(ir) ? Th.Text : Th.Dim, new SKColor(20, 10, 14), near), near > 0.5f, 0);
        }
        return sel;
    }

    /// <summary>iOS-style switch.</summary>
    public bool Switch(string id, SKRect r, bool on)
    {
        bool hot = Hot(r);
        if (hot && Pressed) Active = id;
        if (Active == id && Released && hot) on = !on;
        float o = Sp(id + "o", on ? 1 : 0, 520, 0.7f).To(on ? 1 : 0, Dt);
        Fill(r, r.Height / 2, Th.Mix(Th.Ctl, Th.Accent, o));
        float kr = r.Height / 2 - 3, kx = r.Left + r.Height / 2 + (r.Width - r.Height) * o;
        p.Color = SKColors.White; p.Style = SKPaintStyle.Fill;
        C.DrawCircle(kx, r.MidY, kr, p);
        return on;
    }
}
