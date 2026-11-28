using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Chop;

/// <summary>
/// Main window: arrange view on top, transport and item properties in one row below.
/// The current export range is pre-rendered in the background so drag-out starts instantly.
/// </summary>
sealed class MainForm : Form
{
    readonly Arrange view = new() { Dock = DockStyle.Fill };
    readonly Panel bar = new() { Dock = DockStyle.Bottom, BackColor = Th.Panel };
    readonly Chip play = new() { Glyph = Glyph.Play };
    readonly Chip loop = new() { Text = "loop", Toggle = true };
    readonly Slider master = Vol("master");
    readonly Slider speed = new() { Min = 0.5, Max = 2.0, Default = 1, Step = 0.01, Snap = 0.02, Fmt = v => "speed  " + v.ToString("0.00") + "x" };
    readonly Chip keep = new() { Text = "keep pitch", Toggle = true };
    readonly Slider pitch = new() { Min = -12, Max = 12, Default = 0, Step = 1, Fmt = v => "pitch  " + v.ToString("+0;-0;0") + " st" };
    readonly Slider ivol = Vol("item");
    readonly Chip norm = new() { Text = "norm", Toggle = true, Checked = Cfg.I.Normalize };
    readonly Chip fmt = new() { Text = Cfg.I.Format };
    readonly Chip gear = new() { Text = "set" };
    readonly Chip upd = new() { Toggle = true, Checked = true, Visible = false };
    readonly Chip drag = new() { Text = "DRAG OUT" };

    readonly Player player = new();
    readonly System.Windows.Forms.Timer tick = new() { Interval = 16 };
    readonly System.Windows.Forms.Timer debounce = new() { Interval = 120 };
    readonly string tmpDir = Path.Combine(Path.GetTempPath(), "Chop");
    readonly List<Clip> loading = new();

    readonly record struct Key(int Rev, double A, double B, string Ext, bool Norm, int Bits, int Kbps);
    Task<string> pre; Key preKey; CancellationTokenSource preCts;
    string lastPath; Key lastKey;
    bool selfDrag; int loadTick;
    Updater.Info update; bool updateReady;

    Project P => view.P;
    float S => DeviceDpi / 96f;

    static Slider Vol(string name) => new()
    {
        Min = -60, Max = 12, Default = 0, Step = 0.5, Snap = 1,
        Fmt = v => name + "  " + (v <= -60 ? "-inf" : v.ToString("+0.0;-0.0;0.0")) + " dB",
    };

