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

    // Preallocated geometry & vertex arrays for the crisp 2.5 px line (zero per-frame managed allocations).
    readonly float[] px = new float[Pts], py = new float[Pts];
    readonly float[] nx = new float[Pts], ny = new float[Pts];
    readonly SKPoint[] corePos = new SKPoint[Segs * 18];
    readonly SKColor[] coreCol = new SKColor[Segs * 18];

    // Downscaled GPU surfaces (~640x360) for 4-pass wide atmospheric Gaussian bloom at locked 240 Hz.
    GRContext lastGr;
    SKSurface bloomSrc, bloomOut;
    int bloomW, bloomH;

    readonly SKPaint corePaint = new() { IsAntialias = true, BlendMode = SKBlendMode.SrcOver };
    readonly SKPaint bloomDrawPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
    readonly SKPaint blurPaint = new() { IsAntialias = true, FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Plus };
    readonly SKPaint blitPaint = new() { IsAntialias = true, FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Plus };

    // 4 progressive blur radii: tight glow -> mid halo -> wide spread -> far atmospheric aura (never blows out).
    readonly SKImageFilter blur1 = SKImageFilter.CreateBlur(2.0f, 2.0f);
    readonly SKImageFilter blur2 = SKImageFilter.CreateBlur(6.5f, 6.5f);
    readonly SKImageFilter blur3 = SKImageFilter.CreateBlur(18.0f, 18.0f);
    readonly SKImageFilter blur4 = SKImageFilter.CreateBlur(40.0f, 40.0f);
    readonly SKPath bloomPath = new();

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

        for (int i = 0; i < Pts; i++)
        {
            int i0 = i > 0 ? i - 1 : 0;
            int i1 = i < Pts - 1 ? i + 1 : Pts - 1;
            float tx = px[i1] - px[i0], ty = py[i1] - py[i0];
            float invL = 1f / MathF.Max(1e-5f, MathF.Sqrt(tx * tx + ty * ty));
            nx[i] = -ty * invL;
            ny[i] = tx * invL;
        }

        byte r = (byte)Math.Clamp(colR * 255f, 0f, 255f);
        byte g = (byte)Math.Clamp(colG * 255f, 0f, 255f);
        byte b = (byte)Math.Clamp(colB * 255f, 0f, 255f);
        var trackCol = new SKColor(r, g, b);

        // 1. 4-pass wide non-clipping Gaussian bloom at ~640x360: spreads far across the background smoothly.
        EnsureBloom(gr, w, h);
        if (bloomSrc != null && bloomOut != null)
        {
            float sx = bloomW / w, sy = bloomH / h;
            bloomPath.Rewind();
            bloomPath.MoveTo((px[0] - left) * sx, (py[0] - top) * sy);
            for (int i = 1; i < Pts; i++)
                bloomPath.LineTo((px[i] - left) * sx, (py[i] - top) * sy);

            var bc = bloomSrc.Canvas;
            bc.Clear(SKColors.Transparent);
            bloomDrawPaint.Color = trackCol;
            bc.DrawPath(bloomPath, bloomDrawPaint);

            var bo = bloomOut.Canvas;
            bo.Clear(SKColors.Transparent);
            using (var srcSnap = bloomSrc.Snapshot())
            {
                blurPaint.ImageFilter = blur1;
                blurPaint.Color = SKColors.White.WithAlpha(92);  // 0.36 tight glow
                bo.DrawImage(srcSnap, 0, 0, blurPaint);

                blurPaint.ImageFilter = blur2;
                blurPaint.Color = SKColors.White.WithAlpha(82);  // 0.32 mid halo
                bo.DrawImage(srcSnap, 0, 0, blurPaint);

                blurPaint.ImageFilter = blur3;
                blurPaint.Color = SKColors.White.WithAlpha(68);  // 0.27 wide spread
                bo.DrawImage(srcSnap, 0, 0, blurPaint);

                blurPaint.ImageFilter = blur4;
                blurPaint.Color = SKColors.White.WithAlpha(44);  // 0.17 far atmospheric aura
                bo.DrawImage(srcSnap, 0, 0, blurPaint);
                blurPaint.ImageFilter = null;
            }

            using var outSnap = bloomOut.Snapshot();
            blitPaint.Color = SKColors.White.WithAlpha((byte)Math.Clamp(255f * vis, 0, 255));
            c.DrawImage(outSnap, new SKRect(left, top, right, bottom), blitPaint);
        }

        // 2. One crisp uniform 2.5 px core line (1024 pts, solid core + 1 px AA edges) drawn cleanly on top.
        float sc = Math.Clamp(h / 1080f, 0.9f, 1.3f);
        byte cr = (byte)Math.Clamp((colR + (1f - colR) * 0.38f) * 255f, 0f, 255f);
        byte cg = (byte)Math.Clamp((colG + (1f - colG) * 0.38f) * 255f, 0f, 255f);
        byte cb = (byte)Math.Clamp((colB + (1f - colB) * 0.38f) * 255f, 0f, 255f);
        var core = new SKColor(cr, cg, cb, (byte)Math.Clamp(0.95f * vis * 255f, 0f, 255f));
        EmitCoreLine(1.15f * sc, 2.0f * sc, core);
        using (var cVerts = SKVertices.CreateCopy(SKVertexMode.Triangles, corePos, coreCol))
            c.DrawVertices(cVerts, SKBlendMode.Modulate, corePaint);
    }

    void EnsureBloom(GRContext gr, float w, float h)
    {
        float scale = MathF.Min(0.30f, 640f / MathF.Max(w, h));
        int bw = Math.Max(160, (int)MathF.Round(w * scale));
        int bh = Math.Max(90, (int)MathF.Round(h * scale));
        bool reset = !ReferenceEquals(gr, lastGr);
        if (reset || bw != bloomW || bh != bloomH || bloomSrc == null)
        {
            bloomSrc?.Dispose(); bloomOut?.Dispose();
            var info = new SKImageInfo(bw, bh, SKColorType.Rgba8888, SKAlphaType.Premul);
            bloomSrc = gr != null ? SKSurface.Create(gr, false, info) : SKSurface.Create(info);
            bloomOut = gr != null ? SKSurface.Create(gr, false, info) : SKSurface.Create(info);
            bloomW = bw; bloomH = bh;
            lastGr = gr;
        }
    }

    void EmitCoreLine(float innerHw, float outerHw, SKColor solid)
    {
        var edge = solid.WithAlpha(0);
        int v = 0;
        for (int i = 0; i < Segs; i++)
        {
            float x0 = px[i], y0 = py[i], n0x = nx[i], n0y = ny[i];
            float x1 = px[i + 1], y1 = py[i + 1], n1x = nx[i + 1], n1y = ny[i + 1];

            var ol0 = new SKPoint(x0 - n0x * outerHw, y0 - n0y * outerHw);
            var il0 = new SKPoint(x0 - n0x * innerHw, y0 - n0y * innerHw);
            var ir0 = new SKPoint(x0 + n0x * innerHw, y0 + n0y * innerHw);
            var or0 = new SKPoint(x0 + n0x * outerHw, y0 + n0y * outerHw);

            var ol1 = new SKPoint(x1 - n1x * outerHw, y1 - n1y * outerHw);
            var il1 = new SKPoint(x1 - n1x * innerHw, y1 - n1y * innerHw);
            var ir1 = new SKPoint(x1 + n1x * innerHw, y1 + n1y * innerHw);
            var or1 = new SKPoint(x1 + n1x * outerHw, y1 + n1y * outerHw);

            corePos[v] = ol0; coreCol[v++] = edge;
            corePos[v] = il0; coreCol[v++] = solid;
            corePos[v] = ol1; coreCol[v++] = edge;
            corePos[v] = il0; coreCol[v++] = solid;
            corePos[v] = il1; coreCol[v++] = solid;
            corePos[v] = ol1; coreCol[v++] = edge;

            corePos[v] = il0; coreCol[v++] = solid;
            corePos[v] = ir0; coreCol[v++] = solid;
            corePos[v] = il1; coreCol[v++] = solid;
            corePos[v] = ir0; coreCol[v++] = solid;
            corePos[v] = ir1; coreCol[v++] = solid;
            corePos[v] = il1; coreCol[v++] = solid;

            corePos[v] = ir0; coreCol[v++] = solid;
            corePos[v] = or0; coreCol[v++] = edge;
            corePos[v] = ir1; coreCol[v++] = solid;
            corePos[v] = or0; coreCol[v++] = edge;
            corePos[v] = or1; coreCol[v++] = edge;
            corePos[v] = ir1; coreCol[v++] = solid;
        }
    }

    public void Dispose()
    {
        bloomSrc?.Dispose();
        bloomOut?.Dispose();
    }
}
