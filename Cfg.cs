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
    public bool CheckUpdates { get; set; } = true;
    public bool AutoInstall { get; set; }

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
    public sealed record Info(Version Version, string Url, string Sha256);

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
        string url = null, sha = null;
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != "Chop.exe") continue;
            url = a.GetProperty("browser_download_url").GetString();
            if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString().StartsWith("sha256:")) sha = d.GetString()[7..];
        }
        return new Info(ver, url, sha);
    }

    /// <summary>Downloads the new exe, verifies it and swaps it in. The new version runs on next start.</summary>
    public static async Task Apply(Info info)
    {
        if (!CanSelfUpdate || info.Url == null) throw new Exception("this build cannot update itself");
        string exe = Exe, tmp = exe + ".new", old = exe + ".old";
        using (var h = Http())
        {
            byte[] data = await h.GetByteArrayAsync(info.Url);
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
        // Only ever remove the folder the installer creates, never an arbitrary one a portable copy sits in.
        if (!dir.EndsWith(@"\Programs\Chop", StringComparison.OrdinalIgnoreCase)) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
        { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }
}
