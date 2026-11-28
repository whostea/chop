using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundTouch;

namespace Chop;

/// <summary>
/// Mixes every node of a project into one stereo stream at the project rate.
/// The same mixer drives live playback and offline export, so what you hear is what you render.
/// Load() copies the structure (positions, rates, fades) on the caller's thread; gains and mute are
/// read live from the nodes and ramped per block, so faders react instantly and without zipper noise.
/// An edit during playback keeps every voice it did not really change; a voice that had to be rebuilt
/// fades in over a few milliseconds while the one it replaces fades out, so nothing clicks.
/// </summary>
sealed class Mixer : ISampleProvider
{
    const int BlockFrames = 4096;

    sealed class Voice
    {
        public Node Live, F;           // the node on the canvas (gain, mute) and its frozen structure
        public ISampleProvider Chain; public long Start, End, ItemStart;
        public readonly float[] Buf = new float[BlockFrames * 2];
        public float LastGain = -1, Out; public long A; public int M;
        public bool Started; public int Ramp, RampLeft, DieLeft;
    }

    readonly object sync = new();
    readonly int rate, ramp;
    Project proj; (Node live, Node f)[] snaps = Array.Empty<(Node, Node)>();
    readonly List<Voice> voices = new(), active = new(), dying = new(), old = new();
    long cur, stamp, loopA = -1, loopB = -1;
    float lastMaster = -1;

    /// <summary>Offline renders run voices of one block in parallel; live playback stays on the audio thread.</summary>
    public bool Offline;
    /// <summary>Optional lock-free sample tap for the live background FFT.</summary>
    public AudioTap Tap;
    public long EndFrame;
    public volatile bool Wrapped;
    public volatile float PeakL, PeakR;
    public WaveFormat WaveFormat { get; }
    public long Position => Interlocked.Read(ref cur);
    public long ReadStamp => Interlocked.Read(ref stamp);
    public int Rate => rate;
    /// <summary>Voices created so far (tests: an edit that changes nothing audible must not add any).</summary>
    public int Built;

