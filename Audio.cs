using System.Diagnostics;
using NAudio.MediaFoundation;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundTouch;

namespace Chop;

/// <summary>
/// An audio file decoded into memory as interleaved floats.
/// Decoding is progressive: Open() returns after the first chunk, the rest streams in on a worker thread,
/// so the UI can show, select and play the decoded part immediately.
/// </summary>
sealed class Clip
{
    public const int Block = 256; // frames per peak block
    const int Chunk = 1 << 17;    // samples per decode step
    static int nextId;
    public readonly int Id = Interlocked.Increment(ref nextId);

    public string Path;
    public float[] Data;          // interleaved; capacity may exceed Frames * Channels
    public int Channels, Rate;
    public long Frames;           // layout length: an estimate while loading, exact after Finish()
    public volatile bool Loading;
    public Task LoadTask = Task.CompletedTask;
    public string Error;
    float[] peakMin, peakMax;
    long decoded;

    public long Decoded => Volatile.Read(ref decoded);
    public double Seconds => (double)Frames / Rate;

    delegate int ReadFn(float[] buf, int offset, int count);

    /// <summary>Call from a worker thread (Media Foundation objects must not be created on the STA UI thread).</summary>
    public static Clip Open(string path)
    {
        Exception first;
        try { return OpenNAudio(path); } catch (Exception ex) { first = ex; }
        try { return OpenFfmpeg(path); }
        catch (Exception ex) { throw new Exception(first.Message + " | ffmpeg: " + ex.Message); }
    }

    static Clip OpenNAudio(string path)
    {
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        ISampleProvider sp; IDisposable disp; long bytes; int bps;
        if (ext == ".ogg") { var r = new VorbisWaveReader(path); sp = r; disp = r; bytes = r.Length; bps = 4; }
        else if (ext is ".wav" or ".aif" or ".aiff" || Environment.GetEnvironmentVariable("CHOP_MF") == "0")
        { var r = new AudioFileReader(path); sp = r; disp = r; bytes = r.Length; bps = 4; }
        else
        {
            // Media Foundation opens instantly (no table-of-contents scan like Mp3FileReader).
            var r = new MediaFoundationReader(path);
            sp = r.ToSampleProvider(); disp = r; bytes = r.Length; bps = r.WaveFormat.BitsPerSample / 8;
        }
        try
        {
            var wf = sp.WaveFormat;
            if (wf.Channels > 2) throw new Exception("multichannel"); // let ffmpeg downmix
            var c = new Clip { Path = path, Channels = wf.Channels, Rate = wf.SampleRate };
            c.Start(bytes / bps / wf.Channels, sp.Read, disp);
            return c;
        }
        catch { disp.Dispose(); throw; }
    }

