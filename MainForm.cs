using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Chop;

/// <summary>
/// Main window: waveform on top, one row of controls below.
/// The processed cut is pre-rendered in the background after every change so drag-out starts instantly.
/// </summary>
sealed class MainForm : Form
{
    readonly WaveView view = new() { Dock = DockStyle.Fill };
    readonly Panel bar = new() { Dock = DockStyle.Bottom, BackColor = Th.Panel };
    readonly Chip play = new() { Glyph = Glyph.Play };
    readonly Chip loop = new() { Text = "loop", Toggle = true };
    readonly Slider speed = new() { Min = 0.5, Max = 2.0, Default = 1, Step = 0.01, Snap = 0.02, Fmt = v => "speed  " + v.ToString("0.00") + "x" };
    readonly Chip keep = new() { Text = "keep pitch", Toggle = true };
    readonly Slider pitch = new() { Min = -12, Max = 12, Default = 0, Step = 1, Fmt = v => "pitch  " + v.ToString("+0;-0;0") + " st" };
    readonly Chip fade = new() { Text = "fade", Toggle = true, Checked = true };
    readonly Chip norm = new() { Text = "norm", Toggle = true };
    readonly Chip fmt = new() { Text = "WAV" };
    readonly Chip drag = new() { Text = "DRAG OUT" };

    readonly Player player = new();
    readonly System.Windows.Forms.Timer tick = new() { Interval = 16 };
    readonly System.Windows.Forms.Timer debounce = new() { Interval = 120 };
    readonly string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Chop");

    Clip clip;
    bool selfDrag, restartPlay;

    readonly string tmpDir = Path.Combine(Path.GetTempPath(), "Chop");
    readonly record struct Key(int Clip, long A, long B, Fx Fx, string Ext);
    Task<string> pre; Key preKey; CancellationTokenSource preCts;
    string lastPath; Key lastKey;
    bool loadApplied; int loadTick; double maxPreMs;

    float S => DeviceDpi / 96f;

