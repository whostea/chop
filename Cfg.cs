using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Chop;

/// <summary>User settings, stored as JSON in the per-user application data folder.</summary>
sealed class Cfg
{
    public string ExportDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Chop");
    public string Format { get; set; } = "WAV";
    public int WavBits { get; set; } = 24;
    public int Mp3Kbps { get; set; } = 320;
    public bool Normalize { get; set; }
    public bool Loop { get; set; }
    public double MonitorDb { get; set; }
    public bool BackgroundFft { get; set; } = true;
    public bool CheckUpdates { get; set; } = true;
    public bool AutoInstall { get; set; }
    /// <summary>Snapping to edges, markers and rows (Shift inverts it while dragging).</summary>
    public bool Snap { get; set; }
    /// <summary>Budget for decoded audio on disk (%LOCALAPPDATA%\Chop\cache); waveform peaks are kept regardless.</summary>
    public double CacheGb { get; set; } = 20;

    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Chop", "settings.json");
    public static Cfg I = Load();

    static Cfg Load()
    {
        try { return JsonSerializer.Deserialize<Cfg>(File.ReadAllText(File_)) ?? new Cfg(); }
        catch { return new Cfg(); }
    }

    /// <summary>Tests set this so they never touch the user's real settings.</summary>
    public static bool ReadOnly;