    public Mixer(int rate) { this.rate = rate; ramp = Math.Max(32, rate / 125); WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2); }

    /// <summary>Take a snapshot of the project structure; voices that are still valid keep playing untouched.</summary>
    public void Load(Project p)
    {
        var list = new List<(Node, Node)>();
        foreach (var n in p.Nodes)
            if (n.Clip.Ready) list.Add((n, n.Freeze()));
        lock (sync)
        {
            proj = p; snaps = list.ToArray();
            Rebuild(cur, true);
        }
    }

    public void Seek(long frame) { lock (sync) { Rebuild(frame, false); Wrapped = false; } }

    /// <summary>Playback stops at end; with a loop range it wraps from loop end to loop start instead.</summary>
    public void SetRange(double end, double loopStart, double loopEnd)
    {
        lock (sync)
        {
            EndFrame = (long)Math.Round(end * rate);
            bool on = loopEnd > loopStart;
            loopA = on ? (long)Math.Round(loopStart * rate) : -1; loopB = on ? (long)Math.Round(loopEnd * rate) : -1;
        }
    }

    public bool Looping => loopB > loopA;
    public double LoopLen => (loopB - loopA) / (double)rate;
    public double LoopStart => loopA / (double)rate;

    static bool SameSound(Node a, Node b)
    {
        if (a.Clip != b.Clip || a.Rate != b.Rate || a.KeepPitch != b.KeepPitch || a.Semis != b.Semis || a.Curve.Count != b.Curve.Count) return false;
        for (int i = 0; i < a.Curve.Count; i++)
            if (a.Curve[i].U != b.Curve[i].U || a.Curve[i].F != b.Curve[i].F) return false;
        return true;
    }

    bool Reusable(Voice v, Node f, long itemStart)
    {
        var o = v.F;
        if (!SameSound(o, f)) return false;
        // The right edge and the fades are applied by the mixer, not baked into the chain.
        if (o.Pos == f.Pos && o.SrcStart == f.SrcStart) return true;
        // A trimmed left edge keeps the audio where it was, so a chain that is already running is still right.
        return v.Started && !f.HasCurve && itemStart <= cur && Math.Abs((o.Pos - o.SrcStart / o.Rate) - (f.Pos - f.SrcStart / f.Rate)) < 1e-7;
    }

    void Rebuild(long frame, bool reuse)
    {
        long was = cur;
        old.Clear(); old.AddRange(voices); voices.Clear();
        foreach (var (live, f) in snaps)
        {
            long itemStart = (long)Math.Round(f.Pos * rate), itemEnd = (long)Math.Round((f.Pos + f.Len) * rate);
            if (itemEnd <= frame) continue;
            Voice v = null;
            if (reuse)
                for (int i = 0; i < old.Count; i++)
                    if (old[i].Live == live && Reusable(old[i], f, itemStart)) { v = old[i]; old.RemoveAt(i); break; }
            if (v != null) { v.F = f; v.ItemStart = itemStart; v.End = itemEnd; }
            else
            {
                long vStart = Math.Max(frame, itemStart);
                v = new Voice { Live = live, F = f, Start = vStart, End = itemEnd, ItemStart = itemStart, Chain = MakeChain(f, (vStart - itemStart) / (double)rate) };
                // Starting in the middle of a sound: ease in instead of jumping to full level.
                if (!Offline && vStart > itemStart) v.Ramp = v.RampLeft = ramp;
                Built++;
            }
            voices.Add(v);
        }
        if (!Offline)
            foreach (var o in old)
                if (o.Started && o.Out > 1e-5f && o.End > was && dying.Count < 48) { o.DieLeft = ramp; dying.Add(o); }
        old.Clear();
        cur = frame;
    }

    /// <summary>Source → rate/pitch → project rate → stereo, starting offSec into the node.</summary>
    ISampleProvider MakeChain(Node s, double offSec)
    {
        int cr = s.Clip.Rate;
        bool stretch = s.Semis != 0 || (s.KeepPitch && (s.HasCurve || Math.Abs(s.Rate - 1) >= 1e-4));
        if (s.HasCurve && !stretch) return new Varispeed(s, offSec, rate);
        ISampleProvider c;
        if (s.HasCurve)
        {
            c = new VarStretch(s, offSec);
            if (cr != rate) c = new WdlResamplingSampleProvider(c, rate);
        }
        else
        {
            long from = (long)((s.SrcStart + offSec * s.Rate) * cr);
            c = new ArraySource(s.Clip, from, long.MaxValue / 4);
            if (stretch)
            {
                c = new StretchProvider(c, s.Rate, s.KeepPitch, s.Semis);
                if (cr != rate) c = new WdlResamplingSampleProvider(c, rate);
            }
            else
            {
                // Plain speed change (nightcore): play the same samples faster by resampling once.
                int eff = (int)Math.Round(cr * s.Rate);
                if (eff != rate) c = new WdlResamplingSampleProvider(new RateOverride(c, eff), rate);
            }
        }
        if (s.Clip.Channels == 1) c = new Stereo(c);
        return c;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        // The buffer may be a byte[] aliased as float[] (NAudio WaveBuffer), so only touch it through a span.
        var o = MemoryMarshal.CreateSpan(ref buffer[offset], count);
        int frames = count / 2, done = 0;
        float pl = 0, pr = 0;
        lock (sync)
        {
            while (done < frames)
            {
                bool hasLoop = loopB > loopA;
                // Blocks are clamped to the loop end, so the position lands on it exactly.
                if (hasLoop && cur == loopB) { Rebuild(loopA, false); Wrapped = true; continue; }
                long limit = hasLoop && cur < loopB ? loopB : EndFrame;
                if (cur >= limit) break;
                int n = (int)Math.Min(Math.Min(frames - done, limit - cur), BlockFrames);
                var block = o.Slice(done * 2, n * 2);
                block.Clear();
                MixBlock(block, n, ref pl, ref pr);
                cur += n; done += n;
            }
            Interlocked.Exchange(ref stamp, Stopwatch.GetTimestamp());
            Tap?.Commit();
        }
        PeakL = Math.Max(PeakL, pl); PeakR = Math.Max(PeakR, pr);
        return done * 2;
    }

    static void Fill(Voice v)
    {
        int want = v.M * 2, got = 0;
        // Always pull from the chain, even when muted, so the voice stays in sync.
        while (got < want) { int r = v.Chain.Read(v.Buf, got, want - got); if (r <= 0) break; got += r; }
        Array.Clear(v.Buf, got, want - got);
    }

    static void AddScaled(Span<float> dst, ReadOnlySpan<float> src, float g)
    {
        int i = 0, w = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated)
        {
            var vg = new Vector<float>(g);
            for (; i <= src.Length - w; i += w)
                (new Vector<float>(dst.Slice(i)) + new Vector<float>(src.Slice(i)) * vg).CopyTo(dst.Slice(i));
        }
        for (; i < src.Length; i++) dst[i] += src[i] * g;
    }

    void MixBlock(Span<float> o, int n, ref float pl, ref float pr)
    {
        active.Clear();
        foreach (var v in voices)
        {
            if (v.End <= cur || v.Start >= cur + n) continue;
            v.A = Math.Max(cur, v.Start);
            v.M = (int)(Math.Min(cur + n, v.End) - v.A);
            v.Started = true;
            active.Add(v);
        }
        if (Offline && active.Count > 1) Parallel.ForEach(active, Fill);
        else foreach (var v in active) Fill(v);

        foreach (var v in active)
        {
            var s = v.F;
            float g1 = v.Live.Mute ? 0 : Db.Gain(v.Live.GainDb), g0 = v.LastGain < 0 ? g1 : v.LastGain;
            v.LastGain = g1;
            int m = v.M, oi = (int)(v.A - cur) * 2;
            long fadeInEnd = v.ItemStart + (long)(s.FadeIn * rate), fadeOutStart = v.End - (long)(s.FadeOut * rate);
            bool plain = g0 == g1 && v.RampLeft == 0 && v.A >= fadeInEnd && v.A + m <= fadeOutStart;
            if (plain)
            {
                if (g1 != 0) AddScaled(o.Slice(oi, m * 2), v.Buf.AsSpan(0, m * 2), g1);
                v.Out = g1;
                continue;
            }
            float step = (g1 - g0) / m, f = 0;
            int r0 = v.Ramp - v.RampLeft;
            for (int i = 0; i < m; i++)
            {
                double tt = (v.A + i - v.ItemStart) / (double)rate, rem = s.Len - tt;
                f = g0 + step * i;
                if (tt < s.FadeIn) f *= (float)(tt / s.FadeIn);
                if (rem < s.FadeOut) f *= (float)Math.Max(0, rem / s.FadeOut);
                if (r0 + i < v.Ramp) f *= (r0 + i) / (float)v.Ramp;
                o[oi + i * 2] += v.Buf[i * 2] * f;
                o[oi + i * 2 + 1] += v.Buf[i * 2 + 1] * f;
            }
            v.RampLeft = Math.Max(0, v.RampLeft - m);
            v.Out = f;
        }

        // Voices replaced by an edit or a seek: let them ring out for a few milliseconds.
        for (int k = dying.Count - 1; k >= 0; k--)
        {
            var d = dying[k];
            int m = Math.Min(n, d.DieLeft);
            d.M = m; Fill(d);
            for (int i = 0; i < m; i++)
            {
                float f = d.Out * (d.DieLeft - i) / ramp;
                o[i * 2] += d.Buf[i * 2] * f;
                o[i * 2 + 1] += d.Buf[i * 2 + 1] * f;
            }
            d.DieLeft -= m;
            if (d.DieLeft <= 0) dying.RemoveAt(k);
        }

        float m1 = Db.Gain(proj.MasterDb), m0 = lastMaster < 0 ? m1 : lastMaster;
        lastMaster = m1;
        float ms = (m1 - m0) / n;
        for (int i = 0; i < n; i++)
        {
            float g = m0 + ms * i;
            float l = o[i * 2] *= g, r = o[i * 2 + 1] *= g;
            l = Math.Abs(l); r = Math.Abs(r);
            if (l > pl) pl = l; if (r > pr) pr = r;
        }
        Tap?.Write(o, n);
    }
}

