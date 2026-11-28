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
        // Automation state: filters keep their memory across blocks, gains ramp from the last value.
        public Biquad LpL, LpR, HpL, HpR; public float AgL = -1, AgR = -1; public double LpHz, HpHz;
    }

    /// <summary>One RBJ biquad section (transposed direct form II), Butterworth Q.</summary>
    struct Biquad
    {
        float b0, b1, b2, a1, a2, z1, z2;
        public void Set(bool high, double hz, int rate)
        {
            double w = 2 * Math.PI * Math.Clamp(hz, 10, rate * 0.45) / rate, cs = Math.Cos(w), al = Math.Sin(w) / (2 * 0.70710678), a0 = 1 + al;
            double k = high ? (1 + cs) / 2 : (1 - cs) / 2;
            b0 = (float)(k / a0); b1 = (float)((high ? -(1 + cs) : 1 - cs) / a0); b2 = b0;
            a1 = (float)(-2 * cs / a0); a2 = (float)((1 - al) / a0);
        }
        public float Run(float x)
        {
            float y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            return y;
        }
    }

    const int AutoStep = 32;

    /// <summary>Gain, pan and filter automation of one voice for this block, in place on its buffer.</summary>
    void ApplyAuto(Voice v, Node s, int m)
    {
        bool lp = s.Auto[Fx.LowPass] is { Count: > 0 }, hp = s.Auto[Fx.HighPass] is { Count: > 0 };
        bool gn = s.Auto[Fx.Gain] is { Count: > 0 }, pn = s.Auto[Fx.Pan] is { Count: > 0 };
        double len = Math.Max(1e-6, s.Len);
        var b = v.Buf;
        for (int i0 = 0; i0 < m; i0 += AutoStep)
        {
            int n = Math.Min(AutoStep, m - i0);
            double u = (v.A + i0 + n * 0.5 - v.ItemStart) / (double)rate / len;
            if (lp) { double hz = Fx.Hz(s.AutoAt(Fx.LowPass, u)); if (hz != v.LpHz) { v.LpHz = hz; v.LpL.Set(false, hz, rate); v.LpR.Set(false, hz, rate); } }
            if (hp) { double hz = Fx.Hz(s.AutoAt(Fx.HighPass, u)); if (hz != v.HpHz) { v.HpHz = hz; v.HpL.Set(true, hz, rate); v.HpR.Set(true, hz, rate); } }
            float gl = 1, gr = 1;
            if (gn) gl = gr = Fx.GainOf(s.AutoAt(Fx.Gain, (v.A + i0 + n - v.ItemStart) / (double)rate / len));
            if (pn)
            {
                // Equal-power pan, unity in the centre.
                double a = (Math.Clamp(s.AutoAt(Fx.Pan, (v.A + i0 + n - v.ItemStart) / (double)rate / len), -1, 1) + 1) * Math.PI / 4;
                gl *= (float)(Math.Cos(a) * Math.Sqrt(2)); gr *= (float)(Math.Sin(a) * Math.Sqrt(2));
            }
            float l0 = v.AgL < 0 ? gl : v.AgL, r0 = v.AgR < 0 ? gr : v.AgR;
            for (int i = 0; i < n; i++)
            {
                int k = (i0 + i) * 2;
                float x = b[k], y = b[k + 1];
                if (hp) { x = v.HpL.Run(x); y = v.HpR.Run(y); }
                if (lp) { x = v.LpL.Run(x); y = v.LpR.Run(y); }
                float t = (i + 1) / (float)n;
                b[k] = x * (l0 + (gl - l0) * t); b[k + 1] = y * (r0 + (gr - r0) * t);
            }
            v.AgL = gl; v.AgR = gr;
        }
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
    readonly Dictionary<Node, Node> frozen = new();

    static bool SameShape(Node a, Node f)
    {
        if (a.Clip != f.Clip || a.Pos != f.Pos || a.Len != f.Len || a.SrcStart != f.SrcStart || a.Rate != f.Rate || a.KeepPitch != f.KeepPitch
            || a.Semis != f.Semis || a.FadeIn != f.FadeIn || a.FadeOut != f.FadeOut) return false;
        for (int i = 0; i < Fx.Count; i++) if ((a.Auto[i]?.Count ?? 0) != 0 || (f.Auto[i]?.Count ?? 0) != 0) return false; // curves: always fresh
        return true;
    }

    public void Load(Project p)
    {
        // Frozen copies of unchanged nodes are reused, so a project with thousands of nodes reloads cheaply.
        var list = new List<(Node, Node)>(p.Nodes.Count);
        var next = new Dictionary<Node, Node>(p.Nodes.Count);
        foreach (var n in p.Nodes)
        {
            if (!n.Clip.Ready) continue;
            var f = frozen.TryGetValue(n, out var o) && SameShape(n, o) ? o : n.Freeze();
            next[n] = f;
            list.Add((n, f));
        }
        list.Sort((a, b) => a.Item2.Pos.CompareTo(b.Item2.Pos));
        lock (sync)
        {
            frozen.Clear(); foreach (var kv in next) frozen[kv.Key] = kv.Value;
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
        return a.Clip == b.Clip && a.Rate == b.Rate && a.KeepPitch == b.KeepPitch && a.Semis == b.Semis;
    }

    bool Reusable(Voice v, Node f, long itemStart)
    {
        var o = v.F;
        if (!SameSound(o, f)) return false;
        // The right edge and the fades are applied by the mixer, not baked into the chain.
        if (o.Pos == f.Pos && o.SrcStart == f.SrcStart) return true;
        // A trimmed left edge keeps the audio where it was, so a chain that is already running is still right.
        return v.Started && itemStart <= cur && Math.Abs((o.Pos - o.SrcStart / o.Rate) - (f.Pos - f.SrcStart / f.Rate)) < 1e-7;
    }

    /// <summary>Voices exist only for nodes that start within this much of the playhead; the rest wait their turn.</summary>
    long Look => rate * 2L;
    int nextSnap;

    void Rebuild(long frame, bool reuse)
    {
        long was = cur;
        old.Clear(); old.AddRange(voices); voices.Clear();
        nextSnap = snaps.Length;
        for (int si = 0; si < snaps.Length; si++)
        {
            var (live, f) = snaps[si];
            long itemStart = (long)Math.Round(f.Pos * rate), itemEnd = (long)Math.Round((f.Pos + f.Len) * rate);
            if (itemStart >= frame + Look) { nextSnap = si; break; }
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
        bool stretch = s.Semis != 0 || (s.KeepPitch && Math.Abs(s.Rate - 1) >= 1e-4);
        long from = (long)((s.SrcStart + offSec * s.Rate) * cr);
        ISampleProvider c = new ArraySource(s.Clip, from, long.MaxValue / 4);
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
        if (c.WaveFormat.Channels == 1) c = new Stereo(c);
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
        // Finished voices leave; nodes coming up within the look-ahead get theirs.
        for (int i = voices.Count - 1; i >= 0; i--) if (voices[i].End <= cur) voices.RemoveAt(i);
        while (nextSnap < snaps.Length)
        {
            var (live, f) = snaps[nextSnap];
            long itemStart = (long)Math.Round(f.Pos * rate), itemEnd = (long)Math.Round((f.Pos + f.Len) * rate);
            if (itemStart >= cur + n + Look) break;
            nextSnap++;
            if (itemEnd <= cur) continue;
            long vStart = Math.Max(cur, itemStart);
            var v = new Voice { Live = live, F = f, Start = vStart, End = itemEnd, ItemStart = itemStart, Chain = MakeChain(f, (vStart - itemStart) / (double)rate) };
            if (!Offline && vStart > itemStart) v.Ramp = v.RampLeft = ramp;
            Built++;
            voices.Add(v);
        }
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
            if (s.HasAuto) ApplyAuto(v, s, v.M);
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
/// Speed zones: the finished mix runs through SoundTouch, whose tempo follows the zones at the timeline
/// position being fed in, so the playhead moves faster or slower through a zone while the pitch stays.
/// With no zones it passes the mix straight through (no latency, bit-exact).
/// </summary>
sealed class ZoneStretch : ISampleProvider
{
    const int Piece = 256;
    readonly Mixer mix; readonly int rate; readonly object sync = new();
    readonly SoundTouchProcessor st;
    readonly float[] tmp = new float[Piece * 2];
    volatile SpeedZone[] zones;
    bool ended, active; double tempo = 1;
    public WaveFormat WaveFormat => mix.WaveFormat;

    public ZoneStretch(Mixer m, SpeedZone[] z)
    {
        mix = m; rate = m.Rate; zones = z ?? Array.Empty<SpeedZone>();
        st = new SoundTouchProcessor { SampleRate = rate, Channels = 2 };
        active = zones.Length > 0;
    }

    /// <summary>New zone layout (edits while playing). Switching stretching on or off restarts the stretcher.</summary>
    public void SetZones(SpeedZone[] z)
    {
        lock (sync)
        {
            zones = z ?? Array.Empty<SpeedZone>();
            bool on = zones.Length > 0;
            if (on != active) { st.Clear(); active = on; }
        }
    }

    /// <summary>After a seek: drop what is buffered.</summary>
    public void Reset() { lock (sync) { st.Clear(); ended = false; } }

    public double Tempo => tempo;

    /// <summary>Timeline frame of the sample that will be heard next (mixer position minus what SoundTouch holds).</summary>
    public double TimelineFrame
    {
        get
        {
            lock (sync)
            {
                if (!active) return mix.Position;
                return mix.Position - st.UnprocessedSampleCount - st.AvailableSamples * tempo;
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (sync)
        {
            if (!active) return mix.Read(buffer, offset, count);
            int frames = count / 2, done = 0;
            var o = MemoryMarshal.CreateSpan(ref buffer[offset], count);
            while (done < frames)
            {
                int got = st.ReceiveSamples(o.Slice(done * 2), frames - done);
                if (got > 0) { done += got; continue; }
                if (ended) break;
                tempo = Math.Clamp(SpeedZone.Rate(zones, mix.Position / (double)rate), 0.25, 4);
                st.Tempo = tempo;
                int n = mix.Read(tmp, 0, tmp.Length);
                if (n <= 0) { st.Flush(); ended = true; }
                else st.PutSamples(tmp.AsSpan(0, n), n / 2);
            }
            return done * 2;
        }
    }
}
