using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundTouch;

namespace Chop;

/// <summary>
/// An audio file decoded into memory as interleaved floats, progressively.
/// Create() returns at once with the duration read from the header; a worker opens a decoder and
/// streams samples in, so the UI can show, move and play the decoded part immediately.
/// </summary>
sealed class Clip
{
    public const int B0 = 256, B1 = 4096;   // frames per peak block, two levels
    const int Chunk = 1 << 17;              // samples per decode step

    public string Path;
    public volatile float[] Data;           // interleaved; null until the decoder has opened
    public int Channels, Rate;
    public long Frames;                     // frame capacity estimate while loading, exact when done
    public double Seconds;                  // best known duration: header value first, exact when done
    public volatile bool Loading = true;
    public Task LoadTask = Task.CompletedTask;
    public string Error, Decoder;
    public double OpenMs, DecodeMs;
    float[] min0, max0, min1, max1;
    long decoded;

    public bool Ready => Data != null;
    public long Decoded => Volatile.Read(ref decoded);
    public string Name => System.IO.Path.GetFileName(Path);

    delegate int ReadFn(float[] buf, int offset, int count);

    /// <summary>Instant: reads the header for the duration and starts decoding in the background.</summary>
    public static Clip Create(string path)
    {
        var meta = Probe.Read(path);
        var c = new Clip { Path = path, Seconds = meta?.Seconds ?? 0, Rate = meta?.Rate ?? 0, Channels = Math.Min(2, meta?.Channels ?? 0) };
        c.LoadTask = Task.Run(() => c.Load(meta));
        return c;
    }

