using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SoundTouch;

namespace Chop;

enum SampleFmt : byte { F32, I16, I24, I32, U8, F64 }

/// <summary>
/// Samples on disk, memory-mapped: the OS pages them in and out, so they cost page cache, not process memory.
/// Either a WAV file read in place (any PCM / float layout, first two channels) or Chop's own cache file
/// (a 64-byte header then interleaved F32 or I16). Readers convert to float on the fly.
/// </summary>
sealed unsafe class PcmStore : IDisposable
{
    public const int HeaderBytes = 64;
    public readonly int Channels;          // channels handed out (1 or 2)
    public readonly SampleFmt Fmt;
    public readonly long CapFrames;
    readonly long offset; readonly int align, bps;
    readonly FileStream fs; readonly MemoryMappedFile mmf; readonly MemoryMappedViewAccessor view;
    readonly byte* data;
    public readonly bool Writable;

    PcmStore(FileStream fs, long mapBytes, bool write, long offset, int align, int bps, int channels, SampleFmt fmt, long capFrames)
    {
        this.fs = fs; Writable = write;
        this.offset = offset; this.align = align; this.bps = bps; Channels = channels; Fmt = fmt; CapFrames = capFrames;
        mmf = MemoryMappedFile.CreateFromFile(fs, null, mapBytes, write ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read, HandleInheritability.None, true);
        view = mmf.CreateViewAccessor(0, mapBytes, write ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        data = p + view.PointerOffset + offset;
    }

    /// <summary>A WAV file's data chunk, read where it lies.</summary>
    public static PcmStore OpenWav(string path, long dataOffset, long dataBytes, int align, int bits, int srcChannels, bool isFloat)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var fmt = isFloat ? (bits == 64 ? SampleFmt.F64 : SampleFmt.F32) : bits switch { 8 => SampleFmt.U8, 16 => SampleFmt.I16, 24 => SampleFmt.I24, _ => SampleFmt.I32 };
        long frames = dataBytes / align;
        try { return new PcmStore(fs, dataOffset + frames * align, false, dataOffset, align, bits / 8, Math.Min(2, srcChannels), fmt, frames); }
        catch { fs.Dispose(); throw; }
    }

    /// <summary>Chop's cache file, opened for writing with room for capFrames (the file grows to fit).</summary>
    public static PcmStore CreateCache(string path, int channels, SampleFmt fmt, long capFrames)
    {
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        int b = fmt == SampleFmt.I16 ? 2 : 4;
        try { return new PcmStore(fs, HeaderBytes + capFrames * channels * b, true, HeaderBytes, channels * b, b, channels, fmt, capFrames); }
        catch { fs.Dispose(); throw; }
    }