/// <summary>
/// A node with a speed curve, pitch following the speed (a turntable changing tempo). Reads the clip
/// directly with cubic interpolation at a position that follows the curve exactly, and outputs stereo
/// at the project rate. Never ends on its own: the mixer cuts it at the node's end.
/// </summary>
sealed class Varispeed : ISampleProvider
{
    const int Chunk = 64;
    readonly Node n; readonly Clip c; readonly int rate; long outPos;
    public WaveFormat WaveFormat { get; }

    public Varispeed(Node node, double offSec, int rate)
    {
        n = node; c = node.Clip; this.rate = rate; outPos = (long)Math.Round(offSec * rate);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
    }

    static float Tap(float[] d, int ch, int k, long lim, double p)
    {
        long i = (long)Math.Floor(p);
        if (i < -1 || i >= lim) return 0;
        float t = (float)(p - i);
        float At(long j) => j < 0 || j >= lim ? 0 : d[j * ch + k];
        float a = At(i - 1), b = At(i), cc = At(i + 1), e = At(i + 2);
        // Catmull-Rom
        return b + 0.5f * t * (cc - a + t * (2 * a - 5 * b + 4 * cc - e + t * (3 * (b - cc) + e - a)));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2, done = 0, ch = c.Channels, cr = c.Rate;
        var d = c.Data;
        if (d == null) { Array.Clear(buffer, offset, count); return count; }
        long lim = d.Length / ch;
        while (done < frames)
        {
            int m = Math.Min(Chunk, frames - done);
            double p0 = n.SrcAt(outPos / (double)rate) * cr, p1 = n.SrcAt((outPos + m) / (double)rate) * cr, step = (p1 - p0) / m;
            // Faster than the source: average two taps so the top octave folds back less.
            double spread = step > 1.15 ? step / 4 : 0;
            for (int i = 0; i < m; i++)
            {
                double p = p0 + step * i;
                int bi = offset + (done + i) * 2;
                if (spread > 0)
                {
                    float l = 0.5f * (Tap(d, ch, 0, lim, p - spread) + Tap(d, ch, 0, lim, p + spread));
                    buffer[bi] = l;
                    buffer[bi + 1] = ch == 1 ? l : 0.5f * (Tap(d, ch, 1, lim, p - spread) + Tap(d, ch, 1, lim, p + spread));
                }
                else
                {
                    float l = Tap(d, ch, 0, lim, p);
                    buffer[bi] = l;
                    buffer[bi + 1] = ch == 1 ? l : Tap(d, ch, 1, lim, p);
                }
            }
            outPos += m; done += m;
        }
        return frames * 2;
    }
}