    public MainForm()
    {
        Text = "Chop";
        BackColor = Th.Bg; ForeColor = Th.Text; Font = Th.Font;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = new Size((int)(1240 * S), (int)(480 * S));
        MinimumSize = new Size((int)(1140 * S), (int)(300 * S));
        KeyPreview = true; AllowDrop = true;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        bar.Height = (int)(46 * S);
        Controls.Add(view); Controls.Add(bar);
        bar.Controls.AddRange(new Control[] { play, loop, master, speed, keep, pitch, ivol, norm, fmt, gear, upd, drag });
        bar.Layout += (_, _) => LayoutBar();

        play.Clicked += TogglePlay;
        loop.Clicked += ApplyLoop;
        master.Changed += () => { P.Push("master"); P.MasterDb = master.Value; P.Touch(); AfterChange(false); };
        speed.Changed += () => ApplyItems("rate", i => i.SetRate(speed.Value), true);
        keep.Clicked += () => ApplyItems(null, i => i.KeepPitch = keep.Checked, true);
        pitch.Changed += () => ApplyItems("pitch", i => i.Semis = (int)pitch.Value, true);
        ivol.Changed += () => ApplyItems("ivol", i => i.GainDb = ivol.Value, false);
        norm.Clicked += () => { Cfg.I.Normalize = norm.Checked; Cfg.I.Save(); SchedulePre(); };
        fmt.Clicked += () => { fmt.Text = Cfg.I.Format = fmt.Text == "WAV" ? "MP3" : "WAV"; Cfg.I.Save(); SchedulePre(); };
        gear.Clicked += OpenSettings;
        upd.Clicked += () => { upd.Checked = true; _ = InstallUpdate(update); };
        drag.Dragged += DragOut;
        drag.Clicked += CopyToClipboard;

        view.Edited += structural => { if (structural) player.Reload(P); AfterChange(true); };
        view.SelChanged += () => { SyncBar(); UpdateInfo(); SchedulePre(); };
        view.TimeSelChanged += () => { ApplyLoop(); UpdateInfo(); SchedulePre(); };
        view.DragOutRequested += DragOut;
        view.CursorSet += t => player.Seek(t);

        player.Stopped += () => { play.Checked = false; view.PlayPos = -1; };
        tick.Tick += (_, _) => OnTick();
        tick.Start();
        debounce.Tick += (_, _) => { debounce.Stop(); StartPre(); };
        try { foreach (var f in Directory.GetFiles(tmpDir)) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-12)) File.Delete(f); } catch { }
        SyncBar(); UpdateInfo();
    }

    /// <summary>Called once for the real app window (not for headless test runs).</summary>
    public void EnableUpdateCheck() => Shown += (_, _) => { if (Cfg.I.CheckUpdates) _ = CheckUpdate(); };

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        DwmSetWindowAttribute(Handle, 20, ref on, 4); // dark title bar
    }

    [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    void LayoutBar()
    {
        int pad = (int)(8 * S), gap = (int)(6 * S), h = bar.Height - pad * 2, x = pad;
        void Put(Control c, int w) { if (!c.Visible) return; w = (int)(w * S); c.SetBounds(x, pad, w, h); x += w + gap; }
        Put(play, 42); Put(loop, 46); Put(master, 132); x += gap;
        Put(speed, 150); Put(keep, 84); Put(pitch, 108); Put(ivol, 124); x += gap;
        Put(norm, 50); Put(fmt, 46); Put(gear, 38); Put(upd, 124);
        drag.SetBounds(x, pad, Math.Max((int)(150 * S), bar.Width - x - pad), h);
    }

    // ---------- model <-> bar ----------

    void ApplyItems(string tag, Action<Item> f, bool structural)
    {
        var t = view.Targets;
        if (t.Count == 0) return;
        P.Push(tag);
        foreach (var i in t) f(i);
        P.Touch();
        if (structural) player.Reload(P);
        AfterChange(false);
    }

    void AfterChange(bool sync)
    {
        view.Redraw();
        if (sync) SyncBar();
        UpdateInfo();
        SchedulePre();
    }

    /// <summary>Show the properties of the first target item on the sliders.</summary>
    void SyncBar()
    {
        var i = view.Targets.FirstOrDefault();
        speed.Set(i?.Rate ?? 1); pitch.Set(i?.Semis ?? 0); ivol.Set(i?.GainDb ?? 0);
        keep.Checked = i?.KeepPitch ?? false;
        master.Set(P.MasterDb);
    }

    (double a, double b, string what) Range
    {
        get
        {
            if (P.HasTimeSel) return (P.TimeA, P.TimeB, "selection");
            var sel = P.Items.Where(i => i.Selected).ToList();
            if (sel.Count > 0 && sel.Count < P.Items.Count()) return (sel.Min(i => i.Pos), sel.Max(i => i.End), "items");
            return (0, P.End, "all");
        }
    }

    void UpdateInfo()
    {
        int n = P.Items.Count();
        if (n == 0) { Text = "Chop"; drag.Text = "DRAG OUT"; return; }
        var (a, b, what) = Range;
        drag.Text = $"DRAG OUT  ({what})   {Th.Time(b - a)}";
        string st = "";
        if (loading.Count > 0)
        {
            long dec = loading.Sum(c => c.Decoded), tot = Math.Max(1, loading.Sum(c => c.Frames));
            st = $"  ·  loading {Math.Min(99, dec * 100 / tot)}%";
        }
        Text = $"Chop — {n} item{(n == 1 ? "" : "s")} on {P.Tracks.Count} track{(P.Tracks.Count == 1 ? "" : "s")}  ·  {Th.Time(P.End, 2)}  ·  {P.Rate} Hz{st}";
    }

    void SchedulePre() { debounce.Stop(); debounce.Start(); }

    // ---------- loading ----------

    public async Task LoadFiles(string[] files, int track, double time)
    {
        foreach (string path in files)
        {
            try
            {
                var c = await Task.Run(() => Clip.Open(path));
                loading.Add(c);
                time = view.AddClip(c, track, time).End;
            }
            catch (Exception ex) { MessageBox.Show(this, Path.GetFileName(path) + ": " + ex.Message, "Chop"); }
        }
    }

    void OnTick()
    {
        if (player.Playing) view.PlayPos = player.Pos;
        if (loading.Count == 0) return;
        foreach (var c in loading.Where(c => !c.Loading).ToList())
        {
            loading.Remove(c);
            c.Finish();
            view.ClipFinished(c);
        }
        if (loading.Count > 0 && ++loadTick % 4 == 0) { view.Redraw(); UpdateInfo(); } // waveforms grow while decoding
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        e.Effect = !selfDrag && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragOver(DragEventArgs e) => OnDragEnter(e);

    protected override void OnDragDrop(DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] f || f.Length == 0) return;
        Activate();
        view.DropTarget(view.PointToClient(new Point(e.X, e.Y)), out int track, out double time);
        _ = LoadFiles(f, track, time);
    }

    // ---------- playback ----------

    void TogglePlay()
    {
        if (player.Playing) { player.Stop(); play.Checked = false; view.PlayPos = -1; return; }
        if (!P.Items.Any()) return;
        double from = P.Cursor, la = -1, lb = -1;
        if (loop.Checked && P.HasTimeSel) { la = P.TimeA; lb = P.TimeB; if (from < la || from >= lb) from = la; }
        else if (from >= P.End - 0.01) from = 0;
        player.Play(P, from, la, lb);
        play.Checked = true;
    }

    void ApplyLoop()
    {
        if (loop.Checked && P.HasTimeSel) player.SetLoop(P.TimeA, P.TimeB); else player.SetLoop(-1, -1);
    }

    // ---------- export ----------

    Key CurKey
    {
        get { var (a, b, _) = Range; return new Key(P.Revision, a, b, fmt.Text == "MP3" ? ".mp3" : ".wav", norm.Checked, Cfg.I.WavBits, Cfg.I.Mp3Kbps); }
    }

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

    /// <summary>Background render of the current range into a temp file, so drag-out has nothing left to do.</summary>
    void StartPre(bool force = false)
    {
        var key = CurKey;
        if (key.B <= key.A) { CancelPre(); return; }
        if (pre != null && preKey == key) return;
        if (lastPath != null && lastKey == key && File.Exists(lastPath)) return;
        CancelPre();
        if (!force && (loading.Count > 0 || key.B - key.A > 600)) return; // still decoding / huge ranges render on demand
        preCts = new CancellationTokenSource();
        var ct = preCts.Token;
        Directory.CreateDirectory(tmpDir);
        string tmp = Path.Combine(tmpDir, Guid.NewGuid().ToString("N") + key.Ext);
        var job = Export.Prepare(P, key.A, key.B, key.Norm);
        preKey = key;
        pre = Task.Run(() => { job(tmp, ct); return tmp; });
    }

    string ExportName(Key key)
    {
        var clips = P.Items.Select(i => i.Clip).Distinct().ToList();
        if (clips.Count != 1) return "mix";
        string name = Path.GetFileNameWithoutExtension(clips[0].Path);
        var items = P.Items.ToList();
        bool whole = items.Count == 1 && key.A <= items[0].Pos + 1e-6 && key.B >= items[0].End - 1e-6 && items[0].SrcStart == 0 && items[0].Len >= items[0].MaxLen - 1e-3;
        if (!whole) name += "_cut";
        var rates = items.Select(i => i.Rate).Distinct().ToList();
        if (rates.Count == 1 && Math.Abs(rates[0] - 1) > 1e-4) name += "_" + rates[0].ToString("0.##") + "x";
        var semis = items.Select(i => i.Semis).Distinct().ToList();
        if (semis.Count == 1 && semis[0] != 0) name += "_" + semis[0].ToString("+0;-0") + "st";
        return name;
    }

    /// <summary>Puts the current range (everything applied) into the export folder and returns its path.</summary>
    public string ExportFile()
    {
        if (!P.Items.Any()) return null;
        try
        {
            Cursor.Current = Cursors.WaitCursor;
            if (loading.Count > 0) { foreach (var c in loading.ToList()) c.LoadTask.Wait(); OnTick(); }
            var key = CurKey;
            if (key.B <= key.A) return null;
            if (lastPath != null && lastKey == key && File.Exists(lastPath)) return lastPath;
            StartPre(true);
            string tmp = pre.GetAwaiter().GetResult();
            pre = null;
            string dir = Cfg.I.ExportDir;
            Directory.CreateDirectory(dir);
            string name = ExportName(key);
            // Never overwrite an earlier export: a DAW may still reference it.
            string path = Path.Combine(dir, name + key.Ext);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, name + "_" + i + key.Ext);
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

    // ---------- settings and updates ----------

    void OpenSettings()
    {
        using var f = new SettingsForm(updateReady ? null : update, InstallUpdate);
        f.ShowDialog(this);
        fmt.Text = Cfg.I.Format;
        SchedulePre();
    }

    async Task CheckUpdate()
    {
        try
        {
            update = await Updater.Check();
            if (update == null) return;
            if (Cfg.I.AutoInstall && Updater.CanSelfUpdate)
            {
                await Updater.Apply(update);
                updateReady = true;
                upd.Text = "restart to update";
            }
            else upd.Text = "update " + update.Version;
            upd.Visible = true; bar.PerformLayout();
        }
        catch { } // offline or rate limited: stay quiet
    }

    /// <summary>Download (unless already done) and restart into the new version.</summary>
    async Task InstallUpdate(Updater.Info info)
    {
        if (info == null) return;
        if (!Updater.CanSelfUpdate) { Process.Start(new ProcessStartInfo(Updater.ReleasesPage) { UseShellExecute = true }); return; }
        try
        {
            if (!updateReady) { upd.Text = "downloading…"; await Updater.Apply(info); updateReady = true; }
            Updater.Restart();
        }
        catch (Exception ex)
        {
            upd.Text = "update " + info.Version;
            MessageBox.Show(this, "update failed: " + ex.Message + "\nYou can download it manually from " + Updater.ReleasesPage, "Chop");
        }
    }

    // ---------- keys ----------

    void AfterUndo(bool ok)
    {
        if (!ok) return;
        player.Reload(P);
        AfterChange(true);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys k)
    {
        switch (k)
        {
            case Keys.Space: TogglePlay(); return true;
            case Keys.S: view.Split(); return true;
            case Keys.Delete: case Keys.Back: view.DeleteSelected(); return true;
            case Keys.Control | Keys.Z: AfterUndo(P.Undo()); return true;
            case Keys.Control | Keys.Y: case Keys.Control | Keys.Shift | Keys.Z: AfterUndo(P.Redo()); return true;
            case Keys.Control | Keys.D: view.Duplicate(); return true;
            case Keys.Control | Keys.A: view.SelectAll(true); return true;
            case Keys.Control | Keys.T: view.AddTrack(); return true;
            case Keys.Escape:
                P.TimeA = P.TimeB = 0; P.Touch(); view.SelectAll(false); ApplyLoop(); AfterChange(false);
                return true;
            case Keys.Control | Keys.C: CopyToClipboard(); return true;
            case Keys.Control | Keys.S: SaveAs(); return true;
            case Keys.Control | Keys.E: Directory.CreateDirectory(Cfg.I.ExportDir); Process.Start("explorer.exe", Cfg.I.ExportDir); return true;
            case Keys.Control | Keys.O:
                using (var d = new OpenFileDialog { Multiselect = true })
                    if (d.ShowDialog(this) == DialogResult.OK) _ = LoadFiles(d.FileNames, 0, P.End);
                return true;
            case Keys.Home: P.Cursor = 0; view.Redraw(); player.Seek(0); return true;
            case Keys.F: view.FitAll(); return true;
            case Keys.L: loop.Checked = !loop.Checked; ApplyLoop(); return true;
        }
        return base.ProcessCmdKey(ref msg, k);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        player.Dispose();
        CancelPre();
        base.OnFormClosed(e);
    }

    // ---------- self-test hooks ----------

    public Arrange View => view;
    public Player TestPlayer => player;
    public void TestWaitLoaded() { foreach (var c in loading.ToList()) c.LoadTask.Wait(); OnTick(); }
    public void TestSpeed(double v, bool keepPitch) { speed.Value = v; if (keep.Checked != keepPitch) { keep.Checked = keepPitch; ApplyItems(null, i => i.KeepPitch = keepPitch, true); } }
    public void TestItemVol(double db) { ivol.Value = db; }
    public void TestPlay() => TogglePlay();
    public void TestLoop(bool on) { loop.Checked = on; ApplyLoop(); }
}