    // Universal fallback: anything ffmpeg can decode (opus, video containers, multichannel...).
    static Clip OpenFfmpeg(string path)
    {
        double dur = 0;
        try
        {
            var pp = new ProcessStartInfo("ffprobe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", path }) pp.ArgumentList.Add(a);
            using var q = Process.Start(pp);
            double.TryParse(q.StandardOutput.ReadToEnd().Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out dur);
            q.WaitForExit();
        }
        catch { }
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-i", path, "-vn", "-f", "f32le", "-ac", "2", "-ar", "48000", "-" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        var stream = p.StandardOutput.BaseStream;
        var raw = new byte[Chunk * 4];
        int Read(float[] buf, int offset, int count)
        {
            int r = stream.ReadAtLeast(raw.AsSpan(0, count * 4), count * 4, false) / 8 * 8;
            Buffer.BlockCopy(raw, 0, buf, offset * 4, r);
            return r / 4;
        }
        try
        {
            var c = new Clip { Path = path, Channels = 2, Rate = 48000 };
            c.Start(dur > 0 ? (long)(dur * 48000) : 48000L * 300, Read, p);
            return c;
        }
        catch { try { p.Kill(); } catch { } p.Dispose(); throw; }
    }

    void Start(long estFrames, ReadFn read, IDisposable owner)
    {
        long cap = Math.Clamp((estFrames + Rate) * Channels, 1 << 18, Array.MaxLength);
        Data = new float[cap]; // untouched pages stay uncommitted, so this is instant
        int nb = (int)(cap / Channels / Block) + 1;
        peakMin = new float[nb]; peakMax = new float[nb];
        if (!Pump(read)) throw new Exception("no audio in file"); // first chunk validates the decoder
        Frames = Math.Max(estFrames, decoded);
        Loading = true;
        LoadTask = Task.Run(() =>
        {
            try { while (Pump(read)) { } }
            catch (Exception ex) { Error = ex.Message; }
            finally { try { owner.Dispose(); } catch { } Loading = false; }
        });
    }

    bool Pump(ReadFn read)
    {
        int ch = Channels;
        long n = decoded * ch;
        if (Data.Length - n < ch)
        {
            if (Data.Length == Array.MaxLength) return false;
            // Estimate was too short: grow a little. Readers holding the old array still see valid samples.
            var d = new float[Math.Min(Data.Length + Math.Max(Data.Length / 8, 1 << 22), Array.MaxLength)];
            Array.Copy(Data, d, n);
            int nb = d.Length / ch / Block + 1;
            Array.Resize(ref peakMin, nb); Array.Resize(ref peakMax, nb);
            Data = d;
        }
        int want = (int)Math.Min(Chunk, Data.Length - n);
        want -= want % ch;
        int got = read(Data, (int)n, want);
        if (got <= 0) return false;
        long to = (n + got) / ch;
        for (long b = decoded / Block; b <= (to - 1) / Block; b++)
        {
            long i0 = b * Block * ch, i1 = Math.Min(to, (b + 1) * Block) * ch;
            float mn = float.MaxValue, mx = float.MinValue;
            for (long i = i0; i < i1; i++) { float v = Data[i]; if (v < mn) mn = v; if (v > mx) mx = v; }
            peakMin[b] = mn; peakMax[b] = mx;
        }
        Volatile.Write(ref decoded, to);
        return true;
    }

    /// <summary>UI thread, once Loading is false: replace the estimated length with the real one.</summary>
    public void Finish() { if (!Loading) Frames = Math.Max(1, Decoded); }

    /// <summary>Min/max over the frame range [f0, f1) across all channels. Undecoded parts read as silence.</summary>
    public void MinMax(double f0, double f1, out float mn, out float mx)
    {
        var data = Data; var pmn = peakMin; var pmx = peakMax;
        long frames = Math.Min(Frames, data.Length / Channels);
        long i0 = Math.Clamp((long)f0, 0, frames - 1);
        long i1 = Math.Clamp(Math.Max(i0 + 1, (long)Math.Ceiling(f1)), i0 + 1, frames);
        mn = float.MaxValue; mx = float.MinValue;
        if (i1 - i0 >= Block * 2)
        {
            long b0 = i0 / Block, b1 = Math.Min(pmn.Length, Math.Max(b0 + 1, i1 / Block));
            for (long b = b0; b < b1; b++) { if (pmn[b] < mn) mn = pmn[b]; if (pmx[b] > mx) mx = pmx[b]; }
        }
        else
        {
            long e = i1 * Channels;
            for (long i = i0 * Channels; i < e; i++) { float v = data[i]; if (v < mn) mn = v; if (v > mx) mx = v; }
        }
    }
}

/// <summary>Reads a frame range of a clip, optionally looping. Position is the source frame being read.</summary>
sealed class ArraySource : ISampleProvider
{
    readonly Clip c; readonly long start, end; long pos;
    public bool Loop;
    public WaveFormat WaveFormat { get; }
    public long Position => Interlocked.Read(ref pos);
    long stamp;
    /// <summary>Stopwatch timestamp of the last Read.</summary>
    public long ReadStamp => Interlocked.Read(ref stamp);

    public ArraySource(Clip clip, long start, long end, long from)
    {
        c = clip; this.start = start; this.end = end; pos = Math.Clamp(from, start, end);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(clip.Rate, clip.Channels);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int ch = c.Channels, frames = count / ch, done = 0;
        while (done < frames)
        {
            long p = pos, avail = end - p;
            if (avail <= 0)
            {
                if (Loop && end > start) { Interlocked.Exchange(ref pos, start); continue; }
                break;
            }
            int n = (int)Math.Min(avail, frames - done);
            var data = c.Data;
            n = (int)Math.Max(0, Math.Min(n, data.Length / ch - p));
            if (n == 0) break;
            // NAudio players pass a byte[] aliased as float[] (WaveBuffer); Array.Copy rejects that, spans don't.
            data.AsSpan((int)(p * ch), n * ch).CopyTo(System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref buffer[offset + done * ch], n * ch));
            Interlocked.Exchange(ref pos, p + n);
            done += n;
        }
        Interlocked.Exchange(ref stamp, System.Diagnostics.Stopwatch.GetTimestamp());
        return done * ch;
    }
}

