using System.Drawing.Imaging;

namespace Chop;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; // keep GC pauses off the audio thread
        try
        {
            // Headless checks:
            //   --render in out.(wav|mp3) speed keepPitch(0|1) semis [fromFrac toFrac]
            //   --shot in out.png
            if (args.Length >= 6 && args[0] == "--render") return Render(args);
            if (args.Length >= 3 && args[0] == "--shot") return Shot(args);
            if (args.Length >= 3 && args[0] == "--playtest") return PlayTest(args);
        }
        catch (Exception ex)
        {
            File.WriteAllText(args[2] + ".err.txt", ex.ToString());
            return 1;
        }
        var form = new MainForm();
        if (args.Length > 0 && File.Exists(args[0])) form.Shown += (_, _) => form.LoadFile(args[0]);
        Application.Run(form);
        return 0;
    }

    static int Render(string[] a)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var c = Task.Run(() => Clip.Open(a[1])).Result;
        long openMs = sw.ElapsedMilliseconds;
        c.LoadTask.Wait(); c.Finish();
        long loadMs = sw.ElapsedMilliseconds;
        var fx = new Fx(double.Parse(a[3]), a[4] == "1", int.Parse(a[5]), true, false);
        long s = 0, e = c.Frames;
        if (a.Length >= 8) { s = (long)(c.Frames * double.Parse(a[6])); e = (long)(c.Frames * double.Parse(a[7])); }
        sw.Restart();
        fx.RenderToFile(c, s, e, a[2], default);
        long renderMs = sw.ElapsedMilliseconds;
        File.WriteAllText(a[2] + ".txt", $"src {c.Frames} frames {c.Rate} Hz {c.Channels} ch, open {openMs} ms, full decode {loadMs} ms, err {c.Error}\nrender+write {renderMs} ms, peak mem {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MB\n");
        return 0;
    }

    // --playtest in out.txt : muted playback with timing stats, window shown on screen.
    static int PlayTest(string[] a)
    {
        // Undo the session volume an earlier waveOut-based test build set to zero.
        using (var w = new NAudio.Wave.WaveOutEvent()) { w.Init(new NAudio.Wave.SilenceProvider(new NAudio.Wave.WaveFormat(44100, 16, 2))); w.Volume = 1f; }
        var form = new MainForm { ShowInTaskbar = false };
        form.Show();
        var c = Task.Run(() => Clip.Open(a[1])).Result;
        form.SetClip(c);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("while loading:   " + form.TestPlay(0.0, 4, false));
        c.LoadTask.Wait();
        for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(20); }
        sb.AppendLine("loaded, no sel:  " + form.TestPlay(0.5, 5, false));
        sb.AppendLine("loaded, with sel:" + form.TestPlay(0.3, 5, true));
        form.TestFx(1.25, false);
        sb.AppendLine("nightcore 1.25:  " + form.TestPlay(0.3, 4, true));
        form.TestFx(1.25, true);
        sb.AppendLine("keep pitch 1.25: " + form.TestPlay(0.3, 4, true));
        File.WriteAllText(a[2], sb.ToString());
        form.Close();
        return 0;
    }

    static int Shot(string[] a)
    {
        var form = new MainForm { StartPosition = FormStartPosition.Manual, Location = new Point(-4000, -4000), ShowInTaskbar = false };
        form.Show();
        var c = Task.Run(() => Clip.Open(a[1])).Result;
        form.SetClip(c);
        File.WriteAllText(a[2] + ".open.txt", $"shown with {c.Decoded} of ~{c.Frames} frames decoded\n");
        c.LoadTask.Wait(); c.Finish(); form.SetClip(c);
        form.TestSetup(0.25, 0.55, 1.25, false);
        Application.DoEvents();
        using var bmp = new Bitmap(form.ClientSize.Width, form.ClientSize.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            // Paint each child into the bitmap; avoids capturing the screen.
            foreach (Control k in form.Controls) DrawTree(k, bmp, Point.Empty);
        }
        bmp.Save(a[2], ImageFormat.Png);
        string path = form.ExportFile();
        File.WriteAllText(a[2] + ".txt", "exported: " + path + "\n");
        form.Close();
        return 0;
    }

    static void DrawTree(Control c, Bitmap bmp, Point origin)
    {
        var r = new Rectangle(origin.X + c.Left, origin.Y + c.Top, c.Width, c.Height);
        c.DrawToBitmap(bmp, r);
        foreach (Control k in c.Controls) DrawTree(k, bmp, r.Location);
    }
}