    void Load(Meta? meta)
    {
        var sw = Stopwatch.StartNew();
        IDisposable owner = null;
        try
        {
            ReadFn read = Open(meta, out owner);
            OpenMs = sw.Elapsed.TotalMilliseconds;
            while (Pump(read)) { }
        }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            try { owner?.Dispose(); } catch { }
            if (Data != null && Rate > 0) { Frames = Math.Max(1, Decoded); Seconds = Frames / (double)Rate; }
            DecodeMs = sw.Elapsed.TotalMilliseconds;
            Loading = false;
        }
    }

    // ---------- decoders ----------

    static readonly Lazy<bool> HasFfmpeg = new(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            p.StandardOutput.ReadToEnd(); p.WaitForExit(3000);
            return true;
        }
        catch { return false; }
    });

    ReadFn Open(Meta? meta, out IDisposable owner)
    {
        string ext = System.IO.Path.GetExtension(Path).ToLowerInvariant();
        var tries = new List<Func<(ReadFn, IDisposable)>>();
        if (ext is ".wav" or ".wave") tries.Add(OpenWav);
        if (ext is ".ogg" or ".oga") tries.Add(OpenVorbis);
        if (OperatingSystem.IsWindows()) tries.Add(OpenMediaFoundation);
        else if (ext == ".mp3" && !HasFfmpeg.Value) tries.Add(OpenNLayer);
        tries.Add(() => OpenFfmpeg(meta));
        if (ext == ".mp3") tries.Add(OpenNLayer);
        string errors = "";
        foreach (var t in tries)
        {
            IDisposable o = null;
            try
            {
                var (read, own) = t(); o = own;
                // The first chunk validates the decoder before it is accepted.
                Allocate();
                if (!Pump(read)) throw new Exception("no audio");
                owner = own;
                return read;
            }
            catch (Exception ex) { try { o?.Dispose(); } catch { } errors += (errors == "" ? "" : " | ") + ex.Message; Data = null; decoded = 0; Frames = 0; }
        }
        throw new Exception(errors);
    }

    void Allocate()
    {
        if (Rate <= 0 || Channels <= 0) throw new Exception("unknown format");
        long est = Frames > 0 ? Frames : (long)(Seconds * Rate);
        if (est <= 0) est = Rate * 300L;
        if (Seconds <= 0) Seconds = est / (double)Rate;
        Frames = est;
        long cap = Math.Clamp((est + Rate) * Channels, 1 << 18, Array.MaxLength);
        int n0 = (int)(cap / Channels / B0) + 1, n1 = n0 / (B1 / B0) + 1;
        min0 = new float[n0]; max0 = new float[n0]; min1 = new float[n1]; max1 = new float[n1];
        Data = new float[cap]; // untouched pages stay uncommitted, so this is instant
    }

    (ReadFn, IDisposable) OpenWav()
    {
        var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        try
        {
            var h = new byte[12]; fs.ReadExactly(h);
            int fmt = 0, ch = 0, rate = 0, bits = 0, align = 0; long dataLen = -1;
            var ck = new byte[8]; var f = new byte[40];
            while (dataLen < 0)
            {
                fs.ReadExactly(ck);
                string id = System.Text.Encoding.Latin1.GetString(ck, 0, 4); long size = BitConverter.ToUInt32(ck, 4);
                if (id == "fmt ")
                {
                    int n = (int)Math.Min(size, f.Length); fs.ReadExactly(f, 0, n);
                    fmt = BitConverter.ToUInt16(f, 0); ch = BitConverter.ToUInt16(f, 2); rate = BitConverter.ToInt32(f, 4);
                    align = BitConverter.ToUInt16(f, 12); bits = BitConverter.ToUInt16(f, 14);
                    if (fmt == 0xFFFE && n >= 26) fmt = BitConverter.ToUInt16(f, 24); // WAVE_FORMAT_EXTENSIBLE sub-format
                    fs.Position += size - n + (size & 1);
                }
                else if (id == "data") dataLen = size == 0 || size == 0xFFFFFFFF ? fs.Length - fs.Position : Math.Min(size, fs.Length - fs.Position);
                else fs.Position += size + (size & 1);
            }
            if ((fmt != 1 && fmt != 3) || ch < 1 || align < 1) throw new Exception("unsupported wav");
            int bps = bits / 8, outCh = Math.Min(ch, 2);
            Rate = rate; Channels = outCh; Frames = dataLen / align; Decoder = "wav";
            long left = dataLen;
            var raw = new byte[1 << 20];
            int Read(float[] buf, int offset, int count)
            {
                int frames = (int)Math.Min(Math.Min(count / outCh, raw.Length / align), left / align);
                if (frames <= 0) return 0;
                int got = fs.ReadAtLeast(raw.AsSpan(0, frames * align), frames * align, false) / align;
                left -= (long)got * align;
                var o = buf.AsSpan(offset, got * outCh);
                int k = 0;
                for (int i = 0; i < got; i++)
                    for (int c = 0; c < outCh; c++)
                    {
                        int p = i * align + c * bps;
                        o[k++] = fmt == 3
                            ? (bps == 8 ? (float)BitConverter.ToDouble(raw, p) : BitConverter.ToSingle(raw, p))
                            : bps switch
                            {
                                1 => (raw[p] - 128) / 128f,
                                2 => BitConverter.ToInt16(raw, p) / 32768f,
                                3 => ((raw[p] | raw[p + 1] << 8 | (sbyte)raw[p + 2] << 16)) / 8388608f,
                                _ => BitConverter.ToInt32(raw, p) / 2147483648f,
                            };
                    }
                return got * outCh;
            }
            return (Read, fs);
        }
        catch { fs.Dispose(); throw; }
    }

    (ReadFn, IDisposable) OpenVorbis()
    {
        var r = new NVorbis.VorbisReader(Path);
        if (r.Channels > 2) { r.Dispose(); throw new Exception("multichannel"); }
        Rate = r.SampleRate; Channels = r.Channels; Frames = r.TotalSamples; Decoder = "nvorbis";
        return ((buf, off, cnt) => r.ReadSamples(buf, off, cnt), r);
    }

    (ReadFn, IDisposable) OpenMediaFoundation()
    {
        var r = new MediaFoundationReader(Path);
        if (r.WaveFormat.Channels > 2) { r.Dispose(); throw new Exception("multichannel"); }
        var sp = r.ToSampleProvider();
        Rate = sp.WaveFormat.SampleRate; Channels = sp.WaveFormat.Channels; Decoder = "media foundation";
        Frames = r.Length / (r.WaveFormat.BitsPerSample / 8) / Channels;
        return (sp.Read, r);
    }

    (ReadFn, IDisposable) OpenNLayer()
    {
        var r = new NLayer.MpegFile(Path);
        Rate = r.SampleRate; Channels = Math.Min(2, r.Channels); Frames = 0; Decoder = "nlayer";
        if (r.Channels > 2) { r.Dispose(); throw new Exception("multichannel"); }
        return ((buf, off, cnt) => r.ReadSamples(buf, off, cnt), r);
    }

    // Universal fallback: anything ffmpeg can decode (opus, video containers, multichannel...).
    (ReadFn, IDisposable) OpenFfmpeg(Meta? meta)
    {
        int rate = meta?.Rate > 0 ? meta.Value.Rate : 48000;
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-i", Path, "-vn", "-f", "f32le", "-ac", "2", "-ar", rate.ToString(), "-" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        var stream = p.StandardOutput.BaseStream;
        var raw = new byte[Chunk * 4];
        Rate = rate; Channels = 2; Frames = 0; Decoder = "ffmpeg";
        int Read(float[] buf, int offset, int count)
        {
            int r = stream.ReadAtLeast(raw.AsSpan(0, count * 4), count * 4, false) / 8 * 8;
            Buffer.BlockCopy(raw, 0, buf, offset * 4, r);
            return r / 4;
        }
        return (Read, new Killer(p));
    }

    sealed class Killer(Process p) : IDisposable
    {
        public void Dispose() { try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
    }

    // ---------- decode loop and peaks ----------

    bool Pump(ReadFn read)
    {
        int ch = Channels;
        var data = Data;
        long n = decoded * ch;
        if (data.Length - n < ch)
        {
            if (data.Length == Array.MaxLength) return false;
            // The estimate was too short: grow a little. Readers holding the old array still see valid samples.
            var d = new float[Math.Min(data.Length + Math.Max(data.Length / 8, 1 << 22), Array.MaxLength)];
            Array.Copy(data, d, n);
            int n0 = d.Length / ch / B0 + 1, n1 = n0 / (B1 / B0) + 1;
            Array.Resize(ref min0, n0); Array.Resize(ref max0, n0); Array.Resize(ref min1, n1); Array.Resize(ref max1, n1);
            Data = data = d;
        }
        int want = (int)Math.Min(Chunk, data.Length - n);
        want -= want % ch;
        int got = read(data, (int)n, want);
        if (got <= 0) return false;
        long to = (n + got) / ch;
        for (long b = decoded / B0; b <= (to - 1) / B0; b++)
        {
            long i0 = b * B0 * ch, i1 = Math.Min(to, (b + 1) * B0) * ch;
            float mn = float.MaxValue, mx = float.MinValue;
            for (long i = i0; i < i1; i++) { float v = data[i]; if (v < mn) mn = v; if (v > mx) mx = v; }
            min0[b] = mn; max0[b] = mx;
        }
        int k = B1 / B0;
        for (long b = decoded / B1; b <= (to - 1) / B1; b++)
        {
            long j1 = Math.Min((to - 1) / B0 + 1, (b + 1) * k);
            float mn = float.MaxValue, mx = float.MinValue;
            for (long j = b * k; j < j1; j++) { if (min0[j] < mn) mn = min0[j]; if (max0[j] > mx) mx = max0[j]; }
            min1[b] = mn; max1[b] = mx;
        }
        Volatile.Write(ref decoded, to);
        if (to > Frames) { Frames = to; Seconds = Math.Max(Seconds, to / (double)Rate); }
        return true;
    }

    /// <summary>Min/max over the frame range [f0, f1) across all channels. Undecoded parts read as silence.</summary>
    public void MinMax(double f0, double f1, out float mn, out float mx)
    {
        var data = Data;
        mn = mx = 0;
        if (data == null) return;
        long dec = Decoded;
        long i0 = (long)f0;
        if (i0 < 0) i0 = 0;
        if (i0 >= dec) return;
        long i1 = Math.Min(Math.Max(i0 + 1, (long)Math.Ceiling(f1)), dec);
        mn = float.MaxValue; mx = float.MinValue;
        long span = i1 - i0;
        if (span >= B1 * 2)
        {
            var a = min1; var b = max1;
            long b0 = i0 / B1, b1 = Math.Min(a.Length, Math.Max(b0 + 1, i1 / B1));
            for (long i = b0; i < b1; i++) { if (a[i] < mn) mn = a[i]; if (b[i] > mx) mx = b[i]; }
        }
        else if (span >= B0 * 2)
        {
            var a = min0; var b = max0;
            long b0 = i0 / B0, b1 = Math.Min(a.Length, Math.Max(b0 + 1, i1 / B0));
            for (long i = b0; i < b1; i++) { if (a[i] < mn) mn = a[i]; if (b[i] > mx) mx = b[i]; }
        }
        else
        {
            long e = Math.Min(i1 * Channels, data.Length);
            for (long i = i0 * Channels; i < e; i++) { float v = data[i]; if (v < mn) mn = v; if (v > mx) mx = v; }
        }
        if (mn > mx) mn = mx = 0;
    }
}

