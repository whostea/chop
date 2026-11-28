using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Silk.NET.OpenAL;

namespace Chop;

/// <summary>
/// Mixes every node of a project into one stereo stream at the project rate.
/// The same mixer drives live playback and offline export, so what you hear is what you render.
/// Load() copies the structure (positions, rates, fades) on the caller's thread; gains and mute are
/// read live from the nodes and ramped per block, so faders react instantly and without zipper noise.
/// </summary>
sealed class Mixer : ISampleProvider
{
    const int BlockFrames = 4096;

    sealed class Snap
    {
        public Node Node; public Clip Clip;
        public double Pos, Len, SrcStart, Rate, FadeIn, FadeOut; public bool Keep; public int Semis;
    }

    sealed class Voice
    {
        public Snap S; public ISampleProvider Chain; public long Start, End, ItemStart;
        public readonly float[] Buf = new float[BlockFrames * 2];
        public float LastGain = -1; public long A; public int M;
    }

    readonly object sync = new();
    readonly int rate;
    Project proj; Snap[] snaps = Array.Empty<Snap>();
    readonly List<Voice> voices = new(), active = new();
    long cur, stamp, loopA = -1, loopB = -1;
    float lastMaster = -1;

    /// <summary>Offline renders run voices of one block in parallel; live playback stays on the audio thread.</summary>
    public bool Offline;
    public long EndFrame;
    public volatile bool Wrapped;
    public volatile float PeakL, PeakR;
    public WaveFormat WaveFormat { get; }
    public long Position => Interlocked.Read(ref cur);
    public long ReadStamp => Interlocked.Read(ref stamp);
    public int Rate => rate;

    public Mixer(int rate) { this.rate = rate; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2); }

    /// <summary>Take a snapshot of the project structure and rebuild voices at the current position.</summary>
    public void Load(Project p)
    {
        var list = new List<Snap>();
        foreach (var n in p.Nodes)
            if (n.Clip.Ready)
                list.Add(new Snap { Node = n, Clip = n.Clip, Pos = n.Pos, Len = n.Len, SrcStart = n.SrcStart, Rate = n.Rate, FadeIn = n.FadeIn, FadeOut = n.FadeOut, Keep = n.KeepPitch, Semis = n.Semis });
        lock (sync)
        {
            proj = p; snaps = list.ToArray();
            SeekLocked(cur);
        }
    }

    public void Seek(long frame) { lock (sync) { SeekLocked(frame); Wrapped = false; } }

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

    void SeekLocked(long frame)
    {
        cur = frame;
        voices.Clear();
        foreach (var s in snaps)
        {
            long itemStart = (long)Math.Round(s.Pos * rate), itemEnd = (long)Math.Round((s.Pos + s.Len) * rate);
            if (itemEnd <= frame) continue;
            long vStart = Math.Max(frame, itemStart);
            voices.Add(new Voice { S = s, Start = vStart, End = itemEnd, ItemStart = itemStart, Chain = MakeChain(s, (vStart - itemStart) / (double)rate) });
        }
    }

    /// <summary>Source → rate/pitch → project rate → stereo, starting offSec into the node.</summary>
    ISampleProvider MakeChain(Snap s, double offSec)
    {
        int cr = s.Clip.Rate;
        long from = (long)((s.SrcStart + offSec * s.Rate) * cr);
        long to = (long)Math.Ceiling((s.SrcStart + s.Len * s.Rate) * cr);
        ISampleProvider c = new ArraySource(s.Clip, from, Math.Max(from, to));
        bool unity = Math.Abs(s.Rate - 1) < 1e-4;
        if (s.Semis != 0 || (s.Keep && !unity))
        {
            c = new StretchProvider(c, s.Rate, s.Keep, s.Semis);
            if (cr != rate) c = new WdlResamplingSampleProvider(c, rate);
        }
        else
        {
            // Plain speed change (nightcore): play the same samples faster by resampling once.
            int eff = (int)Math.Round(cr * s.Rate);
            if (eff != rate) c = new WdlResamplingSampleProvider(new RateOverride(c, eff), rate);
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
                if (hasLoop && cur == loopB) { SeekLocked(loopA); Wrapped = true; continue; }
                long limit = hasLoop && cur < loopB ? loopB : EndFrame;
                if (cur >= limit) break;
                int n = (int)Math.Min(Math.Min(frames - done, limit - cur), BlockFrames);
                var block = o.Slice(done * 2, n * 2);
                block.Clear();
                MixBlock(block, n, ref pl, ref pr);
                cur += n; done += n;
            }
            Interlocked.Exchange(ref stamp, Stopwatch.GetTimestamp());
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
            active.Add(v);
        }
        if (Offline && active.Count > 1) Parallel.ForEach(active, Fill);
        else foreach (var v in active) Fill(v);

        foreach (var v in active)
        {
            var s = v.S;
            float g1 = s.Node.Mute ? 0 : Db.Gain(s.Node.GainDb), g0 = v.LastGain < 0 ? g1 : v.LastGain;
            v.LastGain = g1;
            int m = v.M, oi = (int)(v.A - cur) * 2;
            long fadeInEnd = v.ItemStart + (long)(s.FadeIn * rate), fadeOutStart = v.End - (long)(s.FadeOut * rate);
            bool plain = g0 == g1 && v.A >= fadeInEnd && v.A + m <= fadeOutStart;
            if (plain)
            {
                if (g1 != 0) AddScaled(o.Slice(oi, m * 2), v.Buf.AsSpan(0, m * 2), g1);
                continue;
            }
            float step = (g1 - g0) / m;
            for (int i = 0; i < m; i++)
            {
                double tt = (v.A + i - v.ItemStart) / (double)rate, rem = s.Len - tt;
                float f = g0 + step * i;
                if (tt < s.FadeIn) f *= (float)(tt / s.FadeIn);
                if (rem < s.FadeOut) f *= (float)Math.Max(0, rem / s.FadeOut);
                o[oi + i * 2] += v.Buf[i * 2] * f;
                o[oi + i * 2 + 1] += v.Buf[i * 2 + 1] * f;
            }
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
    }
}

