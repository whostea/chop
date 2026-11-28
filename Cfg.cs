using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Chop;

/// <summary>User settings, stored as JSON in %APPDATA%\Chop\settings.json.</summary>
sealed class Cfg
{
    public string ExportDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Chop");
    public string Format { get; set; } = "WAV";
    public int WavBits { get; set; } = 24;
    public int Mp3Kbps { get; set; } = 320;
    public bool Normalize { get; set; }
    public bool CheckUpdates { get; set; } = true;
    public bool AutoInstall { get; set; }

    static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Chop", "settings.json");
    public static Cfg I = Load();

    static Cfg Load()
    {
        try { return JsonSerializer.Deserialize<Cfg>(File.ReadAllText(File_)) ?? new Cfg(); }
        catch { return new Cfg(); }
    }

    public void Save()
    {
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
/// (a running exe can be renamed, so the swap needs no helper process).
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
    /// <summary>A dev build (Chop.dll next to the exe) must not overwrite itself with a release.</summary>
    public static bool CanSelfUpdate => !File.Exists(Path.ChangeExtension(Exe, ".dll"));

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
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
        foreach (var a in root.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != "Chop.exe") continue;
            string sha = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String && d.GetString().StartsWith("sha256:") ? d.GetString()[7..] : null;
            return new Info(ver, a.GetProperty("browser_download_url").GetString(), sha);
        }
        return null;
    }

    /// <summary>Downloads the new exe, verifies it and swaps it in. The new version runs on next start.</summary>
    public static async Task Apply(Info info)
    {
        if (!CanSelfUpdate) throw new Exception("this is a development build");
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
        Application.Exit();
    }

    /// <summary>Remove the leftover from a previous update.</summary>
    public static void Cleanup()
    {
        try { File.Delete(Exe + ".old"); } catch { }
        try { File.Delete(Exe + ".new"); } catch { }
    }

    // ---------- uninstall (the installer registers "Chop.exe --uninstall") ----------

    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Chop";

    public static void Uninstall()
    {
        string dir = Path.GetDirectoryName(Exe);
        bool installed = dir.EndsWith(@"\Programs\Chop", StringComparison.OrdinalIgnoreCase);
        if (MessageBox.Show(installed ? "Remove Chop from this computer?" : "This is a portable copy. Remove its shortcuts and registry entry?",
                "Chop", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var lnk in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Chop.lnk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Chop.lnk"),
        })
            try { File.Delete(lnk); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        if (!installed) return;
        // The exe cannot delete itself while running: let cmd remove the folder a moment later.
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"{dir}\"")
        { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
    }
}

/// <summary>Settings dialog: export options and updates.</summary>
sealed class SettingsForm : Form
{
    public SettingsForm(Updater.Info pending, Func<Updater.Info, Task> install)
    {
        float s = DeviceDpi / 96f;
        Text = "Chop settings"; BackColor = Th.Panel; ForeColor = Th.Text; Font = Th.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false; ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size((int)(460 * s), (int)(330 * s));
        var cfg = Cfg.I;
        int y = (int)(16 * s), x0 = (int)(16 * s), x1 = (int)(150 * s), rowH = (int)(34 * s), w = ClientSize.Width - x1 - x0;

        Label L(string t, int yy) { var l = new Label { Text = t, AutoSize = true, Location = new Point(x0, yy + (int)(4 * s)), ForeColor = Th.Dim }; Controls.Add(l); return l; }
        Button B(string t, int xx, int yy, int ww)
        {
            var b = new Button { Text = t, FlatStyle = FlatStyle.Flat, BackColor = Th.Ctl, ForeColor = Th.Text, Location = new Point(xx, yy), Size = new Size(ww, (int)(26 * s)) };
            b.FlatAppearance.BorderColor = Th.CtlHot; Controls.Add(b); return b;
        }
        ComboBox C(int yy, object[] items, object sel)
        {
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Th.Ctl, ForeColor = Th.Text, Location = new Point(x1, yy), Width = (int)(120 * s) };
            c.Items.AddRange(items); c.SelectedItem = sel; if (c.SelectedIndex < 0) c.SelectedIndex = 0;
            Controls.Add(c); return c;
        }
        CheckBox K(string t, int yy, bool on) { var c = new CheckBox { Text = t, AutoSize = true, Checked = on, Location = new Point(x0, yy) }; Controls.Add(c); return c; }

        L("Export folder", y);
        var dir = new TextBox { Text = cfg.ExportDir, BackColor = Th.Ctl, ForeColor = Th.Text, BorderStyle = BorderStyle.FixedSingle, Location = new Point(x1, y), Width = w - (int)(40 * s) };
        Controls.Add(dir);
        B("…", x1 + w - (int)(34 * s), y - 1, (int)(34 * s)).Click += (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = dir.Text };
            if (d.ShowDialog(this) == DialogResult.OK) dir.Text = d.SelectedPath;
        };
        y += rowH;
        L("Format", y); var fmt = C(y, new object[] { "WAV", "MP3" }, cfg.Format); y += rowH;
        L("WAV bit depth", y); var bits = C(y, new object[] { 16, 24 }, cfg.WavBits); y += rowH;
        L("MP3 bitrate, kbps", y); var kbps = C(y, new object[] { 128, 192, 256, 320 }, cfg.Mp3Kbps); y += rowH + (int)(8 * s);

        var chk = K("Check for updates on start", y, cfg.CheckUpdates); y += (int)(26 * s);
        var auto = K("Install updates automatically", y, cfg.AutoInstall); y += (int)(34 * s);
        var status = new Label { AutoSize = true, Location = new Point(x0 + (int)(150 * s), y + (int)(5 * s)), ForeColor = Th.Dim, Text = "version " + Updater.Current };
        Controls.Add(status);
        var check = B("Check now", x0, y, (int)(140 * s));
        Updater.Info found = pending;
        void Show(Updater.Info i)
        {
            found = i;
            status.Text = i == null ? $"version {Updater.Current} — up to date" : $"version {Updater.Current} → {i.Version} available";
            check.Text = i == null ? "Check now" : "Update and restart";
        }
        if (pending != null) Show(pending);
        check.Click += async (_, _) =>
        {
            check.Enabled = false;
            try
            {
                if (found == null) { status.Text = "checking…"; Show(await Updater.Check()); }
                else { status.Text = "downloading…"; await install(found); }
            }
            catch (Exception ex) { status.Text = "failed: " + ex.Message; }
            check.Enabled = true;
        };

        var ok = B("OK", ClientSize.Width - (int)(196 * s), ClientSize.Height - (int)(42 * s), (int)(86 * s));
        var cancel = B("Cancel", ClientSize.Width - (int)(102 * s), ClientSize.Height - (int)(42 * s), (int)(86 * s));
        ok.DialogResult = DialogResult.OK; cancel.DialogResult = DialogResult.Cancel;
        AcceptButton = ok; CancelButton = cancel;
        FormClosing += (_, _) =>
        {
            if (DialogResult != DialogResult.OK) return;
            cfg.ExportDir = string.IsNullOrWhiteSpace(dir.Text) ? cfg.ExportDir : dir.Text.Trim();
            cfg.Format = (string)fmt.SelectedItem; cfg.WavBits = (int)bits.SelectedItem; cfg.Mp3Kbps = (int)kbps.SelectedItem;
            cfg.CheckUpdates = chk.Checked; cfg.AutoInstall = auto.Checked;
            cfg.Save();
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        MainForm.DwmSetWindowAttribute(Handle, 20, ref on, 4);
    }
}