    /// <summary>A finished cache file, read-only. Returns null when the file is missing, incomplete or foreign.</summary>
    public static PcmStore OpenCache(string path, out int rate, out long frames)
    {
        rate = 0; frames = 0;
        if (!File.Exists(path)) return null;
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            var h = new byte[HeaderBytes];
            if (fs.Read(h, 0, h.Length) != h.Length || BitConverter.ToUInt32(h, 0) != Magic) { fs.Dispose(); return null; }
            var fmt = (SampleFmt)h[4]; int ch = h[5]; rate = BitConverter.ToInt32(h, 8); frames = BitConverter.ToInt64(h, 16);
            int b = fmt == SampleFmt.I16 ? 2 : 4;
            if (frames <= 0 || ch < 1 || ch > 2 || rate <= 0 || fs.Length < HeaderBytes + frames * ch * b) { fs.Dispose(); return null; }
            return new PcmStore(fs, HeaderBytes + frames * ch * b, false, HeaderBytes, ch * b, b, ch, fmt, frames);
        }
        catch { fs.Dispose(); return null; }
    }

    public const uint Magic = 0x31504843; // "CHP1"

    /// <summary>Marks the cache file complete: format, rate and the exact frame count go into its header.</summary>
    public void Seal(int rate, long frames)
    {
        byte* h = data - offset;
        *(uint*)h = Magic; h[4] = (byte)Fmt; h[5] = (byte)Channels; *(int*)(h + 8) = rate; *(long*)(h + 16) = frames;
        view.Flush();
    }

    /// <summary>A bigger mapping of the same cache file (the old one stays valid for readers that still hold it).</summary>
    public PcmStore Grow(string path, long capFrames) => CreateCache(path, Channels, Fmt, capFrames);

    public void Write(long frame, ReadOnlySpan<float> src, int frames)
    {
        long n = (long)frames * Channels;
        if (Fmt == SampleFmt.I16)
        {
            short* d = (short*)(data + frame * align);
            for (long i = 0; i < n; i++) { float v = src[(int)i] * 32767f; d[i] = (short)(v >= 32767f ? 32767 : v <= -32768f ? -32768 : MathF.Round(v)); }
        }
        else src.Slice(0, (int)n).CopyTo(new Span<float>(data + frame * align, (int)n));
    }

    /// <summary>frames from frame into dst (interleaved, Channels per frame); past the end reads as silence.</summary>
    public void Read(long frame, int frames, Span<float> dst)
    {
        int ch = Channels;
        long have = Math.Clamp(CapFrames - frame, 0, frames);
        if (frame < 0) { have = 0; }
        int h = (int)have;
        if (h < frames) dst.Slice(h * ch, (frames - h) * ch).Clear();
        if (h == 0) return;
        byte* p = data + frame * align;
        if (Fmt == SampleFmt.F32 && align == ch * 4) { new ReadOnlySpan<float>(p, h * ch).CopyTo(dst); return; }
        if (Fmt == SampleFmt.I16 && align == ch * 2)
        {
            short* s = (short*)p;
            for (int i = 0; i < h * ch; i++) dst[i] = s[i] * (1f / 32768f);
            return;
        }
        int k = 0;
        for (int i = 0; i < h; i++, p += align)
            for (int c = 0; c < ch; c++)
            {
                byte* q = p + c * bps;
                dst[k++] = Fmt switch
                {
                    SampleFmt.F32 => *(float*)q,
                    SampleFmt.F64 => (float)*(double*)q,
                    SampleFmt.I16 => *(short*)q * (1f / 32768f),
                    SampleFmt.I24 => (q[0] | q[1] << 8 | (sbyte)q[2] << 16) * (1f / 8388608f),
                    SampleFmt.I32 => *(int*)q * (1f / 2147483648f),
                    _ => (q[0] - 128) * (1f / 128f),
                };
            }
    }

    public void Dispose()
    {
        try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
        view.Dispose(); mmf.Dispose(); fs.Dispose();
    }
}

/// <summary>
/// Where decoded audio and waveform peaks live between sessions: %LOCALAPPDATA%\Chop\cache (CHOP_CACHE overrides).
/// Files are named after the source path, size and date, so an edited file is decoded again. Decoded audio is
/// capped (oldest files go first, files in use are skipped); peaks are tiny and kept.
/// </summary>
static class AudioCache
{
    public static readonly string Dir = Environment.GetEnvironmentVariable("CHOP_CACHE") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chop", "cache");
    const int Version = 1;

    public static string Key(string path)
    {
        var fi = new FileInfo(path);
        string id = $"{Version}|{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..20];
    }

    static long lastTrim;

    /// <summary>Deletes the oldest decoded-audio files until the cache fits its budget.</summary>
    public static void Trim()
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastTrim) < 5000) return;
        Interlocked.Exchange(ref lastTrim, now);
        try
        {
            long cap = (long)(Math.Max(1, Cfg.I.CacheGb) * (1L << 30));
            var files = new DirectoryInfo(Dir).GetFiles("*.pcm").OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= cap) break;
                try { long l = f.Length; f.Delete(); total -= l; } catch { } // mapped right now: keep it
            }
        }
        catch { }
    }
}

/// <summary>
/// An audio file on the canvas. Create() is instant: it reads the header for the duration and does nothing else.
/// Work happens only on demand, on a few background workers: Need(Peaks) when the node is on screen (a decode
/// pass that only keeps the waveform), Need(Pcm) when it is about to play or be exported (decoded into a
/// memory-mapped cache file; WAV files are read in place and need nothing). So a thousand files cost a thousand
/// headers until they are looked at or played, and memory stays flat whatever the count.
/// </summary>
sealed class Clip
{
    public const int B0 = 1024, B1 = 16384;   // frames per peak block (fine, coarse)
    public const int Peaks = 1, Pcm = 2;
    const int Chunk = 1 << 17;                // samples per decode step

    public string Path;
    public int Channels, Rate;
    public long Frames;                       // estimate until a full pass has run, then exact
    public double Seconds;
    public string Error, Decoder;
    /// <summary>The file is not on disk (a project opened elsewhere, a deleted or moved file): its nodes stay, silent.</summary>
    public bool Missing;
    public double OpenMs, DecodeMs;