/// <summary>Gain + cancellation on top of an offline mix.</summary>
sealed class Guard : ISampleProvider
{
    readonly ISampleProvider src; readonly float gain; readonly CancellationToken ct;
    public WaveFormat WaveFormat => src.WaveFormat;
    public Guard(ISampleProvider s, float gain, CancellationToken ct) { src = s; this.gain = gain; this.ct = ct; }
    public int Read(float[] buffer, int offset, int count)
    {
        ct.ThrowIfCancellationRequested();
        int n = src.Read(buffer, offset, count);
        if (gain != 1f && n > 0)
        {
            var o = MemoryMarshal.CreateSpan(ref buffer[offset], n);
            for (int i = 0; i < n; i++) o[i] *= gain;
        }
        return n;
    }
}

static class Export
{
    /// <summary>
    /// Snapshot the project for the range [a, b) seconds on the caller's thread.
    /// The returned job renders to a file on any thread and returns how many seconds it took.
    /// </summary>
    public static Func<string, CancellationToken, double> Prepare(Project p, double a, double b, bool normalize)
    {
        Mixer Make()
        {
            var m = new Mixer(p.Rate) { Offline = true };
            m.Load(p);
            m.SetRange(b, -1, -1);
            m.Seek((long)Math.Round(a * p.Rate));
            return m;
        }
        var probe = normalize ? Make() : null;
        var mix = Make();
        return (path, ct) =>
        {
            var sw = Stopwatch.StartNew();
            float gain = 1;
            if (probe != null)
            {
                // First pass only measures the peak; nothing is kept in memory.
                var buf = new float[1 << 15];
                while (probe.Read(buf, 0, buf.Length) > 0) ct.ThrowIfCancellationRequested();
                float peak = Math.Max(probe.PeakL, probe.PeakR);
                if (peak > 1e-6f) gain = 0.966f / peak;
            }
            try { Writer.Save(path, new Guard(mix, gain, ct)); }
            catch { try { File.Delete(path); } catch { } throw; }
            return sw.Elapsed.TotalSeconds;
        };
    }
}

// ---------- audio outputs ----------

interface IAudioOut : IDisposable
{
    string Name { get; }
    double Latency { get; }
    /// <summary>True once the source returned no more samples and everything queued has been played.</summary>
    bool Ended { get; }
    void Start(ISampleProvider src);
}

