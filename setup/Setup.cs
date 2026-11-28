using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ChopSetup;

/// <summary>
/// Per-user installer (no admin rights): copies Chop.exe into %LOCALAPPDATA%\Programs\Chop,
/// creates shortcuts and registers an uninstall entry. The app updates itself afterwards.
/// Silent mode for scripts: ChopSetup.exe /S [/D=dir] [/noshortcuts] [/noreg] [/norun]
/// </summary>
static class Program
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Chop";
    static readonly Color Bg = Color.FromArgb(21, 23, 27), Ctl = Color.FromArgb(34, 37, 44), Text = Color.FromArgb(205, 209, 217), Dim = Color.FromArgb(110, 117, 130), Accent = Color.FromArgb(255, 92, 147);

    static string Version
    {
        get { var v = Assembly.GetExecutingAssembly().GetName().Version; return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}"; }
    }

    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Chop");
        bool silent = false, shortcuts = true, reg = true, run = true;
        foreach (string a in args)
        {
            if (a.Equals("/S", StringComparison.OrdinalIgnoreCase)) silent = true;
            else if (a.StartsWith("/D=", StringComparison.OrdinalIgnoreCase)) dir = a[3..].Trim('"');
            else if (a.Equals("/noshortcuts", StringComparison.OrdinalIgnoreCase)) shortcuts = false;
            else if (a.Equals("/noreg", StringComparison.OrdinalIgnoreCase)) reg = false;
            else if (a.Equals("/norun", StringComparison.OrdinalIgnoreCase)) run = false;
        }
        if (silent)
        {
            try { Install(dir, shortcuts, shortcuts, reg); if (run) Launch(dir); return 0; }
            catch { return 1; }
        }
        string shot = args.FirstOrDefault(a => a.StartsWith("/shot=", StringComparison.OrdinalIgnoreCase));
        if (shot != null)
        {
            // Render the dialog into an image instead of showing it (used to check the layout).
            using var f = new SetupForm(dir) { StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000), ShowInTaskbar = false };
            f.Show(); Application.DoEvents();
            using var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(Point.Empty, f.Size));
            bmp.Save(shot[6..].Trim('"'));
            return 0;
        }
        Application.Run(new SetupForm(dir));
        return 0;
    }

    public static void Install(string dir, bool desktop, bool startMenu, bool reg)
    {
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "Chop.exe");
        // A running Chop.exe cannot be overwritten but can be renamed out of the way.
        if (File.Exists(exe)) File.Move(exe, exe + ".old", true);
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("Chop.exe"))
        using (var dst = File.Create(exe))
            src.CopyTo(dst);
        if (startMenu) Shortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Chop.lnk"), exe);
        if (desktop) Shortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Chop.lnk"), exe);
        if (!reg) return;
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", "Chop");
        k.SetValue("DisplayVersion", Version);
        k.SetValue("Publisher", "whostea");
        k.SetValue("DisplayIcon", exe);
        k.SetValue("InstallLocation", dir);
        k.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        k.SetValue("URLInfoAbout", "https://github.com/whostea/chop");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        k.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
    }

    static void Shortcut(string lnk, string target)
    {
        dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        dynamic s = sh.CreateShortcut(lnk);
        s.TargetPath = target;
        s.WorkingDirectory = Path.GetDirectoryName(target);
        s.Description = "Chop audio trimmer";
        s.Save();
    }

    public static void Launch(string dir) => Process.Start(new ProcessStartInfo(Path.Combine(dir, "Chop.exe")) { UseShellExecute = true });

    sealed class SetupForm : Form
    {
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        public SetupForm(string dir)
        {
            float s = DeviceDpi / 96f;
            base.Text = "Chop Setup"; BackColor = Bg; ForeColor = Program.Text; Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen; AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size((int)(420 * s), (int)(230 * s));
            try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
            int x = (int)(24 * s);
            Controls.Add(new Label { Text = "Chop " + Version, Font = new Font("Segoe UI Semibold", 16f), AutoSize = true, Location = new Point(x, (int)(20 * s)) });
            var where = new Label { Text = "Installs for the current user into\n" + dir, ForeColor = Dim, AutoSize = true, Location = new Point(x, (int)(62 * s)) };
            Controls.Add(where);
            var desk = new CheckBox { Text = "Desktop shortcut", Checked = true, AutoSize = true, Location = new Point(x, (int)(110 * s)) };
            var run = new CheckBox { Text = "Run Chop when done", Checked = true, AutoSize = true, Location = new Point(x, (int)(136 * s)) };
            Controls.Add(desk); Controls.Add(run);
            var go = new Button { Text = "Install", FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.FromArgb(14, 15, 18), Size = new Size((int)(120 * s), (int)(34 * s)) };
            go.FlatAppearance.BorderSize = 0;
            go.Location = new Point(ClientSize.Width - go.Width - x, ClientSize.Height - go.Height - (int)(20 * s));
            Controls.Add(go);
            AcceptButton = go;
            go.Click += (_, _) =>
            {
                try
                {
                    Install(dir, desk.Checked, true, true);
                    if (run.Checked) Launch(dir);
                    Close();
                }
                catch (Exception ex) { MessageBox.Show(this, "Installation failed: " + ex.Message, "Chop Setup"); }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int on = 1;
            DwmSetWindowAttribute(Handle, 20, ref on, 4);
        }
    }
}
