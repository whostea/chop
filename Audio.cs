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

/// <summary>Reads a frame range of a clip. Position is the source frame being read.</summary>
sealed class ArraySource : ISampleProvider
{
    readonly Clip c; readonly long start, end; long pos;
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

static class Writer
{
    /// <summary>Writes a stream as WAV (16/24-bit) or MP3 depending on the extension; quality comes from settings.</summary>
    public static void Save(string path, ISampleProvider p)
    {
        if (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            MediaFoundationApi.Startup();
            MediaFoundationEncoder.EncodeToMp3(new SampleToWaveProvider16(p), path, Cfg.I.Mp3Kbps * 1000);
            return;
        }
        var wf = p.WaveFormat;
        int bytes = Cfg.I.WavBits == 16 ? 2 : 3;
        double scale = bytes == 2 ? 32767.0 : 8388607.0;
        using var w = new WaveFileWriter(path, new WaveFormat(wf.SampleRate, bytes * 8, wf.Channels));
        var f = new float[1 << 15]; var buf = new byte[f.Length * bytes]; int n;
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