    /// <summary>Samples, readable up to Decoded (null until a decode has started or a WAV was mapped).</summary>
    public volatile PcmStore Store;
    long decoded, peakFrames;
    volatile bool pcmDone, peaksDone;
    // Peaks: min/max per block as signed bytes (value * 127), fine and coarse; interleaved min,max.
    volatile sbyte[] pk0 = Array.Empty<sbyte>(), pk1 = Array.Empty<sbyte>();
    readonly List<PcmStore> retired = new();
    readonly string key;
    bool direct;                              // WAV read in place

    public bool Ready => Store != null;
    public bool HasPeaks => Volatile.Read(ref peakFrames) > 0;
    public bool PcmComplete => pcmDone;
    public long Decoded => Volatile.Read(ref decoded);
    public long PeakFrames => Volatile.Read(ref peakFrames);
    public string Name => System.IO.Path.GetFileName(Path);
    /// <summary>Work is queued or running for this clip.</summary>
    public bool Loading { get { lock (Jobs.Gate) return running || queuedPrio != int.MaxValue; } }

    /// <summary>Bumped whenever some clip gains samples, finishes or fails: the stage reloads the mixer then.</summary>
    public static int Epoch;

    static readonly Dictionary<string, Clip> registry = new(StringComparer.OrdinalIgnoreCase);

    Clip(string path, string key) { Path = path; this.key = key; }

    /// <summary>Instant: header only. The same file dropped twice is the same clip.</summary>
    public static Clip Create(string path)
    {
        string full = System.IO.Path.GetFullPath(path), key;
        try { key = AudioCache.Key(full); } catch { key = null; }
        lock (registry)
            if (key != null && registry.TryGetValue(full, out var known) && known.key == key) return known;
        if (!File.Exists(full)) return new Clip(full, null) { Missing = true, Error = "file not found" };
        var meta = Probe.Read(full);
        var c = new Clip(full, key) { Seconds = meta?.Seconds ?? 0, Rate = meta?.Rate ?? 0, Channels = Math.Min(2, meta?.Channels ?? 0) };
        if (c.Rate > 0) c.Frames = (long)(c.Seconds * c.Rate);
        c.Attach();
        lock (registry) if (key != null) registry[full] = c;
        return c;
    }