/// <summary>Windows: WASAPI shared mode, driven by the audio engine's own events.</summary>
sealed class WasapiBackend : IAudioOut
{
    WasapiOut wo; volatile bool ended;
    public string Name => "wasapi";
    public double Latency => 0.085;
    public bool Ended => ended;

    public void Start(ISampleProvider src)
    {
        wo = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 60);
        wo.PlaybackStopped += (_, _) => ended = true;
        wo.Init(new SampleToWaveProvider(src));
        wo.Play();
    }

    public void Dispose() { try { wo?.Stop(); wo?.Dispose(); } catch { } wo = null; }
}

/// <summary>Linux / macOS (and optional on Windows): OpenAL Soft with a small queue of streaming buffers.</summary>
sealed unsafe class OpenAlBackend : IAudioOut
{
    const int Frames = 1024, Count = 4;
    Thread thread; volatile bool stop, ended;
    public string Name => "openal";
    public double Latency => Frames * Count / 48000.0 + 0.02;
    public bool Ended => ended;

    public void Start(ISampleProvider src)
    {
        // Open the device on the caller's thread so a missing library fails here and the next backend is tried.
        var alc = ALContext.GetApi(true);
        var al = AL.GetApi(true);
        var dev = alc.OpenDevice("");
        if (dev == null) throw new Exception("no OpenAL device");
        var ctx = alc.CreateContext(dev, null);
        alc.MakeContextCurrent(ctx);
        int rate = src.WaveFormat.SampleRate;
        thread = new Thread(() =>
        {
            uint source = al.GenSource();
            var bufs = new uint[Count];
            for (int i = 0; i < Count; i++) bufs[i] = al.GenBuffer();
            var f = new float[Frames * 2]; var pcm = new short[Frames * 2];
            bool drained = false;
            bool Feed(uint b)
            {
                int n = src.Read(f, 0, f.Length);
                if (n <= 0) return false;
                for (int i = 0; i < n; i++) pcm[i] = (short)(Math.Clamp(f[i], -1f, 1f) * 32767f);
                fixed (short* p = pcm) al.BufferData(b, BufferFormat.Stereo16, p, n * 2, rate);
                al.SourceQueueBuffers(source, 1, &b);
                return true;
            }
            foreach (uint b in bufs) if (!Feed(b)) { drained = true; break; }
            al.SourcePlay(source);
            while (!stop)
            {
                al.GetSourceProperty(source, GetSourceInteger.BuffersProcessed, out int processed);
                while (processed-- > 0 && !drained)
                {
                    uint b = 0;
                    al.SourceUnqueueBuffers(source, 1, &b);
                    if (!Feed(b)) drained = true;
                }
                al.GetSourceProperty(source, GetSourceInteger.SourceState, out int state);
                if (state != (int)SourceState.Playing)
                {
                    if (drained) break;
                    al.SourcePlay(source); // underrun: restart
                }
                Thread.Sleep(3);
            }
            al.SourceStop(source);
            al.DeleteSource(source);
            foreach (uint b in bufs) al.DeleteBuffer(b);
            alc.MakeContextCurrent(null);
            alc.DestroyContext(ctx);
            alc.CloseDevice(dev);
            ended = true;
        }) { IsBackground = true, Name = "openal", Priority = ThreadPriority.AboveNormal };
        thread.Start();
    }

    public void Dispose() { stop = true; thread?.Join(500); }
}

/// <summary>No device: pulls the mix in real time and throws it away, so the playhead still moves.</summary>
sealed class NullBackend : IAudioOut
{
    Thread thread; volatile bool stop, ended;
    public string Name => "none";
    public double Latency => 0;
    public bool Ended => ended;

