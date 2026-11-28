using System.Diagnostics;
using System.Globalization;
using SkiaSharp;

namespace Chop;

/// <summary>
/// Decoded visual asset for the canvas: animated GIF/WebP (via native Skia SKCodec),
/// static images (PNG/JPG/BMP), or silent infinitely looped video (MP4/WebM/MOV/MKV via ffmpeg).
/// </summary>
sealed class MediaAsset : IDisposable
{
    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".gif", ".webp", ".png", ".jpg", ".jpeg", ".bmp" };
    static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".webm", ".mov", ".mkv", ".avi", ".m4v", ".flv", ".wmv" };

    public static bool IsImage(string path) => ImageExts.Contains(System.IO.Path.GetExtension(path));
    public static bool IsVideo(string path) => VideoExts.Contains(System.IO.Path.GetExtension(path));
    public static bool IsMedia(string path) => IsImage(path) || IsVideo(path);

    public readonly string Path;
    public string Name => System.IO.Path.GetFileName(Path);
    public volatile int Width, Height;
    public double Fps = 30;
    public volatile bool Ready, Animated, Loading = true;
    public volatile string Error;
    public bool IsVideoFile { get; }

    // Image / GIF / WebP decoded frames
    readonly object sync = new();
    readonly List<(SKImage img, double dur)> frames = new();
    double totalDur;

    // Video streaming state (silent infinite loop via ffmpeg)
    SKImage videoFrame;
    Thread videoThread;
    Process videoProc;
    volatile bool stop, active = true;
    long lastTouchedTick = Environment.TickCount64;

    MediaAsset(string path)
    {
        Path = path;
        IsVideoFile = IsVideo(path);
    }

    public static MediaAsset Create(string path)
    {
        var a = new MediaAsset(path);
        if (a.IsVideoFile)
        {
            a.videoThread = new Thread(a.RunVideo) { IsBackground = true, Name = "chop-video" };
            a.videoThread.Start();
        }
        else
        {
            Task.Run(a.LoadImage);
        }
        return a;
    }

    /// <summary>Marks whether this asset is still referenced on the canvas so deleted videos pause their decoder.</summary>
    public void SetActive(bool on)
    {
        active = on;
        if (on) Volatile.Write(ref lastTouchedTick, Environment.TickCount64);
    }

    /// <summary>Returns the current frame to draw (caller must NOT dispose it; holds a short ref via draw).</summary>
    public SKImage FrameAt(double timeSec, out SKImage ownedCopy)
    {
        ownedCopy = null;
        Volatile.Write(ref lastTouchedTick, Environment.TickCount64);
        lock (sync)
        {
            if (IsVideoFile)
            {
                if (videoFrame == null) return null;
                // Keep a lightweight ref? Skia SKImage isn't refcounted from C#, so draw inside lock or clone via subset?
                // Instead, videoThread never disposes a frame while sync is held; we swap & retire old frames cleanly.
                return videoFrame;
            }
            if (frames.Count == 0) return null;
            if (frames.Count == 1 || totalDur <= 1e-6) return frames[0].img;
            double t = timeSec % totalDur;
            if (t < 0) t += totalDur;
            double acc = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                acc += frames[i].dur;
                if (t < acc) return frames[i].img;
            }
            return frames[^1].img;
        }
    }

    /// <summary>Draws the current frame safely under lock so the video thread never disposes it mid-draw.</summary>
    public bool DrawFrame(SKCanvas c, SKRect dst, SKPaint paint, double timeSec)
    {
        Volatile.Write(ref lastTouchedTick, Environment.TickCount64);
        lock (sync)
        {
            SKImage img = null;
            if (IsVideoFile)
            {
                img = videoFrame;
            }
            else if (frames.Count > 0)
            {
                if (frames.Count == 1 || totalDur <= 1e-6) img = frames[0].img;
                else
                {
                    double t = timeSec % totalDur;
                    if (t < 0) t += totalDur;
                    double acc = 0;
                    img = frames[^1].img;
                    for (int i = 0; i < frames.Count; i++)
                    {
                        acc += frames[i].dur;
                        if (t < acc) { img = frames[i].img; break; }
                    }
                }
            }
            if (img == null) return false;
            c.DrawImage(img, dst, paint);
            return true;
        }
    }

    // ---------- GIF / WebP / static image decoder (native Skia SKCodec) ----------

    void LoadImage()
    {
        try
        {
            using var stream = File.OpenRead(Path);
            using var codec = SKCodec.Create(stream);
            if (codec == null) throw new Exception("unsupported image");

            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            Width = info.Width;
            Height = info.Height;

            int count = Math.Max(1, codec.FrameCount);
            if (count == 1)
            {
                using var bmp = new SKBitmap(info);
                codec.GetPixels(info, bmp.GetPixels());
                var img = SKImage.FromBitmap(bmp);
                lock (sync) { frames.Add((img, 1.0)); totalDur = 1.0; }
                Ready = true;
                Animated = false;
                Loading = false;
                return;
            }

            // Cap huge GIFs at 400 frames to keep RAM bounded while preserving full loops.
            int limit = Math.Min(count, 400);
            var infos = codec.FrameInfo;
            using var canvasBmp = new SKBitmap(info);
            using var prevBmp = new SKBitmap(info);
            using var frameBmp = new SKBitmap(info);
            using var canvas = new SKCanvas(canvasBmp);
            canvas.Clear(SKColors.Transparent);
            Animated = true;

            for (int i = 0; i < limit && !stop; i++)
            {
                var fi = infos[i];
                var opts = new SKCodecOptions(i);
                var prevDisposal = i > 0 ? infos[i - 1].DisposalMethod : SKCodecAnimationDisposalMethod.Keep;

                if (fi.DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious)
                    canvasBmp.CopyTo(prevBmp);

                if (i == 0 || prevDisposal == SKCodecAnimationDisposalMethod.RestoreBackgroundColor)
                    canvas.Clear(SKColors.Transparent);
                else if (prevDisposal == SKCodecAnimationDisposalMethod.RestorePrevious)
                    prevBmp.CopyTo(canvasBmp);

                // Decode frame i into frameBmp (for GIF/WebP, SKCodec composites prior frames when PriorFrame is set,
                // or we blend onto our persistent canvasBmp).
                if (fi.RequiredFrame >= 0 && fi.RequiredFrame < i)
                {
                    frameBmp.Erase(SKColors.Transparent);
                    codec.GetPixels(info, frameBmp.GetPixels(), new SKCodecOptions(i, fi.RequiredFrame));
                    // If SKCodec didn't composite, draw frameBmp over canvasBmp.
                    using var tmp = SKImage.FromBitmap(frameBmp);
                    canvas.DrawImage(tmp, 0, 0);
                }
                else
                {
                    codec.GetPixels(info, canvasBmp.GetPixels(), opts);
                }

                var snap = SKImage.FromBitmap(canvasBmp);
                double dur = (fi.Duration <= 10 ? 100 : fi.Duration) / 1000.0;
                lock (sync)
                {
                    frames.Add((snap, dur));
                    totalDur += dur;
                }
                if (i == 0) Ready = true;
            }
            if (frames.Count > 1 && totalDur > 0) Fps = Math.Round(frames.Count / totalDur, 1);
            Ready = frames.Count > 0;
        }
        catch (Exception ex) { Error = ex.Message; }
        finally { Loading = false; }
    }

    // ---------- Silent looped video decoder (ffmpeg rawvideo BGRA stream) ----------

    void RunVideo()
    {
        try
        {
            var (sw, sh, fps) = ProbeVideo(Path);
            if (sw <= 0 || sh <= 0) { sw = 640; sh = 360; }
            if (fps <= 0 || fps > 120) fps = 30;
            fps = Math.Min(fps, 60.0);

            // Fit within 960x540 (even dimensions) for crisp canvas playback at minimal CPU/RAM.
            double scale = Math.Min(1.0, Math.Min(960.0 / sw, 540.0 / sh));
            int w = Math.Max(2, ((int)Math.Round(sw * scale)) & ~1);
            int h = Math.Max(2, ((int)Math.Round(sh * scale)) & ~1);
            Width = w; Height = h; Fps = Math.Round(fps, 1); Animated = true;

            var psi = new ProcessStartInfo("ffmpeg")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[]
            {
                "-v", "error",
                "-stream_loop", "-1",
                "-i", Path,
                "-an", "-sn", "-dn",
                "-vf", $"scale={w}:{h}:flags=fast_bilinear,fps={fps.ToString("0.###", CultureInfo.InvariantCulture)}",
                "-f", "rawvideo",
                "-pix_fmt", "bgra",
                "-"
            }) psi.ArgumentList.Add(a);

            var proc = Process.Start(psi) ?? throw new Exception("ffmpeg not found");
            videoProc = proc;
            // Drain stderr asynchronously so ffmpeg never blocks on a full pipe.
            _ = Task.Run(() => { try { proc.StandardError.ReadToEnd(); } catch { } });

            var stream = proc.StandardOutput.BaseStream;
            int frameBytes = w * h * 4;
            var buf = new byte[frameBytes];
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);

            double period = 1.0 / fps;
            var clock = Stopwatch.StartNew();
            double nextDue = 0;

            while (!stop)
            {
                // Pause reading while deleted/undone off-canvas so it uses 0% CPU.
                if (!active)
                {
                    Thread.Sleep(50);
                    nextDue = clock.Elapsed.TotalSeconds;
                    continue;
                }

                int got = 0;
                while (got < frameBytes && !stop)
                {
                    int n = stream.Read(buf, got, frameBytes - got);
                    if (n <= 0) break;
                    got += n;
                }
                if (got < frameBytes || stop) break;

                SKImage nextImg;
                unsafe
                {
                    fixed (byte* ptr = buf)
                        nextImg = SKImage.FromPixelCopy(info, (IntPtr)ptr, w * 4);
                }
                if (nextImg == null) continue;

                SKImage old;
                lock (sync) { old = videoFrame; videoFrame = nextImg; }
                old?.Dispose();

                if (!Ready) { Ready = true; Loading = false; nextDue = clock.Elapsed.TotalSeconds; }

                // Pace frames smoothly at native video FPS.
                nextDue += period;
                double wait = nextDue - clock.Elapsed.TotalSeconds;
                if (wait > 0.002) Thread.Sleep((int)(wait * 1000));
                else if (wait < -0.25) nextDue = clock.Elapsed.TotalSeconds; // catch up cleanly after stall
            }

            if (!Ready && !stop) Error = "can't decode video";
        }
        catch (Exception ex) { Error = ex.Message; }
        finally
        {
            Loading = false;
            KillVideoProc();
        }
    }

    static (int w, int h, double fps) ProbeVideo(string path)
    {
        try
        {
            var psi = new ProcessStartInfo("ffprobe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height,r_frame_rate", "-of", "csv=p=0", path })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            string line = p.StandardOutput.ReadLine() ?? "";
            p.WaitForExit(3000);
            var parts = line.Trim().Split(',');
            if (parts.Length >= 2 && int.TryParse(parts[0], out int w) && int.TryParse(parts[1], out int h))
            {
                double fps = 30;
                if (parts.Length >= 3)
                {
                    var fr = parts[2].Split('/');
                    if (fr.Length == 2 && double.TryParse(fr[0], CultureInfo.InvariantCulture, out double num) && double.TryParse(fr[1], CultureInfo.InvariantCulture, out double den) && den > 0)
                        fps = num / den;
                    else if (double.TryParse(parts[2], CultureInfo.InvariantCulture, out double f))
                        fps = f;
                }
                return (w, h, fps);
            }
        }
        catch { }
        return (0, 0, 30);
    }

    void KillVideoProc()
    {
        var p = Interlocked.Exchange(ref videoProc, null);
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(); } catch { }
        try { p.Dispose(); } catch { }
    }

    public void Dispose()
    {
        stop = true;
        KillVideoProc();
        lock (sync)
        {
            videoFrame?.Dispose(); videoFrame = null;
            foreach (var (img, _) in frames) img?.Dispose();
            frames.Clear();
        }
    }
}
