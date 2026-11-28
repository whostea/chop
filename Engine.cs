using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Silk.NET.OpenAL;

namespace Chop;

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
    /// <summary>Peak of a stream after the zone stretcher (the mixer's own meter sees it before).</summary>
    static float PeakOf(ISampleProvider src, CancellationToken ct)
    {
        var buf = new float[1 << 15]; float peak = 0; int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++) { float v = Math.Abs(buf[i]); if (v > peak) peak = v; }
        }
        return peak;
    }

    public static Func<string, CancellationToken, double> Prepare(Project p, double a, double b, bool normalize)
    {
        var zones = p.FrozenZones();
        ISampleProvider Make()
        {
            var m = new Mixer(p.Rate) { Offline = true };
            m.Load(p);
            m.SetRange(b, -1, -1);
            m.Seek((long)Math.Round(a * p.Rate));
            return zones.Length > 0 ? new ZoneStretch(m, zones) : m;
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
                var pm = probe is ZoneStretch zs ? null : (Mixer)probe;
                float peak = pm != null ? Math.Max(pm.PeakL, pm.PeakR) : PeakOf(Make(), ct);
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
    IAudioOut output; Mixer mix; ZoneStretch zs; Monitor mon; double from, last;
    public string Backend = "";
    public float MonitorGain = 1;
    /// <summary>Force a backend: "wasapi", "openal" or "none" (tests).</summary>
    public string Prefer = Environment.GetEnvironmentVariable("CHOP_AUDIO");

    public bool Playing => output != null && !output.Ended;
    public AudioTap Tap => mix?.Tap;
    public double Latency => output?.Latency ?? 0;
    public float PeakL => mix?.PeakL ?? 0;
    public float PeakR => mix?.PeakR ?? 0;
    public void ResetPeaks() { if (mix != null) { mix.PeakL = 0; mix.PeakR = 0; } }

    public void Play(Project p, double fromSec, double end, double loopA, double loopB)
    {
        Stop();
        mix = new Mixer(p.Rate) { Tap = new AudioTap(p.Rate) };
        mix.Load(p);
        mix.SetRange(end, loopA, loopB);
        mix.Seek((long)Math.Round(fromSec * p.Rate));
        from = fromSec; last = 0;
        zs = new ZoneStretch(mix, p.FrozenZones());
        mon = new Monitor(zs) { Gain = MonitorGain };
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

    public int VoicesBuilt => mix?.Built ?? 0;
    public void SetMonitor(float g) { MonitorGain = g; if (mon != null) mon.Gain = g; }
    /// <summary>The project structure changed while playing.</summary>
    public void Reload(Project p) { if (Playing) { mix.Load(p); zs.SetZones(p.FrozenZones()); } }
    public void SetRange(double end, double loopA, double loopB) { if (Playing) mix.SetRange(end, loopA, loopB); }
    public void Seek(double sec) { if (Playing) { mix.Seek((long)Math.Round(sec * mix.Rate)); zs.Reset(); from = sec; last = 0; } }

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
            // Through speed zones the timeline runs at the zone's tempo, so the clock is scaled by it.
            double c = zs?.TimelineFrame ?? mix.Position, tempo = zs?.Tempo ?? 1;
            double since = Math.Min(0.25, (Stopwatch.GetTimestamp() - mix.ReadStamp) / (double)Stopwatch.Frequency);
            double p = Math.Min(c, c + (since - output?.Latency ?? 0) * tempo * mix.Rate) / mix.Rate;
            if (mix.Looping && mix.Wrapped) { if (p < mix.LoopStart) p += mix.LoopLen; return p; }
            p = Math.Max(p, from);
            if (p < last && last - p < 0.15) p = last; // swallow tiny backward steps from bursty stretchers
            last = p;
            return p;
        }
    }

    public void Dispose() => Stop();
}
