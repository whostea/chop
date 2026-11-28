using System.Drawing.Imaging;
using System.Text;
using NAudio.Wave;

namespace Chop;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; // keep GC pauses off the audio thread
        if (args.Length == 1 && args[0] == "--uninstall") { Updater.Uninstall(); return 0; }
        try
        {
            // Headless checks (no screen capture, no sound):
            //   --selftest in outDir   builds a project, exports it several ways, plays muted, writes report.txt
            //   --shot in out.png      renders the window into an image
            if (args.Length >= 3 && args[0] == "--selftest") return SelfTest(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--shot") return Shot(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--updatetest") return UpdateTest(args[2]);
        }
        catch (Exception ex)
        {
            File.WriteAllText(args[2] + ".err.txt", ex.ToString());
            return 1;
        }
        Updater.Cleanup();
        var form = new MainForm();
        form.EnableUpdateCheck();
        var files = args.Where(File.Exists).ToArray();
        if (files.Length > 0) form.Shown += (_, _) => _ = form.LoadFiles(files, 0, 0);
        Application.Run(form);
        return 0;
    }

    static MainForm Offscreen()
    {
        var form = new MainForm { StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000), ShowInTaskbar = false };
        form.Show();
        return form;
    }

    static void Add(MainForm form, string path, int track, double time)
    {
        var t = form.LoadFiles(new[] { path }, track, time);
        while (!t.IsCompleted) { Application.DoEvents(); Thread.Sleep(5); }
        form.TestWaitLoaded();
    }

    static void Pump(double sec)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < sec) { Application.DoEvents(); Thread.Sleep(1); }
    }

    static int SelfTest(string input, string outDir)
    {
        Directory.CreateDirectory(outDir);
        Cfg.I.ExportDir = outDir; Cfg.I.Format = "WAV"; Cfg.I.Normalize = false; // not saved
        var sb = new StringBuilder();
        var form = Offscreen();
        var v = form.View; var p = v.P;
        string Dur(string f) { using var r = new AudioFileReader(f); return $"{Path.GetFileName(f)} = {r.TotalTime.TotalSeconds:0.000} s"; }
        void Line(string s) => sb.AppendLine(s);

        Add(form, input, 0, 0);
        double full = p.End;
        Line($"loaded: end {full:0.000} s, rate {p.Rate}");
        Line("whole: " + Dur(form.ExportFile()));

        form.TestSpeed(1.25, false);
        Line($"nightcore 1.25: end {p.End:0.000} (expect {full / 1.25:0.000}); " + Dur(form.ExportFile()));
        form.TestSpeed(1.25, true);
        Line($"keep pitch 1.25: end {p.End:0.000}; " + Dur(form.ExportFile()));
        form.TestSpeed(1, false);

        p.Cursor = 10; v.Split();
        Line($"split at 10: items {p.Items.Count()}");
        foreach (var i in p.Items) i.Selected = i.Pos >= 10;
        v.DeleteSelected();
        Line($"deleted tail: end {p.End:0.000} (expect 10)");
        p.Undo();
        Line($"undo: items {p.Items.Count()}, end {p.End:0.000}");
        p.Redo();
        Line($"redo: items {p.Items.Count()}, end {p.End:0.000}");

        Add(form, input, 1, 5);
        form.TestItemVol(-6);
        Line($"second track at 5 s, -6 dB: tracks {p.Tracks.Count}, end {p.End:0.000} (expect {5 + full:0.000})");
        Line("mix all: " + Dur(form.ExportFile()));
        p.TimeA = 2; p.TimeB = 8; p.Touch();
        Line("time selection 2..8: " + Dur(form.ExportFile()));
        Cfg.I.Format = "MP3";
        var mf = new MainForm(); // picks the format up from settings
        mf.Dispose();

        // Muted playback: does the position advance in real time, does the loop stay inside its range?
        form.TestPlayer.Mute = true;
        p.TimeA = p.TimeB = 0; p.Cursor = 0;
        form.TestPlay(); Pump(0.3);
        double p0 = form.TestPlayer.Pos; Pump(2);
        double p1 = form.TestPlayer.Pos;
        Line($"play: advanced {p1 - p0:0.00} s in 2.00 s via {form.TestPlayer.Backend}, err {form.TestPlayer.LastError}");
        form.TestPlay();
        p.TimeA = 2; p.TimeB = 3; p.Cursor = 2; form.TestLoop(true);
        form.TestPlay();
        double lo = 99, hi = -1; var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 2.6) { Application.DoEvents(); double q = form.TestPlayer.Pos; lo = Math.Min(lo, q); hi = Math.Max(hi, q); Thread.Sleep(2); }
        Line($"loop 2..3 for 2.6 s: position stayed in [{lo:0.00}, {hi:0.00}], still playing {form.TestPlayer.Playing}");
        form.TestPlay();
        Line($"max redraw {v.MaxDrawMs:0.0} ms, version {Updater.Current}");
        File.WriteAllText(Path.Combine(outDir, "report.txt"), sb.ToString());
        form.Close();
        return 0;
    }

    // --updatetest x report.txt : check GitHub for a newer release and swap this exe for it.
    static int UpdateTest(string report)
    {
        var info = Task.Run(Updater.Check).Result;
        if (info == null) { File.WriteAllText(report, $"current {Updater.Current}: up to date"); return 0; }
        Task.Run(() => Updater.Apply(info)).Wait();
        File.WriteAllText(report, $"current {Updater.Current} -> {info.Version}, sha256 from release: {info.Sha256 != null}, swapped");
        return 0;
    }

    static int Shot(string input, string png)
    {
        Cfg.I.ExportDir = Path.GetDirectoryName(png);
        var form = Offscreen();
        var v = form.View; var p = v.P;
        Add(form, input, 0, 0);
        p.Cursor = 22; v.Split();
        p.Items.Last().Pos += 4;
        Add(form, input, 1, 12);
        form.TestSpeed(1.25, false);
        p.Tracks[1].VolDb = -6;
        p.TimeA = 15; p.TimeB = 34; p.Cursor = 15; p.Touch();
        v.FitAll();
        v.SelectAll(false); // also refreshes the bar texts
        Application.DoEvents();
        using var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height, PixelFormat.Format24bppRgb);
        // Paint each child into the bitmap; avoids capturing the screen.
        foreach (Control k in form.Controls) DrawTree(k, bmp, Point.Empty);
        bmp.Save(png, ImageFormat.Png);
        using (var sf = new SettingsForm(null, _ => Task.CompletedTask) { StartPosition = FormStartPosition.Manual, Location = new Point(-5000, -5000) })
        {
            sf.Show(); Application.DoEvents();
            using var sb = new Bitmap(sf.Width, sf.Height, PixelFormat.Format24bppRgb);
            sf.DrawToBitmap(sb, new Rectangle(Point.Empty, sf.Size));
            sb.Save(png + ".settings.png", ImageFormat.Png);
        }
        form.Close();
        return 0;
    }

    static void DrawTree(Control c, Bitmap bmp, Point origin)
    {
        var r = new Rectangle(origin.X + c.Left, origin.Y + c.Top, c.Width, c.Height);
        if (c.Visible) c.DrawToBitmap(bmp, r);
        foreach (Control k in c.Controls) DrawTree(k, bmp, r.Location);
    }
}