/// <summary>Reads a frame range of a clip. Position is the source frame being read.</summary>
sealed class ArraySource : ISampleProvider
{
    readonly Clip c; readonly long end; long pos;
    public WaveFormat WaveFormat { get; }

    public ArraySource(Clip clip, long from, long end)
    {
        c = clip; this.end = end; pos = Math.Max(0, from);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(clip.Rate, clip.Channels);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int ch = c.Channels, frames = count / ch, done = 0;
        while (done < frames)
        {
            long p = pos, avail = end - p;
            if (avail <= 0) break;
            int n = (int)Math.Min(avail, frames - done);
            var data = c.Data;
            n = (int)Math.Max(0, Math.Min(n, data.Length / ch - p));
            if (n == 0) break;
            // Callers may pass a byte[] aliased as float[] (NAudio WaveBuffer); Array.Copy rejects that, spans don't.
            data.AsSpan((int)(p * ch), n * ch).CopyTo(MemoryMarshal.CreateSpan(ref buffer[offset + done * ch], n * ch));
            pos = p + n;
            done += n;
        }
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

/// <summary>Mono to stereo without NAudio's extra buffering.</summary>
sealed class Stereo : ISampleProvider
{
    readonly ISampleProvider src; float[] tmp = new float[4096];
    public WaveFormat WaveFormat { get; }
    public Stereo(ISampleProvider s) { src = s; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(s.WaveFormat.SampleRate, 2); }
    public int Read(float[] buffer, int offset, int count)
    {
        int frames = count / 2;
        if (tmp.Length < frames) tmp = new float[frames];
        int n = src.Read(tmp, 0, frames);
        for (int i = 0; i < n; i++) buffer[offset + i * 2] = buffer[offset + i * 2 + 1] = tmp[i];
        return n * 2;
    }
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

static class Writer
{
    public static bool Mp3Available => OperatingSystem.IsWindows();

    /// <summary>Writes a stream as WAV (16/24-bit PCM or 32-bit float) or MP3 depending on the extension.</summary>
    public static void Save(string path, ISampleProvider p)
    {
        if (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            MediaFoundationApi.Startup();
            MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(p), path, Cfg.I.Mp3Kbps * 1000);
            return;
        }
        var wf = p.WaveFormat;
        int bits = Cfg.I.WavBits;
        var f = new float[1 << 15]; int n;
        if (bits == 32)
        {
            using var wfl = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(wf.SampleRate, wf.Channels));
            while ((n = p.Read(f, 0, f.Length)) > 0) wfl.WriteSamples(f, 0, n);
            return;
        }
        int bytes = bits == 16 ? 2 : 3;
        double scale = bytes == 2 ? 32767.0 : 8388607.0;
        using var w = new WaveFileWriter(path, new WaveFormat(wf.SampleRate, bytes * 8, wf.Channels));
        var buf = new byte[f.Length * bytes];
        while ((n = p.Read(f, 0, f.Length)) > 0)
        {
            for (int k = 0; k < n; k++)
            {
                int v = (int)Math.Round(Math.Clamp(f[k], -1f, 1f) * scale);
                buf[k * bytes] = (byte)v; buf[k * bytes + 1] = (byte)(v >> 8);
                if (bytes == 3) buf[k * 3 + 2] = (byte)(v >> 16);
            }
            w.Write(buf, 0, n * bytes);
        }
    }
}