/// <summary>Pass-through that lies about the sample rate (used for speed change by resampling).</summary>
sealed class RateOverride : ISampleProvider
{
    readonly ISampleProvider src;
    public WaveFormat WaveFormat { get; }
    public RateOverride(ISampleProvider s, int rate)
    { src = s; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(rate, s.WaveFormat.Channels); }
    public int Read(float[] buffer, int offset, int count) => src.Read(buffer, offset, count);
}

/// <summary>SoundTouch wrapper: tempo (pitch kept), rate (pitch follows) and semitone shift.</summary>
sealed class StretchProvider : ISampleProvider
{
    readonly ISampleProvider src; readonly SoundTouchProcessor st; readonly int ch;
    readonly float[] tmp; bool ended;
    public WaveFormat WaveFormat => src.WaveFormat;

    public StretchProvider(ISampleProvider s, double speed, bool keepPitch, int semis)
    {
        src = s; ch = s.WaveFormat.Channels;
        st = new SoundTouchProcessor { SampleRate = s.WaveFormat.SampleRate, Channels = ch };
        if (keepPitch) st.Tempo = speed; else st.Rate = speed;
        if (semis != 0) st.PitchSemiTones = semis;
        tmp = new float[4096 * ch];
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / ch, done = 0;
        while (done < frames)
        {
            int got = st.ReceiveSamples(buffer.AsSpan(offset + done * ch), frames - done);
            if (got > 0) { done += got; continue; }
            if (ended) break;
            int n = src.Read(tmp, 0, tmp.Length);
            if (n <= 0) { st.Flush(); ended = true; }
            else st.PutSamples(tmp.AsSpan(0, n), n / ch);
        }
        return done * ch;
    }
}

/// <summary>Processing settings. Record equality is used as a render cache key.</summary>
readonly record struct Fx(double Speed, bool KeepPitch, int Semis, bool Fade, bool Norm)
{
    public ISampleProvider Build(ISampleProvider src)
    {
        bool unity = Math.Abs(Speed - 1) < 1e-4;
        if (Semis != 0 || (KeepPitch && !unity)) return new StretchProvider(src, Speed, KeepPitch, Semis);
        if (unity) return src;
        // Nightcore: play the same samples faster, resample back to the original rate.
        int rate = src.WaveFormat.SampleRate;
        return new WdlResamplingSampleProvider(new RateOverride(src, (int)Math.Round(rate * Speed)), rate);
    }

    /// <summary>Streaming render of [s, e) with speed applied. Output length = (e - s) / Speed.</summary>
    public ISampleProvider Open(Clip c, long s, long e, CancellationToken ct)
    {
        long expect = Math.Max(1, (long)Math.Round((e - s) / Speed));
        float gain = 1;
        if (Norm)
        {
            // First pass only measures the peak; nothing is kept in memory.
            var probe = Build(new ArraySource(c, s, e, s));
            var buf = new float[1 << 15]; float peak = 0; int got;
            while ((got = probe.Read(buf, 0, buf.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < got; i++) { float a = Math.Abs(buf[i]); if (a > peak) peak = a; }
            }
            if (peak > 1e-6f) gain = 0.966f / peak;
        }
        int fade = Fade ? (int)Math.Min(c.Rate * 0.005, expect / 2) : 0;
        return new CutProvider(Build(new ArraySource(c, s, e, s)), expect, gain, fade, ct);
    }

    public void RenderToFile(Clip c, long s, long e, string path, CancellationToken ct)
    {
        try { Writer.Save(path, Open(c, s, e, ct)); }
        catch { try { File.Delete(path); } catch { } throw; }
    }
}

/// <summary>Final stage of an export: exact length (pad/trim), gain and edge fades.</summary>
sealed class CutProvider : ISampleProvider
{
    readonly ISampleProvider src; readonly long expect; readonly float gain; readonly int fade, ch;
    readonly CancellationToken ct; long done;
    public WaveFormat WaveFormat => src.WaveFormat;

    public CutProvider(ISampleProvider s, long expect, float gain, int fade, CancellationToken ct)
    { src = s; this.expect = expect; this.gain = gain; this.fade = fade; this.ct = ct; ch = s.WaveFormat.Channels; }

    public int Read(float[] buffer, int offset, int count)
    {
        ct.ThrowIfCancellationRequested();
        int frames = (int)Math.Min(count / ch, expect - done);
        if (frames <= 0) return 0;
        int n = frames * ch, got = 0;
        while (got < n) { int r = src.Read(buffer, offset + got, n - got); if (r <= 0) break; got += r; }
        Array.Clear(buffer, offset + got, n - got);
        for (int f = 0; f < frames; f++)
        {
            long idx = done + f;
            float g = gain;
            if (idx < fade) g *= (float)idx / fade;
            else if (expect - 1 - idx < fade) g *= (float)(expect - 1 - idx) / fade;
            if (g != 1f) for (int k = 0; k < ch; k++) buffer[offset + f * ch + k] *= g;
        }
        done += frames;
        return n;
    }
}

static class Writer
{
    public static void Save(string path, ISampleProvider p)
    {
        if (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            MediaFoundationApi.Startup();
            MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(p), path, 320000);
            return;
        }
        var wf = p.WaveFormat;
        using var w = new WaveFileWriter(path, new WaveFormat(wf.SampleRate, 24, wf.Channels));
        var f = new float[1 << 15]; var buf = new byte[f.Length * 3]; int n;
        while ((n = p.Read(f, 0, f.Length)) > 0)
        {
            for (int k = 0; k < n; k++)
            {
                int v = (int)Math.Round(Math.Clamp(f[k], -1f, 1f) * 8388607.0);
                buf[k * 3] = (byte)v; buf[k * 3 + 1] = (byte)(v >> 8); buf[k * 3 + 2] = (byte)(v >> 16);
            }
            w.Write(buf, 0, n * 3);
        }
    }
}