    public void Start(ISampleProvider src)
    {
        thread = new Thread(() =>
        {
            int rate = src.WaveFormat.SampleRate;
            var buf = new float[960]; var sw = Stopwatch.StartNew(); long done = 0;
            while (!stop)
            {
                long due = (long)(sw.Elapsed.TotalSeconds * rate);
                while (done < due) { int n = src.Read(buf, 0, buf.Length); if (n <= 0) { ended = true; return; } done += n / 2; }
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        thread.Start();
    }

    public void Dispose() { stop = true; thread?.Join(300); }
}

/// <summary>Monitoring volume: applied to what you hear, never to exports.</summary>
sealed class Monitor : ISampleProvider
{
    readonly ISampleProvider src; float last = -1;
    public volatile float Gain = 1;
    public WaveFormat WaveFormat => src.WaveFormat;
    public Monitor(ISampleProvider s) { src = s; }
    public int Read(float[] buffer, int offset, int count)
    {
        int n = src.Read(buffer, offset, count);
        if (n <= 0) return n;
        var o = MemoryMarshal.CreateSpan(ref buffer[offset], n);
        float g1 = Gain, g0 = last < 0 ? g1 : last; last = g1;
        if (g0 == 1 && g1 == 1) return n;
        float step = (g1 - g0) / (n / 2);
        for (int i = 0; i < n; i += 2) { float g = g0 + step * (i / 2); o[i] *= g; o[i + 1] *= g; }
        return n;
    }
}

/// <summary>Live playback of the project mix.</summary>
sealed class Player : IDisposable
{
    IAudioOut output; Mixer mix; Monitor mon; double from, last;
    public string Backend = "";
    public float MonitorGain = 1;
    /// <summary>Force a backend: "wasapi", "openal" or "none" (tests).</summary>
    public string Prefer = Environment.GetEnvironmentVariable("CHOP_AUDIO");

    public bool Playing => output != null && !output.Ended;
    public float PeakL => mix?.PeakL ?? 0;
    public float PeakR => mix?.PeakR ?? 0;
    public void ResetPeaks() { if (mix != null) { mix.PeakL = 0; mix.PeakR = 0; } }

    public void Play(Project p, double fromSec, double end, double loopA, double loopB)
    {
        Stop();
        mix = new Mixer(p.Rate);
        mix.Load(p);
        mix.SetRange(end, loopA, loopB);
        mix.Seek((long)Math.Round(fromSec * p.Rate));
        from = fromSec; last = 0;
        mon = new Monitor(mix) { Gain = MonitorGain };
        var tries = new List<Func<IAudioOut>>();
        if (Prefer == "none") tries.Add(() => new NullBackend());
        if (Prefer == "openal") tries.Add(() => new OpenAlBackend());
        if (OperatingSystem.IsWindows()) tries.Add(() => new WasapiBackend());
        tries.Add(() => new OpenAlBackend());
        tries.Add(() => new NullBackend());
        foreach (var t in tries)
        {
            IAudioOut o = null;
            try { o = t(); o.Start(mon); output = o; Backend = o.Name; return; }
            catch { try { o?.Dispose(); } catch { } }
        }
    }

    public void SetMonitor(float g) { MonitorGain = g; if (mon != null) mon.Gain = g; }
    /// <summary>The project structure changed while playing.</summary>
    public void Reload(Project p) { if (Playing) mix.Load(p); }
    public void SetRange(double end, double loopA, double loopB) { if (Playing) mix.SetRange(end, loopA, loopB); }
    public void Seek(double sec) { if (Playing) { mix.Seek((long)Math.Round(sec * mix.Rate)); from = sec; last = 0; } }

    public void Stop()
    {
        var o = output; output = null;
        o?.Dispose();
    }

    /// <summary>
    /// Timeline second currently audible. The mixer position only moves once per audio buffer, so it is
    /// extrapolated with a clock in between to keep the playhead smooth.
    /// </summary>
    public double Pos
    {
        get
        {
            if (mix == null) return 0;
            long c = mix.Position;
            double since = Math.Min(0.25, (Stopwatch.GetTimestamp() - mix.ReadStamp) / (double)Stopwatch.Frequency);
            double p = Math.Min(c, c + (since - output?.Latency ?? 0) * mix.Rate) / mix.Rate;
            if (mix.Looping && mix.Wrapped) { if (p < mix.LoopStart) p += mix.LoopLen; return p; }
            p = Math.Max(p, from);
            if (p < last && last - p < 0.15) p = last; // swallow tiny backward steps from bursty stretchers
            last = p;
            return p;
        }
    }

    public void Dispose() => Stop();
}
