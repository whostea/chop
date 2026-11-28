using System.Diagnostics;
using SkiaSharp;

namespace Chop;

/// <summary>
/// Lock-free single-producer / single-consumer ring buffer of post-master mono audio samples,
/// stamped with high-resolution clock ticks so the 240 Hz renderer can slide its window
/// in sample-accurate sync with what is actually audible through the speakers.
/// </summary>
sealed class AudioTap
{
    const int Size = 1 << 16, Mask = Size - 1;
    readonly float[] ring = new float[Size];
    long writePos, written, writeStamp;

    public readonly int Rate;
    public long Written => Interlocked.Read(ref written);

    public AudioTap(int rate) { Rate = Math.Max(1, rate); }

    /// <summary>Called on the audio thread per mixed block (interleaved stereo, post-master gain).</summary>
    public void Write(ReadOnlySpan<float> stereo, int frames)
    {
        long w = writePos;
        for (int i = 0; i < frames; i++)
            ring[(int)((w + i) & Mask)] = (stereo[i * 2] + stereo[i * 2 + 1]) * 0.5f;
        writePos = w + frames;
    }

    /// <summary>Publishes the written samples and the timestamp right as the audio buffer is handed to the output.</summary>
    public void Commit()
    {
        long ts = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref written, writePos);
        Interlocked.Exchange(ref writeStamp, ts);
    }

    /// <summary>Estimated stream sample currently audible at the speakers.</summary>
    public double TargetSample(double latency)
    {
        long w = Interlocked.Read(ref written);
        if (w <= 0) return 0;
        long ts = Interlocked.Read(ref writeStamp);
        double since = Math.Clamp((Stopwatch.GetTimestamp() - ts) / (double)Stopwatch.Frequency, 0, 0.25);
        return w + (since - latency) * Rate;
    }

    /// <summary>Copies a window of samples centred on <paramref name="center"/>, never reading unwritten or overwritten slots.</summary>
    public void CopyWindow(long center, Span<float> dst)
    {
        long w = Interlocked.Read(ref written);
        int n = dst.Length;
        if (w <= 0) { dst.Clear(); return; }
        long start = center - (n >> 1);
        if (start + n > w) start = w - n;
        long oldest = w - (Size - 512);
        if (start < oldest) start = oldest;
        for (int i = 0; i < n; i++)
        {
            long idx = start + i;
            dst[i] = idx >= 0 && idx < w ? ring[(int)(idx & Mask)] : 0f;
        }
    }
}

/// <summary>
/// Ultra-fast 240 Hz full-screen background waveform visualiser:
/// - Direct zero-smear 1024-sample window (true track dynamics & transients, gentle 8 kHz low-pass only)
/// - Coloured after the active track(s) under the playhead (gain-weighted mix when overlapping)
/// - Crisp uniform 2.5 px line (1024 vertices) + 4-stage wide non-clipping GPU Gaussian bloom (~640x360).
/// </summary>
sealed class FftVisual : IDisposable
{
    const int WinN = 1024, Warmup = 48, Pts = 1024, Segs = Pts - 1;
    const float LowPassHz = 8000f;

    readonly float[] raw = new float[WinN + Warmup];
    readonly float[] points = new float[Pts];

    // Preallocated geometry for the crisp line: 4 vertices per point (outer/inner on both sides) and a
    // static index buffer, so a frame builds 4096 positions instead of 18 vertices per segment.
    readonly float[] px = new float[Pts], py = new float[Pts];
    readonly SKPoint[] corePos = new SKPoint[Pts * 4];
    readonly SKColor[] coreCol = new SKColor[Pts * 4];
    static readonly ushort[] CoreIdx = BuildIndices();
    SKColor lastCore;

    // Bloom, built like Unreal Engine 4's: the line is drawn into a half-resolution buffer; every further level
    // is that buffer shrunk by half again (down to 1/64 of the canvas) and blurred in the same draw, so each level
    // costs one pass. The levels are weighted after UE's default Bloom1..6 Tint and summed from the smallest up
    // (the UE "up" pass), and the result reaches the screen in one additive blit.
    const int Levels = 6;
    static readonly float[] BloomSize = { 0.3f, 1f, 2f, 10f, 30f, 64f };            // percent of the canvas width
    static readonly float[] BloomTint = { 0.3465f, 0.138f, 0.1176f, 0.066f, 0.066f, 0.061f };
    const float BloomIntensity = 3.2f;   // the source is a thin line, not HDR, so it needs more gain than UE's 0.675
    GRContext lastGr;
    SKSurface lineSurf;
    readonly SKSurface[] level = new SKSurface[Levels];
    readonly SKImageFilter[] blurs = new SKImageFilter[Levels];
    readonly SKColorFilter[] tints = new SKColorFilter[Levels];
    SKColorFilter tint0;
    int bloomW, bloomH;