/// <summary>Timing probe on the audio thread: how long each Read takes and the gaps between them.</summary>
sealed class Probe : ISampleProvider
{
    readonly ISampleProvider src;
    long last; public double MaxGapMs, MaxReadMs, SumReadMs; public int Reads;
    public readonly List<double> Gaps = new();
    public WaveFormat WaveFormat => src.WaveFormat;
    public Probe(ISampleProvider s) { src = s; }
    public int Read(float[] buffer, int offset, int count)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (last != 0) { double g = (t0 - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency; Gaps.Add(g); if (g > MaxGapMs) MaxGapMs = g; }
        last = t0;
        int n = src.Read(buffer, offset, count);
        double r = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        if (r > MaxReadMs) MaxReadMs = r; SumReadMs += r; Reads++;
        return n;
    }
}

/// <summary>Live preview through the same chain that export uses.</summary>
sealed class Player : IDisposable
{
    IWavePlayer wo; ArraySource src; double speed, latency; long start, end, lastPos;
    public event Action Stopped;
    public Probe Probe; public bool Mute; public string Backend, LastError;
    public bool Playing => wo != null;

    public void Play(Clip c, long from, long start, long end, bool loop, Fx fx)
    {
        Stop();
        this.start = start; this.end = end; speed = fx.Speed; lastPos = 0;
        src = new ArraySource(c, start, end, from) { Loop = loop };
        ISampleProvider chain = fx.Build(src);
        if (Mute) chain = new VolumeSampleProvider(chain) { Volume = 0 };
        Probe = new Probe(chain);
        // WASAPI is event driven by the audio engine itself; waveOut relied on timer wake-ups and
        // regularly refilled its buffers too late, which was audible as stutter.
        try
        {
            if (Environment.GetEnvironmentVariable("CHOP_WAVEOUT") == "1") throw new Exception("forced");
            wo = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 60);
            wo.Init(Probe);
            latency = 0.085; Backend = "wasapi";
        }
        catch
        {
            try { wo?.Dispose(); } catch { }
            wo = new WaveOutEvent { DesiredLatency = 240, NumberOfBuffers = 4 };
            wo.Init(Probe);
            latency = 0.24; Backend = "waveout";
        }
        wo.PlaybackStopped += OnStopped;
        wo.Play();
    }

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
    /// Source frame currently audible. The read position only moves once per audio buffer, so it is
    /// extrapolated with a clock in between to keep the playhead moving smoothly.
    /// </summary>
    public long Pos
    {
        get
        {
            if (src == null) return 0;
            double fps = src.WaveFormat.SampleRate * speed;
            long rp = src.Position;
            double since = Math.Min(0.25, (System.Diagnostics.Stopwatch.GetTimestamp() - src.ReadStamp) / (double)System.Diagnostics.Stopwatch.Frequency);
            long p = Math.Min(rp, (long)(rp + (since - latency) * fps));
            if (p < start) p = src.Loop && end - start > latency * fps ? Math.Max(start, end - (start - p)) : start;
            // Stretchers pull input in bursts; swallow the small backward steps that causes.
            if (p < lastPos && lastPos - p < 0.15 * fps) p = lastPos;
            lastPos = p;
            return p;
        }
    }

    public void Dispose() => Stop();
}