    public void Save()
    {
        if (ReadOnly) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_));
            File.WriteAllText(File_, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

/// <summary>
/// Self-update from GitHub releases: the latest release's Chop.exe replaces the running exe
/// (a running exe can be renamed, so the swap needs no helper process). Windows only; other
/// systems are pointed at the releases page.
/// </summary>
static class Updater
{
    public const string Repo = "whostea/chop";
    public static string ReleasesPage => $"https://github.com/{Repo}/releases";
    public sealed record Info(Version Version, string Url, string Sha256, string GzUrl);

    /// <summary>Download progress for the UI: bytes so far, total (0 = unknown yet), bytes per second.</summary>
    public static long Got, Total; public static double Speed;

    public static Version Current
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version; return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
    }

    static string Exe => Environment.ProcessPath;
    /// <summary>Only a published single-file Windows exe replaces itself; a dev build (Chop.dll next to it) must not.</summary>
    public static bool CanSelfUpdate => OperatingSystem.IsWindows() && !File.Exists(Path.ChangeExtension(Exe, ".dll"));

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Chop-Updater");
        return h;
    }

    /// <summary>Returns the newer release, or null when up to date.</summary>
    public static async Task<Info> Check()
    {
        using var h = Http();
        using var doc = JsonDocument.Parse(await h.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
        var root = doc.RootElement;
        if (!Version.TryParse(root.GetProperty("tag_name").GetString().TrimStart('v'), out var ver) || ver <= Current) return null;
        string url = null, sha = null, gz = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            string name = a.GetProperty("name").GetString();
            if (name == "Chop.exe.gz") { gz = a.GetProperty("browser_download_url").GetString(); continue; }
            if (name != "Chop.exe") continue;
            url = a.GetProperty("browser_download_url").GetString();
            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString().StartsWith("sha256:")) sha = d.GetString()[7..];
        }
        return new Info(ver, url, sha, gz);
    }

    const int Piece = 512 * 1024, Workers = 8;

    /// <summary>
    /// GitHub's download servers can be very slow on a single connection (tens of KB/s) while another
    /// connection to the same file is fast, so the file is fetched in small ranges by several connections
    /// at once. A range that stalls is abandoned and fetched again, so one slow server never holds it up.
    /// </summary>
    static async Task<byte[]> Fetch(string url, CancellationToken ct)
    {
        using var h = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = Workers * 2, PooledConnectionLifetime = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Chop-Updater");
        Got = 0; Total = 0; Speed = 0;
        // Follow the redirect once to the storage URL and learn the size.
        long len; string real;
        using (var head = new HttpRequestMessage(HttpMethod.Get, url))
        {
            head.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct); cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var r = await h.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            r.EnsureSuccessStatusCode();
            len = r.Content.Headers.ContentRange?.Length ?? r.Content.Headers.ContentLength ?? 0;
            real = r.RequestMessage?.RequestUri?.ToString() ?? url;
        }
        if (len <= 0) throw new Exception("server did not report the file size");
        Total = len;
        var data = new byte[len];
        int pieces = (int)((len + Piece - 1) / Piece), next = 0;
        var done = new int[pieces];
        var have = new long[pieces]; // most bytes any connection has received for each piece
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastGot = 0; double lastT = 0; int finished = 0;
        // Cancelled once every piece is in, so duplicate fetches of the last pieces stop at once.
        using var all = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task<bool> One(int i)
        {
            long a = (long)i * Piece, b = Math.Min(len, a + Piece) - 1;
            using var req = new HttpRequestMessage(HttpMethod.Get, real);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(a, b);
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(all.Token);
            stall.CancelAfter(TimeSpan.FromSeconds(12));
            long got = 0;
            try
            {
                using var r = await h.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if ((int)r.StatusCode != 206) return false;
                using var s = await r.Content.ReadAsStreamAsync(stall.Token);
                var buf = new byte[64 * 1024];
                while (a + got <= b)
                {
                    int n = await s.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, b - a - got + 1)), stall.Token);
                    if (n <= 0) break;
                    Buffer.BlockCopy(buf, 0, data, (int)(a + got), n);
                    got += n;
                    // Progress is the furthest any connection got in this piece, so a duplicate fetch never counts twice.
                    for (long hv = Interlocked.Read(ref have[i]); got > hv; hv = Interlocked.Read(ref have[i]))
                        if (Interlocked.CompareExchange(ref have[i], got, hv) == hv) { Interlocked.Add(ref Got, got - hv); break; }
                    stall.CancelAfter(TimeSpan.FromSeconds(8)); // fine while bytes keep coming
                }
                if (a + got == b + 1)
                {
                    if (Interlocked.Exchange(ref done[i], 1) == 0 && Interlocked.Increment(ref finished) == pieces) all.Cancel();
                    return true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            return false;
        }

        async Task Worker()
        {
            while (true)
            {
                int i = Interlocked.Increment(ref next) - 1;
                if (i >= pieces)
                {
                    // Nothing new left: help with a piece another worker is still stuck on.
                    int open = Array.FindIndex(done, d => Volatile.Read(ref d) == 0);
                    if (open < 0) return;
                    i = open;
                }
                for (int tries = 0; Volatile.Read(ref done[i]) == 0; tries++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (all.IsCancellationRequested) return;
                    if (await One(i)) break;
                    if (tries > 20) throw new Exception("download keeps failing");
                }
                double t = sw.Elapsed.TotalSeconds;
                if (t - lastT > 0.5) { long g = Interlocked.Read(ref Got); Speed = (g - lastGot) / (t - lastT); lastGot = g; lastT = t; }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Run(Worker, ct)));
        if (finished != pieces) throw new Exception("download incomplete");
        Got = len;
        return data;
    }

    /// <summary>Downloads the new exe (compressed when the release has it), verifies it and swaps it in. The new version runs on next start.</summary>
    public static async Task Apply(Info info, CancellationToken ct = default)
    {
        if (!CanSelfUpdate || info.Url == null) throw new Exception("this build cannot update itself");
        string exe = Exe, tmp = exe + ".new", old = exe + ".old";
        {
            byte[] data;
            if (info.GzUrl != null)
            {
                var packed = await Fetch(info.GzUrl, ct);
                using var gz = new System.IO.Compression.GZipStream(new MemoryStream(packed), System.IO.Compression.CompressionMode.Decompress);
                using var ms = new MemoryStream();
                gz.CopyTo(ms);
                data = ms.ToArray();
            }
            else data = await Fetch(info.Url, ct);
            if (data.Length < 1024 || data[0] != 'M' || data[1] != 'Z') throw new Exception("downloaded file is not an executable");
            if (info.Sha256 != null && !Convert.ToHexString(SHA256.HashData(data)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new Exception("checksum mismatch");
            await File.WriteAllBytesAsync(tmp, data);
        }
        File.Move(exe, old, true);
        try { File.Move(tmp, exe); }
        catch { File.Move(old, exe); throw; }
    }

    public static void Restart()
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Exe) { UseShellExecute = true });
        Environment.Exit(0);
    }

    /// <summary>
    /// Double-clicking a .chop file opens it in the installed Chop (per user, HKCU, no admin). Only the installed
    /// copy registers itself, so a portable or test copy never steals the association. Written only when it changed.
    /// </summary>
    public static void RegisterProjectType()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string exe = Exe;
            if (!Path.GetDirectoryName(exe).EndsWith(@"\Programs\Chop", StringComparison.OrdinalIgnoreCase)) return;
            string cmd = $"\"{exe}\" \"%1\"";
            using var root = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            using (var k = root.OpenSubKey(@"Chop.Project\shell\open\command"))
                if (k?.GetValue(null) as string == cmd) return;
            using (var ext = root.CreateSubKey(".chop")) ext.SetValue(null, "Chop.Project");
            using (var t = root.CreateSubKey("Chop.Project"))
            {
                t.SetValue(null, "Chop project");
                using (var i = t.CreateSubKey("DefaultIcon")) i.SetValue(null, $"\"{exe}\",0");
                using (var c = t.CreateSubKey(@"shell\open\command")) c.SetValue(null, cmd);
            }
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED: Explorer picks up the icon
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

    /// <summary>Remove the leftover from a previous update.</summary>
    public static void Cleanup()
    {
        try { File.Delete(Exe + ".old"); } catch { }
        try { File.Delete(Exe + ".new"); } catch { }
    }

    /// <summary>
    /// "Chop.exe --uninstall", registered by the installer. Windows' Installed apps page asks for
    /// confirmation itself, so this just removes shortcuts, the registry entry and the install folder.
    /// </summary>
    public static void Uninstall()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.GetDirectoryName(Exe);
        foreach (var lnk in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Chop.lnk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Chop.lnk"),
        })
            try { File.Delete(lnk); } catch { }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Chop", false); } catch { }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\Chop.Project", false); } catch { }
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\.chop", false); } catch { }
        // Only ever remove the folder the installer creates, never an arbitrary one a portable copy sits in.
        if (!dir.EndsWith(@"\Programs\Chop", StringComparison.OrdinalIgnoreCase)) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
        { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }
}