    readonly SKPaint corePaint = new() { IsAntialias = true, BlendMode = SKBlendMode.SrcOver };
    readonly SKPaint bloomDrawPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
    readonly SKPaint blurPaint = new() { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
    readonly SKPaint addPaint = new() { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Plus };
    readonly SKPaint blitPaint = new() { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Plus };
    readonly SKPath bloomPath = new();

    static ushort[] BuildIndices()
    {
        var idx = new ushort[Segs * 18];
        int k = 0;
        for (int i = 0; i < Segs; i++)
        {
            int a = i * 4, b = (i + 1) * 4; // 0 outer-left, 1 inner-left, 2 inner-right, 3 outer-right
            for (int p = 0; p < 3; p++)
            {
                int q = p + 1;
                idx[k++] = (ushort)(a + p); idx[k++] = (ushort)(a + q); idx[k++] = (ushort)(b + p);
                idx[k++] = (ushort)(a + q); idx[k++] = (ushort)(b + q); idx[k++] = (ushort)(b + p);
            }
        }
        return idx;
    }

    AudioTap lastTap;
    double playSample;
    bool clockInit;
    float vis;
    float colR = Th.Accent.Red / 255f, colG = Th.Accent.Green / 255f, colB = Th.Accent.Blue / 255f;
    bool colInit;
    int lastRate;
    float lpB0, lpB1, lpB2, lpA1, lpA2;

    public bool Active => vis > 0.002f;

    public void Update(Player player, float dt, bool enabled, SKColor? trackColor)
    {
        if (trackColor.HasValue)
        {
            var tc = trackColor.Value;
            float tr = tc.Red / 255f, tg = tc.Green / 255f, tb = tc.Blue / 255f;
            if (!colInit) { colR = tr; colG = tg; colB = tb; colInit = true; }
            else
            {
                float k = 1f - MathF.Exp(-10f * dt);
                colR += (tr - colR) * k;
                colG += (tg - colG) * k;
                colB += (tb - colB) * k;
            }
        }

        bool playing = enabled && player.Playing;
        var tap = playing ? player.Tap : null;
        if (!ReferenceEquals(tap, lastTap)) { lastTap = tap; clockInit = false; }

        if (playing && tap != null && tap.Written > 0)
        {
            if (tap.Rate != lastRate)
            {
                lastRate = tap.Rate;
                float w0 = 2f * MathF.PI * Math.Clamp(LowPassHz, 1000f, tap.Rate * 0.42f) / tap.Rate;
                float cos = MathF.Cos(w0), alpha = MathF.Sin(w0) / 1.41421356f, a0 = 1f + alpha;
                lpB0 = (1f - cos) * 0.5f / a0; lpB1 = (1f - cos) / a0; lpB2 = lpB0;
                lpA1 = -2f * cos / a0; lpA2 = (1f - alpha) / a0;
            }

            // Phase-locked audio clock: slides smoothly by dt*Rate every 240 Hz frame without jitter.
            double target = tap.TargetSample(player.Latency);
            if (!clockInit || Math.Abs(target - playSample) > tap.Rate * 0.12)
            {
                playSample = target;
                clockInit = true;
            }
            else
            {
                playSample += dt * tap.Rate;
                playSample += (target - playSample) * (1.0 - Math.Exp(-16.0 * dt));
            }

            tap.CopyWindow((long)Math.Round(playSample), raw);

            // Direct zero-smear readout with only a gentle 8 kHz low-pass (removes ultrasonic fuzz while keeping
            // full transient punch, kicks, snares, melodies and true loudness dynamics).
            float x1 = 0, x2 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                float x = raw[i];
                float y = lpB0 * x + lpB1 * x1 + lpB2 * x2 - lpA1 * y1 - lpA2 * y2;
                x2 = x1; x1 = x; y2 = y1; y1 = y;
                if (i >= Warmup)
                    points[i - Warmup] = MathF.Tanh(y * 1.45f);
            }

            vis = Anim.To(vis, 1f, 14f, dt);
        }
        else
        {
            float decay = MathF.Exp(-12f * dt);
            float maxAbs = 0f;
            for (int i = 0; i < Pts; i++)
            {
                points[i] *= decay;
                float a = MathF.Abs(points[i]);
                if (a < 1e-4f) points[i] = 0f;
                else if (a > maxAbs) maxAbs = a;
            }
            vis = Anim.To(vis, 0f, 6.5f, dt);
            if (maxAbs > 0.002f) Anim.Busy = true;
        }
    }

