using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Chop;

/// <summary>
/// Mixes all items of a project into one stereo stream at the project rate.
/// Used for both live playback and offline export, so what you hear is what you render.
/// Load() copies the structure (positions, rates, fades) on the UI thread; gains, mute and solo
/// are read live from the model so faders react without rebuilding anything.
/// </summary>
sealed class Mixer : ISampleProvider
{
    sealed class Snap
    {
        public Item Item; public Track Track; public Clip Clip;
        public double Pos, Len, SrcStart, Rate, FadeIn, FadeOut; public bool Keep; public int Semis;
    }

    sealed class Voice { public Snap S; public ISampleProvider Chain; public long Start, End, ItemStart; }

    readonly object sync = new();
    readonly int rate;
    Project proj; Snap[] snaps = Array.Empty<Snap>(); Track[] tracks = Array.Empty<Track>();
    readonly List<Voice> voices = new();
    readonly float[] tmp = new float[8192];
    long cur, stamp, loopA = -1, loopB = -1;

    public long EndFrame;
    public volatile bool Wrapped;
    public WaveFormat WaveFormat { get; }
    public long Position => Interlocked.Read(ref cur);
    public long ReadStamp => Interlocked.Read(ref stamp);
    public int Rate => rate;

    public Mixer(int rate) { this.rate = rate; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2); }

    /// <summary>UI thread: take a snapshot of the project structure and rebuild voices at the current position.</summary>
    public void Load(Project p)
    {
        var list = new List<Snap>();
        foreach (var tr in p.Tracks)
            foreach (var it in tr.Items)
                list.Add(new Snap { Item = it, Track = tr, Clip = it.Clip, Pos = it.Pos, Len = it.Len, SrcStart = it.SrcStart, Rate = it.Rate, FadeIn = it.FadeIn, FadeOut = it.FadeOut, Keep = it.KeepPitch, Semis = it.Semis });
        lock (sync)
        {
            proj = p; snaps = list.ToArray(); tracks = p.Tracks.ToArray();
            EndFrame = (long)Math.Round(p.End * rate);
            SeekLocked(cur);
        }
    }

    public void Seek(long frame) { lock (sync) { SeekLocked(frame); Wrapped = false; } }

    public void SetLoop(double a, double b)
    {
        lock (sync) { loopA = b > a ? (long)Math.Round(a * rate) : -1; loopB = b > a ? (long)Math.Round(b * rate) : -1; }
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

    /// <summary>Source → rate/pitch → project rate → stereo, starting offSec into the item.</summary>
    ISampleProvider MakeChain(Snap s, double offSec)
    {
        int cr = s.Clip.Rate;
        long from = (long)(s.SrcStart + offSec * s.Rate * cr);
        long to = (long)Math.Ceiling(s.SrcStart + s.Len * s.Rate * cr);
        ISampleProvider c = new ArraySource(s.Clip, from, Math.Max(from, to), from);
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
        if (s.Clip.Channels == 1) c = new MonoToStereoSampleProvider(c);
        return c;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0) return 0;
        // The buffer may be a byte[] aliased as float[] (NAudio WaveBuffer), so only touch it through a span.
        var o = MemoryMarshal.CreateSpan(ref buffer[offset], count);
        int frames = count / 2, done = 0;
        lock (sync)
        {
            while (done < frames)
            {
                bool hasLoop = loopB > loopA;
                // Blocks are clamped to the loop end, so the position lands on it exactly.
                if (hasLoop && cur == loopB) { SeekLocked(loopA); Wrapped = true; continue; }
                long limit = hasLoop && cur < loopB ? loopB : EndFrame;
                if (cur >= limit) break;
                int n = (int)Math.Min(Math.Min(frames - done, limit - cur), tmp.Length / 2);
                var block = o.Slice(done * 2, n * 2);
                block.Clear();
                MixBlock(block, n);
                cur += n; done += n;
            }
            Interlocked.Exchange(ref stamp, Stopwatch.GetTimestamp());
        }
        return done * 2;
    }

    void MixBlock(Span<float> o, int n)
    {
        bool anySolo = false;
        foreach (var t in tracks) if (t.Solo) { anySolo = true; break; }
        float master = Db.Gain(proj.MasterDb);
        foreach (var v in voices)
        {
            if (v.End <= cur || v.Start >= cur + n) continue;
            long a = Math.Max(cur, v.Start), b = Math.Min(cur + n, v.End);
            int m = (int)(b - a), want = m * 2, got = 0;
            // Always pull from the chain, even when muted, so the voice stays in sync.
            while (got < want) { int r = v.Chain.Read(tmp, got, want - got); if (r <= 0) break; got += r; }
            Array.Clear(tmp, got, want - got);
            var s = v.S;
            bool audible = !s.Track.Mute && (!anySolo || s.Track.Solo);
            if (!audible) continue;
            float g = Db.Gain(s.Item.GainDb) * Db.Gain(s.Track.VolDb) * master;
            if (g == 0) continue;
            int oi = (int)(a - cur) * 2;
            for (int i = 0; i < m; i++)
            {
                double tt = (a + i - v.ItemStart) / (double)rate, rem = s.Len - tt;
                float f = g;
                if (tt < s.FadeIn) f *= (float)(tt / s.FadeIn);
                if (rem < s.FadeOut) f *= (float)Math.Max(0, rem / s.FadeOut);
                o[oi + i * 2] += tmp[i * 2] * f;
                o[oi + i * 2 + 1] += tmp[i * 2 + 1] * f;
            }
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
    /// UI thread: snapshot the project for the range [a, b) seconds.
    /// The returned job renders to a file and may run on any thread.
    /// </summary>
    public static Action<string, CancellationToken> Prepare(Project p, double a, double b, bool normalize)
    {
        Mixer Make()
        {
            var m = new Mixer(p.Rate);
            m.Load(p);
            m.EndFrame = (long)Math.Round(b * p.Rate);
            m.Seek((long)Math.Round(a * p.Rate));
            return m;
        }
        var probe = normalize ? Make() : null;
        var mix = Make();
        return (path, ct) =>
        {
            float gain = 1;
            if (probe != null)
            {
                // First pass only measures the peak; nothing is kept in memory.
                var buf = new float[1 << 15]; float peak = 0; int n;
                while ((n = probe.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int i = 0; i < n; i++) { float v = Math.Abs(buf[i]); if (v > peak) peak = v; }
                }
                if (peak > 1e-6f) gain = 0.966f / peak;
            }
            try { Writer.Save(path, new Guard(mix, gain, ct)); }
            catch { try { File.Delete(path); } catch { } throw; }
        };
    }
}

/// <summary>Live playback of the project mix through WASAPI.</summary>
sealed class Player : IDisposable
{
    IWavePlayer wo; Mixer mix; double latency, from, last;
    public event Action Stopped;
    public bool Mute; public string Backend, LastError;
    public bool Playing => wo != null;

    public void Play(Project p, double fromSec, double loopA, double loopB)
    {
        Stop();
        mix = new Mixer(p.Rate);
        mix.Load(p);
        mix.SetLoop(loopA, loopB);
        mix.Seek((long)Math.Round(fromSec * p.Rate));
        from = fromSec; last = 0;
        ISampleProvider chain = mix;
        if (Mute) chain = new VolumeSampleProvider(chain) { Volume = 0 };
        // WASAPI is driven by the audio engine itself; waveOut depends on timer wake-ups and stutters.
        try
        {
            wo = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 60);
            wo.Init(chain);
            latency = 0.085; Backend = "wasapi";
        }
        catch
        {
            try { wo?.Dispose(); } catch { }
            wo = new WaveOutEvent { DesiredLatency = 240, NumberOfBuffers = 4 };
            wo.Init(chain);
            latency = 0.24; Backend = "waveout";
        }
        wo.PlaybackStopped += OnStopped;
        wo.Play();
    }

    /// <summary>The project structure changed while playing.</summary>
    public void Reload(Project p) { if (Playing) mix.Load(p); }
    public void SetLoop(double a, double b) { if (Playing) mix.SetLoop(a, b); }
    public void Seek(double sec) { if (Playing) { mix.Seek((long)Math.Round(sec * mix.Rate)); from = sec; last = 0; } }

    void OnStopped(object sender, StoppedEventArgs e)
    {
        if (sender != wo) return;
        LastError = e.Exception?.ToString();
        wo.Dispose(); wo = null;
        Stopped?.Invoke();
    }

    public void Stop()
    {
        if (wo == null) return;
        var w = wo; wo = null;
        w.PlaybackStopped -= OnStopped;
        w.Stop(); w.Dispose();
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
            double p = Math.Min(c, c + (since - latency) * mix.Rate) / mix.Rate;
            if (mix.Looping && mix.Wrapped) { if (p < mix.LoopStart) p += mix.LoopLen; return p; }
            p = Math.Max(p, from);
            if (p < last && last - p < 0.15) p = last; // swallow tiny backward steps from bursty stretchers
            last = p;
            return p;
        }
    }

    public void Dispose() => Stop();
}