    /// <summary>Headers of many files at once, in parallel.</summary>
    public static Clip[] CreateMany(string[] paths)
    {
        var r = new Clip[paths.Length];
        Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(16, Environment.ProcessorCount) }, i => r[i] = Create(paths[i]));
        return r;
    }

    /// <summary>Whatever earlier sessions left: a WAV is mapped in place, cached audio and peaks are picked up.</summary>
    void Attach()
    {
        if (key == null) { Error = "can't read the file"; return; }
        try
        {
            string ext = System.IO.Path.GetExtension(Path).ToLowerInvariant();
            if (ext is ".wav" or ".wave" && TryMapWav()) { direct = true; pcmDone = true; }
            else
            {
                var st = PcmStore.OpenCache(CacheFile("pcm"), out int rate, out long frames);
                if (st != null)
                {
                    Rate = rate; Channels = st.Channels; Frames = frames; Seconds = frames / (double)rate; Decoder = "cache";
                    Store = st; Volatile.Write(ref decoded, frames); pcmDone = true;
                    try { File.SetLastWriteTimeUtc(CacheFile("pcm"), DateTime.UtcNow); } catch { }
                }
            }
            LoadPeaks();
        }
        catch { }
    }

    string CacheFile(string ext) => System.IO.Path.Combine(AudioCache.Dir, key + "." + ext);

    bool TryMapWav()
    {
        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var h = new byte[12]; if (fs.Read(h, 0, 12) != 12) return false;
        if (System.Text.Encoding.Latin1.GetString(h, 0, 4) != "RIFF" || System.Text.Encoding.Latin1.GetString(h, 8, 4) != "WAVE") return false;
        int fmt = 0, ch = 0, rate = 0, bits = 0, align = 0; long dataLen = -1, dataOff = 0;
        var ck = new byte[8]; var f = new byte[40];
        while (dataLen < 0)
        {
            if (fs.Read(ck, 0, 8) != 8) return false;
            string id = System.Text.Encoding.Latin1.GetString(ck, 0, 4); long size = BitConverter.ToUInt32(ck, 4);
            if (id == "fmt ")
            {
                int n = (int)Math.Min(size, f.Length); fs.ReadExactly(f, 0, n);
                fmt = BitConverter.ToUInt16(f, 0); ch = BitConverter.ToUInt16(f, 2); rate = BitConverter.ToInt32(f, 4);
                align = BitConverter.ToUInt16(f, 12); bits = BitConverter.ToUInt16(f, 14);
                if (fmt == 0xFFFE && n >= 26) fmt = BitConverter.ToUInt16(f, 24);
                fs.Position += size - n + (size & 1);
            }
            else if (id == "data") { dataOff = fs.Position; dataLen = size == 0 || size == 0xFFFFFFFF ? fs.Length - fs.Position : Math.Min(size, fs.Length - fs.Position); }
            else fs.Position += size + (size & 1);
        }
        if ((fmt != 1 && fmt != 3) || ch < 1 || align < 1 || rate <= 0 || (fmt == 3 && bits != 32 && bits != 64) || (fmt == 1 && bits is not (8 or 16 or 24 or 32))) return false;
        var st = PcmStore.OpenWav(Path, dataOff, dataLen, align, bits, ch, fmt == 3);
        Rate = rate; Channels = st.Channels; Frames = st.CapFrames; Seconds = Frames / (double)rate; Decoder = "wav (in place)";
        Store = st; Volatile.Write(ref decoded, Frames);
        return true;
    }

    // ---------- peaks on disk ----------

    void LoadPeaks()
    {
        try
        {
            string f = CacheFile("pk");
            if (!File.Exists(f)) return;
            var b = File.ReadAllBytes(f);
            if (b.Length < 32 || BitConverter.ToUInt32(b, 0) != 0x314B5043) return; // "CPK1"
            int rate = BitConverter.ToInt32(b, 4), ch = b[8]; long frames = BitConverter.ToInt64(b, 12);
            int n0 = BitConverter.ToInt32(b, 20), n1 = BitConverter.ToInt32(b, 24);
            if (32 + (n0 + n1) * 2 > b.Length) return;
            var a0 = new sbyte[n0 * 2]; var a1 = new sbyte[n1 * 2];
            Buffer.BlockCopy(b, 32, a0, 0, n0 * 2); Buffer.BlockCopy(b, 32 + n0 * 2, a1, 0, n1 * 2);
            if (Rate <= 0) { Rate = rate; Channels = ch; }
            if (!pcmDone) { Frames = frames; Seconds = frames / (double)Rate; }
            pk0 = a0; pk1 = a1; Volatile.Write(ref peakFrames, frames); peaksDone = true;
        }
        catch { }
    }

    void SavePeaks(long frames)
    {
        try
        {
            Directory.CreateDirectory(AudioCache.Dir);
            var a0 = pk0; var a1 = pk1;
            int n0 = (int)((frames + B0 - 1) / B0), n1 = (int)((frames + B1 - 1) / B1);
            n0 = Math.Min(n0, a0.Length / 2); n1 = Math.Min(n1, a1.Length / 2);
            var b = new byte[32 + (n0 + n1) * 2];
            BitConverter.TryWriteBytes(b.AsSpan(0), 0x314B5043u); BitConverter.TryWriteBytes(b.AsSpan(4), Rate); b[8] = (byte)Channels;
            BitConverter.TryWriteBytes(b.AsSpan(12), frames); BitConverter.TryWriteBytes(b.AsSpan(20), n0); BitConverter.TryWriteBytes(b.AsSpan(24), n1);
            Buffer.BlockCopy(a0, 0, b, 32, n0 * 2); Buffer.BlockCopy(a1, 0, b, 32 + n0 * 2, n1 * 2);
            string tmp = CacheFile("pk.tmp");
            File.WriteAllBytes(tmp, b);
            File.Move(tmp, CacheFile("pk"), true);
        }
        catch { }
    }

    // ---------- demand ----------

    int wanted, queuedPrio = int.MaxValue; bool running;

    bool Satisfied(int kind) => Error != null || ((kind & Pcm) == 0 || pcmDone) && ((kind & Peaks) == 0 || peaksDone);

    /// <summary>Ask for peaks and/or samples. Lower priority numbers go first (0: playback/export, 2: on screen).</summary>
    public void Need(int kind, int prio)
    {
        if (Satisfied(kind)) return;
        lock (Jobs.Gate)
        {
            wanted |= kind;
            if (running || queuedPrio <= prio) return;
            queuedPrio = prio;
            Jobs.Enqueue(this, prio);
        }
    }

    /// <summary>Blocks until the samples are complete (export, tests).</summary>
    public void WaitPcm() { Need(Pcm | Peaks, 0); while (!Satisfied(Pcm)) Thread.Sleep(2); }
    public void WaitPeaks() { Need(Peaks, 0); while (!Satisfied(Peaks)) Thread.Sleep(2); }

    /// <summary>Worker side: run the job unless it is stale.</summary>
    internal void RunJob()
    {
        int kind;
        lock (Jobs.Gate)
        {
            queuedPrio = int.MaxValue;
            if (running || Satisfied(wanted)) return;
            running = true; kind = wanted;
        }
        try { Work(kind); }
        catch (Exception ex) { Error ??= ex.Message; }
        lock (Jobs.Gate)
        {
            running = false;
            if (!Satisfied(wanted)) { queuedPrio = 0; Jobs.Enqueue(this, 0); }
        }
        Interlocked.Increment(ref Epoch);
        Changed?.Invoke();
    }

    /// <summary>A clip finished a decode pass (any thread): the UI wakes up instead of redrawing all the time.</summary>
    public static Action Changed;

    delegate int ReadFn(float[] buf, int offset, int count);

    void Work(int kind)
    {
        var sw = Stopwatch.StartNew();
        if (direct) { ScanPeaks(); DecodeMs = sw.Elapsed.TotalMilliseconds; return; }
        bool pcm = (kind & Pcm) != 0 && !pcmDone;
        IDisposable owner = null;
        var buf = new float[Chunk];
        int first;
        ReadFn read = Open(buf, out first, out owner);
        OpenMs = sw.Elapsed.TotalMilliseconds;
        try
        {
            int ch = Channels;
            long frames = 0;
            PcmStore st = null;
            string pcmPath = CacheFile("pcm");
            if (pcm)
            {
                Directory.CreateDirectory(AudioCache.Dir);
                AudioCache.Trim();
                long cap = Math.Max(Frames, (long)(Seconds * Rate)) + Rate * 2L;
                if (cap < Rate * 10L) cap = Rate * 10L;
                st = PcmStore.CreateCache(pcmPath, ch, LossyExt() ? SampleFmt.I16 : SampleFmt.F32, cap);
                Store = st;
                Interlocked.Increment(ref Epoch);
                Changed?.Invoke();
            }
            var peaks = new PeakBuilder(this);
            int got = first;
            while (got > 0)
            {
                int f = got / ch;
                if (st != null)
                {
                    if (frames + f > st.CapFrames)
                    {
                        var g = st.Grow(pcmPath, Math.Max(frames + f, st.CapFrames + st.CapFrames / 4 + Rate * 30L));
                        retired.Add(st); Store = st = g;
                    }
                    st.Write(frames, buf, f);
                }
                peaks.Add(buf, f);
                frames += f;
                if (st != null) Volatile.Write(ref decoded, frames);
                if (!pcm && (wanted & Pcm) != 0) { pcm = true; break; } // samples are wanted now: start over with a full pass
                got = read(buf, 0, buf.Length - buf.Length % ch);
            }
            if (st == null && pcm && (wanted & Pcm) != 0 && !pcmDone)
            {
                // Upgraded halfway: the next job does the full pass (the queue picks it up right away).
                return;
            }
            peaks.Finish(frames);
            Frames = Math.Max(1, frames); Seconds = Frames / (double)Rate;
            SavePeaks(frames);
            peaksDone = true;
            if (st != null) { st.Seal(Rate, frames); pcmDone = true; }
            DecodeMs = sw.Elapsed.TotalMilliseconds;
        }
        finally { try { owner?.Dispose(); } catch { } }
    }

    bool LossyExt() => System.IO.Path.GetExtension(Path).ToLowerInvariant() is ".mp3" or ".m4a" or ".aac" or ".mp4" or ".ogg" or ".oga" or ".opus" or ".wma" or ".webm" or ".mkv" or ".mov";

    /// <summary>Peaks of a WAV read in place.</summary>
    void ScanPeaks()
    {
        var st = Store; int ch = st.Channels;
        var buf = new float[Chunk - Chunk % ch];
        var peaks = new PeakBuilder(this);
        long frames = st.CapFrames, at = 0;
        while (at < frames)
        {
            int n = (int)Math.Min(buf.Length / ch, frames - at);
            st.Read(at, n, buf);
            peaks.Add(buf, n);
            at += n;
        }
        peaks.Finish(frames);
        SavePeaks(frames);
        peaksDone = true;
    }

    /// <summary>Builds both peak levels progressively; the waveform fills in while the file decodes.</summary>
    sealed class PeakBuilder(Clip c)
    {
        long frames; float mn = float.MaxValue, mx = float.MinValue; int inBlock;
        sbyte[] a0 = new sbyte[Math.Max(64, (int)(c.Frames / B0 + 2) * 2)], a1 = new sbyte[Math.Max(16, (int)(c.Frames / B1 + 2) * 2)];

        static sbyte Lo(float v) => (sbyte)Math.Clamp(MathF.Floor(v * 127), -127, 127);
        static sbyte Hi(float v) => (sbyte)Math.Clamp(MathF.Ceiling(v * 127), -127, 127);

        public void Add(float[] buf, int n)
        {
            int ch = c.Channels;
            for (int i = 0; i < n; i++)
            {
                for (int k = 0; k < ch; k++) { float v = buf[i * ch + k]; if (v < mn) mn = v; if (v > mx) mx = v; }
                if (++inBlock == B0) Flush();
            }
            c.pk0 = a0; c.pk1 = a1;
            Volatile.Write(ref c.peakFrames, frames - frames % B0);
        }

        void Flush()
        {
            long b = frames / B0;
            if ((b + 1) * 2 > a0.Length) { Array.Resize(ref a0, a0.Length * 2); }
            a0[b * 2] = Lo(mn); a0[b * 2 + 1] = Hi(mx);
            long b1 = b / (B1 / B0);
            if ((b1 + 1) * 2 > a1.Length) Array.Resize(ref a1, a1.Length * 2);
            if (b % (B1 / B0) == 0) { a1[b1 * 2] = a0[b * 2]; a1[b1 * 2 + 1] = a0[b * 2 + 1]; }
            else { a1[b1 * 2] = Math.Min(a1[b1 * 2], a0[b * 2]); a1[b1 * 2 + 1] = Math.Max(a1[b1 * 2 + 1], a0[b * 2 + 1]); }
            frames += inBlock; inBlock = 0; mn = float.MaxValue; mx = float.MinValue;
        }

        public void Finish(long total)
        {
            if (inBlock > 0) Flush();
            c.pk0 = a0; c.pk1 = a1;
            Volatile.Write(ref c.peakFrames, total);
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

    /// <summary>Opens the first decoder that produces audio; its first chunk is already in buf.</summary>
    ReadFn Open(float[] buf, out int first, out IDisposable owner)
    {
        string ext = System.IO.Path.GetExtension(Path).ToLowerInvariant();
        var tries = new List<Func<(ReadFn, IDisposable)>>();
        if (ext is ".ogg" or ".oga") tries.Add(OpenVorbis);
        if (OperatingSystem.IsWindows()) tries.Add(OpenMediaFoundation);
        else if (ext == ".mp3" && !HasFfmpeg.Value) tries.Add(OpenNLayer);
        tries.Add(OpenFfmpeg);
        if (ext == ".mp3") tries.Add(OpenNLayer);
        string errors = "";
        foreach (var t in tries)
        {
            IDisposable o = null;
            try
            {
                var (read, own) = t(); o = own;
                if (Rate <= 0 || Channels <= 0) throw new Exception("unknown format");
                int got = read(buf, 0, buf.Length - buf.Length % Channels);
                if (got <= 0) throw new Exception("no audio");
                first = got; owner = own;
                return read;
            }
            catch (Exception ex) { try { o?.Dispose(); } catch { } errors += (errors == "" ? "" : " | ") + ex.Message; }
        }
        throw new Exception(errors);
    }

    (ReadFn, IDisposable) OpenVorbis()
    {
        var r = new NVorbis.VorbisReader(Path);
        if (r.Channels > 2) { r.Dispose(); throw new Exception("multichannel"); }
        Rate = r.SampleRate; Channels = r.Channels; Frames = r.TotalSamples; Decoder = "nvorbis";
        return ((b, off, cnt) => r.ReadSamples(b, off, cnt), r);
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
        if (r.Channels > 2) { r.Dispose(); throw new Exception("multichannel"); }
        Rate = r.SampleRate; Channels = Math.Min(2, r.Channels); Decoder = "nlayer";
        return ((b, off, cnt) => r.ReadSamples(b, off, cnt), r);
    }

    // Universal fallback: anything ffmpeg can decode (opus, video containers, multichannel...).
    (ReadFn, IDisposable) OpenFfmpeg()
    {
        int rate = Rate > 0 ? Rate : 48000;
        var psi = new ProcessStartInfo("ffmpeg") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-i", Path, "-vn", "-f", "f32le", "-ac", "2", "-ar", rate.ToString(), "-" }) psi.ArgumentList.Add(a);
        var p = Process.Start(psi);
        var stream = p.StandardOutput.BaseStream;
        var raw = new byte[Chunk * 4];
        Rate = rate; Channels = 2; Decoder = "ffmpeg";
        int Read(float[] b, int offset, int count)
        {
            int r = stream.ReadAtLeast(raw.AsSpan(0, Math.Min(raw.Length, count * 4)), Math.Min(raw.Length, count * 4), false) / 8 * 8;
            Buffer.BlockCopy(raw, 0, b, offset * 4, r);
            return r / 4;
        }
        return (Read, new Killer(p));
    }

    sealed class Killer(Process p) : IDisposable
    {
        public void Dispose() { try { if (!p.HasExited) p.Kill(); } catch { } p.Dispose(); }
    }

    // ---------- waveform ----------

    [ThreadStatic] static float[] scratch;

    /// <summary>Min/max over the frame range [f0, f1) across all channels. Parts without peaks yet read as silence.</summary>
    // ---------- fine peaks ----------
    // Between single samples and B0 blocks the waveform needs something in the middle, otherwise every pixel column
    // reads up to a thousand samples from disk each frame. A clip that is zoomed into gets min/max per BF frames,
    // as 16-bit (quiet material keeps its shape), built once from its samples off the UI thread; a few dozen
    // clips keep theirs, the least recently zoomed ones drop it again.
    const int BF = 64;
    volatile short[] pkF;
    int fineState;                            // 0 none, 1 building, 2 ready
    static readonly LinkedList<Clip> fineLru = new();
    LinkedListNode<Clip> fineNode;

    void WantFine()
    {
        lock (fineLru)
        {
            if (fineNode != null) { fineLru.Remove(fineNode); fineLru.AddFirst(fineNode); return; }
            if (fineState != 0 || !(pcmDone || direct) || Store == null) return;
            fineState = 1;
        }
        Task.Run(() =>
        {
            try
            {
                var st = Store;
                long total = Decoded;
                int ch = st.Channels;
                var a = new short[(int)((total + BF - 1) / BF) * 2];
                var buf = new float[BF * 1024 * ch];
                for (long f = 0; f < total; f += BF * 1024)
                {
                    int n = (int)Math.Min(BF * 1024, total - f);
                    st.Read(f, n, buf.AsSpan(0, n * ch));
                    for (int b = 0; b * BF < n; b++)
                    {
                        int s0 = b * BF * ch, s1 = Math.Min(n, (b + 1) * BF) * ch;
                        float lo = float.MaxValue, hi = float.MinValue;
                        for (int i = s0; i < s1; i++) { float v = buf[i]; if (v < lo) lo = v; if (v > hi) hi = v; }
                        long bi = (f / BF + b) * 2;
                        a[bi] = (short)Math.Clamp(MathF.Floor(lo * 32767), -32767, 32767);
                        a[bi + 1] = (short)Math.Clamp(MathF.Ceiling(hi * 32767), -32767, 32767);
                    }
                }
                pkF = a;
                lock (fineLru)
                {
                    fineState = 2;
                    fineNode = fineLru.AddFirst(this);
                    while (fineLru.Count > 48) { var old = fineLru.Last.Value; fineLru.RemoveLast(); old.pkF = null; old.fineNode = null; old.fineState = 0; }
                }
                Changed?.Invoke();
            }
            catch { lock (fineLru) fineState = 0; }
        });
    }

    /// <summary>Min/max of the frames [f0, f1), from the cheapest level that still shows them truthfully.</summary>
    public void MinMax(double f0, double f1, out float mn, out float mx)
    {
        mn = mx = 0;
        long have = PeakFrames, i0 = Math.Max(0, (long)f0);
        long i1 = Math.Max(i0 + 1, (long)Math.Ceiling(f1));
        long span = i1 - i0;
        var st = Store;
        long dec = Decoded;
        if (span < B0)
        {
            var fine = pkF;
            if (fine == null) WantFine();
            // Between the fine blocks and B0: the fine level (a handful of entries per pixel).
            if (span >= BF && fine != null && i1 <= fine.Length / 2 * (long)BF)
            {
                long fb0 = i0 / BF, fb1 = Math.Max(fb0 + 1, (i1 + BF - 1) / BF);
                int flo = short.MaxValue, fhi = short.MinValue;
                for (long b = fb0; b < fb1; b++) { int l = fine[b * 2], h = fine[b * 2 + 1]; if (l < flo) flo = l; if (h > fhi) fhi = h; }
                mn = flo / 32767f; mx = fhi / 32767f;
                return;
            }
        }
        // Zoomed in to single samples (or the fine level is still being built): read them, when they are on disk.
        if (span < B0 && st != null && i1 <= dec && (span < BF || pkF == null && span < 256))
        {
            int ch = st.Channels, n = (int)span;
            var s = scratch ??= new float[B0 * 2];
            st.Read(i0, n, s.AsSpan(0, n * ch));
            mn = float.MaxValue; mx = float.MinValue;
            for (int i = 0; i < n * ch; i++) { float v = s[i]; if (v < mn) mn = v; if (v > mx) mx = v; }
            return;
        }
        if (i0 >= have) return;
        i1 = Math.Min(i1, have);
        var a = span >= B1 * 2 ? pk1 : pk0;
        int B = span >= B1 * 2 ? B1 : B0;
        long b0 = i0 / B, b1 = Math.Max(b0 + 1, (i1 + B - 1) / B);
        b1 = Math.Min(b1, a.Length / 2);
        if (b0 >= b1) return;
        int lo = 127, hi = -127;
        for (long b = b0; b < b1; b++) { int l = a[b * 2], h = a[b * 2 + 1]; if (l < lo) lo = l; if (h > hi) hi = h; }
        mn = lo / 127f; mx = hi / 127f;
    }
}

/// <summary>
/// A few background workers that decode clips on demand, most urgent first (playback and export before
/// whatever is on screen). Lots of files never mean lots of decoders at once.
/// </summary>
static class Jobs
{
    public static readonly object Gate = new();
    static readonly PriorityQueue<Clip, (int, long)> queue = new();
    static long seq; static int busy;
    // Decoding is CPU-bound and needs only a few chunk buffers per worker, so use most of the machine (at the lowest
    // priority, the UI and the audio thread never wait for it). One extra worker only takes urgent jobs (playback,
    // export), so they never queue behind a long background file.
    static readonly int Workers = Math.Clamp(Environment.ProcessorCount - 2, 2, 24);
    static bool started;

    public static int Queued { get { lock (Gate) return queue.Count; } }
    public static int Busy => Volatile.Read(ref busy);
    public static bool Idle { get { lock (Gate) return queue.Count == 0 && busy == 0; } }

    public static void Enqueue(Clip c, int prio)
    {
        // Called under Gate.
        queue.Enqueue(c, (prio, seq++));
        if (!started)
        {
            started = true;
            for (int i = 0; i < Workers; i++)
                new Thread(() => Loop(false)) { IsBackground = true, Name = "decode " + i, Priority = ThreadPriority.Lowest }.Start();
            new Thread(() => Loop(true)) { IsBackground = true, Name = "decode urgent", Priority = ThreadPriority.BelowNormal }.Start();
        }
        System.Threading.Monitor.PulseAll(Gate);
    }

    static bool Has(bool urgent) => queue.Count > 0 && (!urgent || queue.TryPeek(out _, out var pr) && pr.Item1 == 0);

    static void Loop(bool urgent)
    {
        while (true)
        {
            Clip c;
            lock (Gate)
            {
                while (!Has(urgent)) System.Threading.Monitor.Wait(Gate);
                c = queue.Dequeue();
                busy++;
            }
            try { c.RunJob(); }
            catch { }
            finally { lock (Gate) busy--; }
        }
    }
}

/// <summary>Reads a frame range of a clip from its store. Position is the source frame being read.</summary>
sealed class ArraySource : ISampleProvider
{
    readonly Clip c; readonly long end; long pos;
    public WaveFormat WaveFormat { get; }

    public ArraySource(Clip clip, long from, long end)
    {
        c = clip; this.end = end; pos = Math.Max(0, from);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(clip.Rate, clip.Store?.Channels ?? clip.Channels);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var st = c.Store;
        int ch = WaveFormat.Channels, frames = count / ch;
        if (st == null || st.Channels != ch) { MemoryMarshal.CreateSpan(ref buffer[offset], frames * ch).Clear(); pos += frames; return frames * ch; }
        long left = end - pos;
        if (left <= 0) return 0;
        int n = (int)Math.Min(frames, left);
        // Callers may pass a byte[] aliased as float[] (NAudio WaveBuffer): spans only.
        st.Read(pos, n, MemoryMarshal.CreateSpan(ref buffer[offset], n * ch));
        pos += n;
        return n * ch;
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