/// <summary>
/// A node with a speed curve and "keep pitch" (or a semitone shift): SoundTouch is fed small pieces
/// of the source and its tempo follows the curve as the pieces go in. Output is at the clip's rate.
/// </summary>
sealed class VarStretch : ISampleProvider
{
    const int Piece = 256;
    readonly Node n; readonly Clip c; readonly SoundTouchProcessor st; readonly int ch;
    readonly float[] tmp; long pos; double u;
    public WaveFormat WaveFormat { get; }

    public VarStretch(Node node, double offSec)
    {
        n = node; c = node.Clip; ch = c.Channels; u = offSec;
        pos = (long)(node.SrcAt(offSec) * c.Rate);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(c.Rate, ch);
        st = new SoundTouchProcessor { SampleRate = c.Rate, Channels = ch };
        if (node.Semis != 0) st.PitchSemiTones = node.Semis;
        tmp = new float[Piece * ch];
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / ch, done = 0;
        while (done < frames)
        {
            int got = st.ReceiveSamples(buffer.AsSpan(offset + done * ch), frames - done);
            if (got > 0) { done += got; continue; }
            double r = Math.Clamp(n.RateAt(u), 0.1, 8);
            if (n.KeepPitch) st.Tempo = r; else st.Rate = r;
            var d = c.Data;
            long lim = d == null ? 0 : d.Length / ch;
            long a = Math.Clamp(pos, 0, lim), b = Math.Clamp(pos + Piece, 0, lim);
            Array.Clear(tmp);
            if (b > a) d.AsSpan((int)(a * ch), (int)(b - a) * ch).CopyTo(tmp.AsSpan((int)(a - pos) * ch));
            st.PutSamples(tmp.AsSpan(), Piece);
            pos += Piece;
            u += Piece / (double)c.Rate / r;
        }
        return frames * ch;
    }
}