    public void Draw(SKCanvas c, float left, float top, float right, float bottom, GRContext gr)
    {
        if (vis <= 0.002f) return;
        float w = right - left, h = bottom - top;
        if (w < 32 || h < 32) return;

        float centerY = top + h * 0.5f;
        float amp = h * 0.48f; // full canvas height on loud hits
        float inv = 1f / (Pts - 1);
        for (int i = 0; i < Pts; i++)
        {
            px[i] = left + w * (i * inv);
            py[i] = centerY - points[i] * amp;
        }

        byte r = (byte)Math.Clamp(colR * 255f, 0f, 255f);
        byte g = (byte)Math.Clamp(colG * 255f, 0f, 255f);
        byte b = (byte)Math.Clamp(colB * 255f, 0f, 255f);
        var trackCol = new SKColor(r, g, b);

        // 1. Bloom chain (see the fields above).
        EnsureBloom(gr, w, h);
        if (lineSurf != null)
        {
            float sx = bloomW / w, sy = bloomH / h;
            // One path, not DrawPoints: a polygon of points is drawn as 1023 separate capped segments on the GPU.
            bloomPath.Rewind();
            bloomPath.MoveTo((px[0] - left) * sx, (py[0] - top) * sy);
            for (int i = 1; i < Pts; i++) bloomPath.LineTo((px[i] - left) * sx, (py[i] - top) * sy);
            var lc = lineSurf.Canvas;
            lc.Clear(SKColors.Transparent);
            bloomDrawPaint.Color = trackCol;
            bloomDrawPaint.StrokeWidth = 2.2f * sx * 2;
            lc.DrawPath(bloomPath, bloomDrawPaint);

            // Down: each level = the previous one at half size, blurred (one draw).
            SKImage prev = lineSurf.Snapshot();
            for (int k = 0; k < Levels; k++)
            {
                var cv = level[k].Canvas;
                cv.Clear(SKColors.Transparent);
                blurPaint.ImageFilter = blurs[k];
                cv.DrawImage(prev, new SKRect(0, 0, Width(level[k]), Height(level[k])), blurPaint);
                prev.Dispose();
                prev = level[k].Snapshot();
            }
            prev.Dispose();
            blurPaint.ImageFilter = null;
            // Up: add every level, tinted, into the one above it, smallest first; level 0 gets its own tint last.
            for (int k = Levels - 1; k > 0; k--)
            {
                using var small = level[k].Snapshot();
                addPaint.ColorFilter = tints[k];
                level[k - 1].Canvas.DrawImage(small, new SKRect(0, 0, Width(level[k - 1]), Height(level[k - 1])), addPaint);
            }
            addPaint.ColorFilter = null;
            blitPaint.Color = SKColors.White.WithAlpha((byte)Math.Clamp(255f * vis, 0, 255));
            blitPaint.ColorFilter = tint0;
            using var all = level[0].Snapshot();
            c.DrawImage(all, new SKRect(left, top, right, bottom), blitPaint);
        }

        // 2. One crisp 2.5 px core line with 1 px anti-aliased edges, as indexed triangles.
        float sc = Math.Clamp(h / 1080f, 0.9f, 1.3f);
        byte cr = (byte)Math.Clamp((colR + (1f - colR) * 0.38f) * 255f, 0f, 255f);
        byte cg = (byte)Math.Clamp((colG + (1f - colG) * 0.38f) * 255f, 0f, 255f);
        byte cb = (byte)Math.Clamp((colB + (1f - colB) * 0.38f) * 255f, 0f, 255f);
        var core = new SKColor(cr, cg, cb, (byte)Math.Clamp(0.95f * vis * 255f, 0f, 255f));
        EmitCoreLine(1.15f * sc, 2.0f * sc, core);
        using (var cVerts = SKVertices.CreateCopy(SKVertexMode.Triangles, corePos, null, coreCol, CoreIdx))
            c.DrawVertices(cVerts, SKBlendMode.Modulate, corePaint);
    }

    static int Width(SKSurface s) => s.Canvas.DeviceClipBounds.Width;
    static int Height(SKSurface s) => s.Canvas.DeviceClipBounds.Height;