    public MainForm()
    {
        Text = "Chop";
        BackColor = Th.Bg; ForeColor = Th.Text; Font = Th.Font;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size((int)(1100 * S), (int)(380 * S));
        MinimumSize = new Size((int)(920 * S), (int)(240 * S));
        KeyPreview = true; AllowDrop = true;
        bar.Height = (int)(46 * S);
        Controls.Add(view); Controls.Add(bar);
        bar.Controls.AddRange(new Control[] { play, loop, speed, keep, pitch, fade, norm, fmt, drag });
        bar.Layout += (_, _) => LayoutBar();

        play.Clicked += TogglePlay;
        loop.Clicked += () => ParamsChanged(false);
        keep.Clicked += () => ParamsChanged(true);
        fade.Clicked += () => ParamsChanged(false);
        norm.Clicked += () => ParamsChanged(false);
        speed.Changed += () => ParamsChanged(true);
        pitch.Changed += () => ParamsChanged(true);
        fmt.Clicked += () => { fmt.Text = fmt.Text == "WAV" ? "MP3" : "WAV"; ParamsChanged(false); };
        drag.Dragged += DragOut;
        drag.Clicked += CopyToClipboard;
        view.DragOutRequested += DragOut;
        view.SelectionChanged += () => ParamsChanged(false);

        player.Stopped += () => { play.Checked = false; view.PlayPos = -1; };
        tick.Tick += (_, _) =>
        {
            if (player.Playing) view.PlayPos = player.Pos;
            if (clip == null || loadApplied) return;
            if (!clip.Loading) FinishLoad();
            else if (++loadTick % 4 == 0) { view.Redraw(); UpdateInfo(); } // waveform grows while decoding
        };
        try { foreach (var f in Directory.GetFiles(tmpDir)) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-12)) File.Delete(f); } catch { }
        tick.Start();
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            long t0 = Stopwatch.GetTimestamp();
            StartPre();
            maxPreMs = Math.Max(maxPreMs, Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            if (restartPlay && player.Playing) StartPlay(player.Pos);
            restartPlay = false;
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        DwmSetWindowAttribute(Handle, 20, ref on, 4); // dark title bar
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    void LayoutBar()
    {
        int pad = (int)(8 * S), gap = (int)(6 * S), h = bar.Height - pad * 2, x = pad;
        void Put(Control c, int w) { w = (int)(w * S); c.SetBounds(x, pad, w, h); x += w + gap; }
        Put(play, 42); Put(loop, 50); Put(speed, 190); Put(keep, 86); Put(pitch, 120); Put(fade, 50); Put(norm, 54); Put(fmt, 50);
        drag.SetBounds(x, pad, Math.Max((int)(150 * S), bar.Width - x - pad), h);
    }

    // ---------- state ----------

    Fx CurFx => new(Math.Clamp(speed.Value, 0.25, 4), keep.Checked, (int)pitch.Value, fade.Checked, norm.Checked);
    (long a, long b) Range => view.HasSel ? (view.SelA, view.SelB) : (0, clip.Frames);
    Key CurKey { get { var (a, b) = Range; return new Key(clip.Id, a, b, CurFx, fmt.Text == "MP3" ? ".mp3" : ".wav"); } }

    void ParamsChanged(bool affectsPlayback)
    {
        UpdateInfo();
        if (clip == null) return;
        restartPlay |= affectsPlayback;
        debounce.Stop(); debounce.Start();
    }

    void UpdateInfo()
    {
        if (clip == null) { Text = "Chop"; drag.Text = "DRAG OUT"; return; }
        var (a, b) = Range;
        double outSec = (b - a) / (double)clip.Rate / speed.Value;
        drag.Text = (view.HasSel ? "DRAG OUT   " : "DRAG OUT  (all)   ") + Th.Time(outSec);
        string st = clip.Loading ? $"  ·  loading {Math.Min(99, clip.Decoded * 100 / Math.Max(1, clip.Frames))}%" : clip.Error != null ? "  ·  decode error: " + clip.Error : "";
        Text = $"Chop — {Path.GetFileName(clip.Path)}  ·  {Th.Time(clip.Seconds, 2)}  ·  {clip.Rate} Hz  ·  {(clip.Channels == 1 ? "mono" : "stereo")}{st}";
    }

    // ---------- loading ----------

    public async void LoadFile(string path)
    {
        player.Stop(); play.Checked = false;
        Text = "Chop — loading " + Path.GetFileName(path) + "…";
        try
        {
            var c = await Task.Run(() => Clip.Open(path));
            SetClip(c);
        }
        catch (Exception ex)
        {
            if (clip == null) { view.Message = "can't open: " + ex.Message; view.Invalidate(); }
            else MessageBox.Show(this, ex.Message, "Chop");
            UpdateInfo();
        }
    }

    public void SetClip(Clip c)
    {
        CancelPre();
        clip = c; lastPath = null; loadApplied = false;
        view.SetClip(c);
        UpdateInfo();
        StartPre();
    }

    void FinishLoad()
    {
        if (loadApplied || clip.Loading) return;
        loadApplied = true;
        clip.Finish();
        view.ClipResized();
        UpdateInfo();
        StartPre();
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        e.Effect = !selfDrag && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] f && f.Length > 0) { Activate(); LoadFile(f[0]); }
    }

    // ---------- playback ----------

    void TogglePlay()
    {
        if (player.Playing) { player.Stop(); play.Checked = false; view.PlayPos = -1; return; }
        if (clip == null) return;
        long from = view.Caret;
        if (view.HasSel) { if (from < view.SelA || from >= view.SelB) from = view.SelA; }
        else if (from >= clip.Frames - 1) from = 0;
        StartPlay(from);
    }

    void StartPlay(long from)
    {
        if (view.HasSel) player.Play(clip, from, view.SelA, view.SelB, loop.Checked, CurFx);
        else player.Play(clip, from, 0, clip.Frames, false, CurFx);
        play.Checked = true;
    }

    // ---------- export ----------

    void CancelPre()
    {
        if (pre == null) return;
        preCts.Cancel();
        var t = pre; pre = null;
        t.ContinueWith(x =>
        {
            if (x.Status == TaskStatus.RanToCompletion) try { File.Delete(x.Result); } catch { }
            else _ = x.Exception;
        });
    }

    /// <summary>Background render of the current cut into a temp file, so drag-out has nothing left to do.</summary>
    void StartPre(bool force = false)
    {
        if (clip == null) return;
        var key = CurKey;
        if (pre != null && preKey == key) return;
        if (lastPath != null && lastKey == key && File.Exists(lastPath)) return;
        CancelPre();
        if (!force)
        {
            if (clip.Loading && key.B > clip.Decoded) return;                              // not decoded yet
            if ((key.B - key.A) / (double)clip.Rate / key.Fx.Speed > 600) return;           // huge cuts render on demand
        }
        preCts = new CancellationTokenSource();
        var ct = preCts.Token; var c = clip;
        Directory.CreateDirectory(tmpDir);
        string tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + key.Ext);
        preKey = key;
        pre = Task.Run(() => { key.Fx.RenderToFile(c, key.A, key.B, tmp, ct); return tmp; });
    }

    /// <summary>Puts the current cut (speed applied) into Music\Chop and returns its path.</summary>
    public string ExportFile()
    {
        if (clip == null) return null;
        try
        {
            Cursor.Current = Cursors.WaitCursor;
            if (clip.Loading && Range.b > clip.Decoded) { clip.LoadTask.Wait(); FinishLoad(); }
            var key = CurKey;
            if (lastPath != null && lastKey == key && File.Exists(lastPath)) return lastPath;
            StartPre(true);
            string tmp = pre.GetAwaiter().GetResult();
            pre = null;
            Directory.CreateDirectory(outDir);
            string name = Path.GetFileNameWithoutExtension(clip.Path);
            if (key.A != 0 || key.B != clip.Frames) name += "_cut";
            if (key.Fx.Speed != 1) name += "_" + key.Fx.Speed.ToString("0.##") + "x";
            if (key.Fx.Semis != 0) name += "_" + key.Fx.Semis.ToString("+0;-0") + "st";
            // Never overwrite an earlier export: a DAW may still reference it.
            string path = Path.Combine(outDir, name + key.Ext);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(outDir, name + "_" + i + key.Ext);
            File.Move(tmp, path);
            lastPath = path; lastKey = key;
            return path;
        }
        catch (Exception ex)
        {
            pre = null;
            MessageBox.Show(this, "export failed: " + ex.Message, "Chop");
            return null;
        }
        finally { Cursor.Current = Cursors.Default; }
    }

    void DragOut()
    {
        string path = ExportFile();
        if (path == null) return;
        selfDrag = true;
        try { DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { path }), DragDropEffects.Copy); }
        finally { selfDrag = false; }
    }

    async void CopyToClipboard()
    {
        string path = ExportFile();
        if (path == null) return;
        Clipboard.SetFileDropList(new StringCollection { path });
        string t = drag.Text;
        drag.Text = "copied to clipboard";
        await Task.Delay(900);
        UpdateInfo();
    }

    void SaveAs()
    {
        string path = ExportFile();
        if (path == null) return;
        string ext = Path.GetExtension(path);
        using var d = new SaveFileDialog { FileName = Path.GetFileName(path), Filter = ext.TrimStart('.').ToUpperInvariant() + "|*" + ext };
        if (d.ShowDialog(this) == DialogResult.OK && !string.Equals(d.FileName, path, StringComparison.OrdinalIgnoreCase))
            File.Copy(path, d.FileName, true);
    }

    // ---------- keys ----------

    protected override bool ProcessCmdKey(ref Message msg, Keys k)
    {
        switch (k)
        {
            case Keys.Space: TogglePlay(); return true;
            case Keys.Escape: if (clip != null) view.SetSel(0, 0); return true;
            case Keys.Control | Keys.A: if (clip != null) view.SetSel(0, clip.Frames); return true;
            case Keys.Control | Keys.C: CopyToClipboard(); return true;
            case Keys.Control | Keys.S: SaveAs(); return true;
            case Keys.Control | Keys.E: Directory.CreateDirectory(outDir); Process.Start("explorer.exe", outDir); return true;
            case Keys.Control | Keys.O:
                using (var d = new OpenFileDialog()) if (d.ShowDialog(this) == DialogResult.OK) LoadFile(d.FileName);
                return true;
            case Keys.Home: if (clip != null) { view.Caret = 0; view.FitAll(); } return true;
            case Keys.L: loop.Checked = !loop.Checked; return true;
        }
        return base.ProcessCmdKey(ref msg, k);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        player.Dispose();
        CancelPre();
        base.OnFormClosed(e);
    }

    // ---------- self-test hook ----------

    /// <summary>Plays muted from a position and reports audio-thread and UI-thread timing.</summary>
    public void TestFx(double spd, bool keepPitch) { speed.Value = spd; keep.Checked = keepPitch; }

    public string TestPlay(double fromFrac, double seconds, bool withSel)
    {
        player.Mute = true;
        if (withSel) view.SetSel((long)(clip.Frames * fromFrac), (long)(clip.Frames * Math.Min(1, fromFrac + 0.3)));
        else view.Caret = (long)(clip.Frames * fromFrac);
        TogglePlay();
        var sw = Stopwatch.StartNew();
        double maxUi = 0, lastUi = 0; int frames = 0; long p0 = player.Pos; long prev = p0; int moved = 0, back = 0;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            Application.DoEvents();
            double t = sw.Elapsed.TotalMilliseconds;
            if (t - lastUi > maxUi) maxUi = t - lastUi;
            lastUi = t; frames++;
            long q = player.Pos; if (q > prev) moved++; else if (q < prev) back++; prev = q;
            Thread.Sleep(1);
        }
        long p1 = player.Pos;
        var pr = player.Probe;
        var g = pr.Gaps.ToArray().OrderBy(x => x).ToList();
        if (g.Count < 2) return $"playback died: reads {pr.Reads}, playing {player.Playing}, err {player.LastError}";
        string res = $"reads {pr.Reads}, read avg {pr.SumReadMs / Math.Max(1, pr.Reads):0.000} ms max {pr.MaxReadMs:0.00} ms; gap median {g[g.Count / 2]:0.0} p99 {g[(int)(g.Count * 0.99)]:0.0} max {pr.MaxGapMs:0.0} ms; " +
                     $"ui loop max stall {maxUi:0.0} ms over {frames} iters; advanced {(p1 - p0) / (double)clip.Rate:0.00} s in {seconds} s (p0 {p0} p1 {p1}); playhead moved on {moved}/{frames} polls, went back {back}; {player.Backend}; max draw {view.MaxDrawMs:0.0} ms, max StartPre {maxPreMs:0.0} ms, gc2 {GC.CollectionCount(2)}";
        view.MaxDrawMs = 0; maxPreMs = 0;
        TogglePlay();
        return res;
    }

    public void TestSetup(double selFrom, double selTo, double spd, bool keepPitch)
    {
        view.SetSel((long)(clip.Frames * selFrom), (long)(clip.Frames * selTo));
        speed.Value = spd; keep.Checked = keepPitch;
        UpdateInfo();
    }
}