    void EnsureBloom(GRContext gr, float w, float h)
    {
        int bw = Math.Max(64, (int)MathF.Round(w / 2)), bh = Math.Max(36, (int)MathF.Round(h / 2));
        if (ReferenceEquals(gr, lastGr) && bw == bloomW && bh == bloomH && lineSurf != null) return;
        DisposeSurfaces();
        SKSurface Make(int sw, int sh)
        {
            var info = new SKImageInfo(Math.Max(2, sw), Math.Max(2, sh), SKColorType.Rgba8888, SKAlphaType.Premul);
            return gr != null ? SKSurface.Create(gr, false, info) : SKSurface.Create(info);
        }
        lineSurf = Make(bw, bh);
        float total = 0;
        for (int k = 0; k < Levels; k++)
        {
            // Level 0 keeps the line buffer's size; every next level is half of the one before.
            level[k] = Make(bw >> Math.Max(0, k), bh >> Math.Max(0, k));
            // UE's size is a kernel width in percent of the screen. The blur is specified in the source image's
            // pixels (one level up, twice this level's size) and the levels blur on top of each other, so take
            // away what the earlier levels already spread.
            float want = BloomSize[k] / 100f * w / 2f / 2f;           // sigma in line-buffer pixels
            float add = MathF.Sqrt(Math.Max(0.36f * (1 << k) * (1 << k), want * want - total * total));
            total = MathF.Sqrt(total * total + add * add);
            float srcPx = add / (k == 0 ? 1 : 1 << (k - 1));          // in the previous level's pixels
            blurs[k]?.Dispose();
            using (var blur = SKImageFilter.CreateBlur(srcPx, srcPx))
            {
                // Halving a thin line halves its brightness and an 8-bit buffer has no HDR headroom: give it back.
                float g = k == 0 ? 1 : 2;
                using var keep = SKColorFilter.CreateColorMatrix(new float[] { g, 0, 0, 0, 0, 0, g, 0, 0, 0, 0, 0, g, 0, 0, 0, 0, 0, g, 0 });
                blurs[k] = SKImageFilter.CreateColorFilter(keep, blur);
            }
            // Level k reaches the screen through the up-adds of every level above it, so its own step carries the
            // ratio to the previous tint; the absolute scale (tint 0 x intensity) is applied in the final blit.
            float t = k == 0 ? 1 : BloomTint[k] / BloomTint[k - 1];
            tints[k]?.Dispose();
            tints[k] = SKColorFilter.CreateColorMatrix(new float[] { t, 0, 0, 0, 0, 0, t, 0, 0, 0, 0, 0, t, 0, 0, 0, 0, 0, t, 0 });
        }
        float t0 = BloomTint[0] * BloomIntensity;
        tint0?.Dispose();
        tint0 = SKColorFilter.CreateColorMatrix(new float[] { t0, 0, 0, 0, 0, 0, t0, 0, 0, 0, 0, 0, t0, 0, 0, 0, 0, 0, 1, 0 });
        bloomW = bw; bloomH = bh; lastGr = gr;
    }

    void DisposeSurfaces()
    {
        lineSurf?.Dispose(); lineSurf = null;
        for (int k = 0; k < Levels; k++) { level[k]?.Dispose(); level[k] = null; }
    }

    void EmitCoreLine(float innerHw, float outerHw, SKColor solid)
    {
        if (solid != lastCore)
        {
            var edge = solid.WithAlpha(0);
            for (int i = 0; i < Pts; i++) { coreCol[i * 4] = edge; coreCol[i * 4 + 1] = solid; coreCol[i * 4 + 2] = solid; coreCol[i * 4 + 3] = edge; }
            lastCore = solid;
        }
        for (int i = 0; i < Pts; i++)
        {
            int i0 = i > 0 ? i - 1 : 0, i1 = i < Pts - 1 ? i + 1 : Pts - 1;
            float tx = px[i1] - px[i0], ty = py[i1] - py[i0];
            float il = 1f / MathF.Max(1e-5f, MathF.Sqrt(tx * tx + ty * ty));
            float nx = -ty * il, ny = tx * il, x = px[i], y = py[i];
            int v = i * 4;
            corePos[v] = new SKPoint(x - nx * outerHw, y - ny * outerHw);
            corePos[v + 1] = new SKPoint(x - nx * innerHw, y - ny * innerHw);
            corePos[v + 2] = new SKPoint(x + nx * innerHw, y + ny * innerHw);
            corePos[v + 3] = new SKPoint(x + nx * outerHw, y + ny * outerHw);
        }
    }

    public void Dispose() => DisposeSurfaces();
}
