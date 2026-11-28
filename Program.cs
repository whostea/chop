using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using SkiaSharp;

namespace Chop;

static class Program
{
    public static string[] StartFiles = Array.Empty<string>();

    [STAThread]
    static int Main(string[] args)
    {
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency; // keep GC pauses off the audio thread
        if (args.Length == 1 && args[0] == "--uninstall") { Updater.Uninstall(); return 0; }
        try
        {
            // Headless checks (no window, no sound):
            //   --selftest outDir file...   probes, decodes, edits, exports and plays muted; writes report.txt
            //   --shot out.png file...      renders the UI into an image
            //   --updatetest report.txt     checks GitHub for a newer release and swaps this exe for it
            if (args.Length >= 3 && args[0] == "--selftest") return Tests.SelfTest(args[1], args[2..]);
            if (args.Length >= 3 && args[0] == "--shot") return Tests.Shot(args[1], args[2..]);
            if (args.Length >= 2 && args[0] == "--updatetest") return Tests.UpdateTest(args[1]);
        }
        catch (Exception ex)
        {
            File.WriteAllText(args[1] + ".err.txt", ex.ToString());
            return 1;
        }
        Updater.Cleanup();
        StartFiles = args.Where(File.Exists).ToArray();
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        return 0;
    }
}

sealed class App : Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime d) d.MainWindow = new MainWindow();
        base.OnFrameworkInitializationCompleted();
    }
}

sealed class MainWindow : Window
{
    public MainWindow()
    {
        Title = "Chop";
        Width = 1360; Height = 800; MinWidth = 1140; MinHeight = 460;
        Background = new SolidColorBrush(Color.FromRgb(11, 12, 15));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico"); if (s != null) Icon = new WindowIcon(s); } catch { }
        var surface = new Surface(this);
        Content = surface;
        Opened += (_, _) => surface.Start();
        Closed += (_, _) => surface.Stage.Player.Dispose();
    }
}

/// <summary>
/// The only control in the window: forwards input to the Stage and lets it paint with Skia.
/// Avalonia renders on its own thread, so input is queued and the stage does all its work inside the paint call.
/// </summary>
sealed class Surface : Control, IHost
{
    public readonly Stage Stage = new();
    readonly Window window;
    int framePending;
    PointerPressedEventArgs lastPress; Point lastPos;
    string[] dragFiles;

    public Surface(Window w)
    {
        window = w;
        Stage.Host = this;
        Focusable = true; ClipToBounds = true;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, (_, e) => { dragFiles = Files(e); Over(e); });
        AddHandler(DragDrop.DragOverEvent, (_, e) => Over(e));
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => { dragFiles = null; Stage.Push(new In { Kind = InKind.DragLeave }); });
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var f = dragFiles ?? Files(e); dragFiles = null;
            var p = e.GetPosition(this);
            if (f != null) Stage.Push(new In { Kind = InKind.Drop, X = (float)p.X, Y = (float)p.Y, Files = f, Shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift) });
            window.Activate();
        });
    }

    public void Start()
    {
        Focus();
        if (Program.StartFiles.Length > 0)
            Stage.Push(new In { Kind = InKind.Drop, X = 200, Y = 200, Files = Program.StartFiles });
        if (Cfg.I.CheckUpdates) lock (Stage.Sync) Stage.CheckUpdate(false);
        Frame();
    }

    static string[] Files(DragEventArgs e)
    {
        var list = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).Where(p => p != null && File.Exists(p)).ToArray();
        return list is { Length: > 0 } ? list : null;
    }

    void Over(DragEventArgs e)
    {
        e.DragEffects = dragFiles != null ? DragDropEffects.Copy : DragDropEffects.None;
        if (dragFiles == null) return;
        var p = e.GetPosition(this);
        Stage.Push(new In { Kind = InKind.DragOver, X = (float)p.X, Y = (float)p.Y, Files = dragFiles, Shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift) });
    }

    // ---------- rendering ----------

    public override void Render(DrawingContext context) => context.Custom(new Op(new Rect(Bounds.Size), this));

    sealed class Op(Rect bounds, Surface s) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point p) => true;
        public bool Equals(ICustomDrawOperation other) => false;
        public void Dispose() { }
        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;
            using var lease = feature.Lease();
            if (s.Stage.Frame(lease.SkCanvas, (float)bounds.Width, (float)bounds.Height)) s.Frame();
            s.Dump(lease);
        }
    }

    // CHOP_DUMP=file.png: after a few seconds the real window writes one of its own frames there and closes.
    // This checks the whole windowed path (render thread, input queue, scaling) without capturing the screen.
    static readonly string DumpPath = Environment.GetEnvironmentVariable("CHOP_DUMP");
    readonly Stopwatch up = Stopwatch.StartNew(); int frames; bool dumped;

    void Dump(ISkiaSharpApiLease lease)
    {
        frames++;
        if (DumpPath == null || dumped) { if (DumpPath != null) Frame(); return; }
        Frame();
        if (up.Elapsed.TotalSeconds < 3.5) return;
        dumped = true;
        try
        {
            var surf = lease.SkSurface;
            using var img = surf?.Snapshot();
            using var data = img?.Encode(SKEncodedImageFormat.Png, 100);
            if (data != null) File.WriteAllBytes(DumpPath, data.ToArray());
            File.WriteAllText(DumpPath + ".txt", $"frames {frames} in {up.Elapsed.TotalSeconds:0.00} s = {frames / up.Elapsed.TotalSeconds:0} fps, control {Bounds.Width}x{Bounds.Height}, surface {img?.Width}x{img?.Height}, nodes {Stage.P.Nodes.Count}");
        }
        catch (Exception ex) { File.WriteAllText(DumpPath + ".txt", ex.ToString()); }
        Dispatcher.UIThread.Post(() => window.Close());
    }

    public void Frame()
    {
        if (Interlocked.Exchange(ref framePending, 1) != 0) return;
        Dispatcher.UIThread.Post(() => { framePending = 0; InvalidateVisual(); }, DispatcherPriority.Render);
    }

    // ---------- input ----------

    In Ev(InKind k, PointerEventArgs e)
    {
        var p = e.GetPosition(this); lastPos = p;
        var m = e.KeyModifiers;
        return new In { Kind = k, X = (float)p.X, Y = (float)p.Y, Ctrl = m.HasFlag(KeyModifiers.Control) || m.HasFlag(KeyModifiers.Meta), Shift = m.HasFlag(KeyModifiers.Shift), Alt = m.HasFlag(KeyModifiers.Alt) };
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        int b = kind == PointerUpdateKind.LeftButtonPressed ? 0 : kind == PointerUpdateKind.RightButtonPressed ? 1 : kind == PointerUpdateKind.MiddleButtonPressed ? 2 : -1;
        if (b < 0) return;
        if (b == 0) lastPress = e;
        e.Pointer.Capture(this);
        var ev = Ev(InKind.Down, e); ev.Button = b; ev.Clicks = e.ClickCount;
        Stage.Push(ev);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        int b = e.InitialPressMouseButton == MouseButton.Left ? 0 : e.InitialPressMouseButton == MouseButton.Right ? 1 : e.InitialPressMouseButton == MouseButton.Middle ? 2 : -1;
        if (b < 0) return;
        var ev = Ev(InKind.Up, e); ev.Button = b;
        Stage.Push(ev);
    }

    protected override void OnPointerMoved(PointerEventArgs e) => Stage.Push(Ev(InKind.Move, e));

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var ev = Ev(InKind.Wheel, e); ev.DX = (float)e.Delta.X; ev.DY = (float)e.Delta.Y;
        Stage.Push(ev);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var m = e.KeyModifiers;
        Stage.Push(new In { Kind = InKind.Key, Key = e.Key, Ctrl = m.HasFlag(KeyModifiers.Control) || m.HasFlag(KeyModifiers.Meta), Shift = m.HasFlag(KeyModifiers.Shift), Alt = m.HasFlag(KeyModifiers.Alt) });
        e.Handled = true;
    }

    // ---------- IHost (called from the render thread, executed on the UI thread) ----------

    static void Ui(Action a) => Dispatcher.UIThread.Post(a);

    static readonly Cursor[] Cursors = { new(StandardCursorType.Arrow), new(StandardCursorType.SizeWestEast), new(StandardCursorType.Hand), new(StandardCursorType.SizeAll) };
    public void SetCursor(int kind) => Ui(() => Cursor = Cursors[kind]);

    public void Title(string s) => Ui(() => window.Title = s);

    public void Open(string pathOrUrl) => Ui(() => { try { Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true }); } catch { } });

    public void DragFile(string path) => Ui(async () =>
    {
        try
        {
            var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
            if (file == null || lastPress == null) return;
            var data = new DataObject();
            data.Set(DataFormats.Files, new[] { file });
            await DragDrop.DoDragDrop(lastPress, data, DragDropEffects.Copy);
        }
        catch { }
        // The drag swallowed the button release: tell the stage it is up.
        Stage.Push(new In { Kind = InKind.Up, Button = 0, X = (float)lastPos.X, Y = (float)lastPos.Y });
    });

    public void CopyFile(string path) => Ui(async () =>
    {
        try
        {
            var file = await window.StorageProvider.TryGetFileFromPathAsync(path);
            if (file == null || window.Clipboard == null) return;
            var data = new DataObject();
            data.Set(DataFormats.Files, new[] { file });
            await window.Clipboard.SetDataObjectAsync(data);
        }
        catch { }
    });

    public void PickFolder(Action<string> done) => Ui(async () =>
    {
        var r = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Export folder" });
        string p = r.FirstOrDefault()?.TryGetLocalPath();
        if (p != null) done(p);
    });

    public void PickFiles(Action<string[]> done) => Ui(async () =>
    {
        var r = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add audio", AllowMultiple = true });
        var f = r.Select(x => x.TryGetLocalPath()).Where(x => x != null).ToArray();
        if (f.Length > 0) done(f);
    });

    public void SaveAs(string suggested, Action<string> done) => Ui(async () =>
    {
        var r = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = suggested, DefaultExtension = Path.GetExtension(suggested).TrimStart('.') });
        string p = r?.TryGetLocalPath();
        if (p != null) done(p);
    });
}

/// <summary>Headless checks: the stage paints into an offscreen Skia surface, so no window is needed.</summary>
static class Tests
{
    sealed class NoHost : IHost
    {
        public string Copied;
        public void Frame() { }
        public void Title(string s) { }
        public void DragFile(string path) { }
        public void CopyFile(string path) => Copied = path;
        public void PickFolder(Action<string> done) { }
        public void PickFiles(Action<string[]> done) { }
        public void SaveAs(string suggested, Action<string> done) { }
        public void Open(string pathOrUrl) { }
        public void SetCursor(int kind) { }
    }

    const int W = 1360, H = 800;

    static void Run(Stage s, SKSurface surf, double sec)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < sec) { s.Frame(surf.Canvas, W, H); Thread.Sleep(4); }
    }

    static void WaitLoaded(Stage s, SKSurface surf)
    {
        for (int i = 0; i < 20000; i++)
        {
            s.Frame(surf.Canvas, W, H);
            if (s.P.Nodes.Count > 0 && s.P.Nodes.All(n => !n.Clip.Loading) && s.Idle) return;
            Thread.Sleep(2);
        }
    }

    static string Dur(string f)
    {
        using var r = new NAudio.Wave.WaveFileReader(f);
        return $"{Path.GetFileName(f)} = {r.TotalTime.TotalSeconds:0.000} s";
    }

    public static int SelfTest(string outDir, string[] files)
    {
        Directory.CreateDirectory(outDir);
        Cfg.ReadOnly = true;
        Cfg.I.ExportDir = outDir; Cfg.I.Format = "WAV"; Cfg.I.Normalize = false; Cfg.I.Loop = false; Cfg.I.MonitorDb = -60; Cfg.I.WavBits = 24;
        var sb = new StringBuilder();
        void Line(string t) => sb.AppendLine(t);

        // 1. Header probe against a full decode.
        foreach (string f in files)
        {
            var sw = Stopwatch.StartNew();
            var meta = Probe.Read(f);
            double probeMs = sw.Elapsed.TotalMilliseconds;
            var c = Clip.Create(f);
            c.LoadTask.Wait();
            Line($"{Path.GetFileName(f)}: header {meta?.Seconds:0.000} s in {probeMs:0.00} ms | decoded {c.Seconds:0.000} s, {c.Rate} Hz x{c.Channels} via {c.Decoder}, open {c.OpenMs:0} ms, all {c.DecodeMs:0} ms ({c.Seconds / (c.DecodeMs / 1000):0}x realtime) {c.Error}");
        }

        // 2. Editing and export through the stage.
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var host = new NoHost();
        var s = new Stage { Host = host, TestMode = true };
        var p = s.P;
        s.Frame(surf.Canvas, W, H);
        s.DropFiles(new[] { files[0] }, 300, 300, false);
        Line($"dropped: node length right after the drop {p.Nodes[0].Len:0.000} s (decoder still running: {p.Nodes[0].Clip.Loading})");
        WaitLoaded(s, surf);
        double full = p.End;
        Line($"loaded: end {full:0.000} s, rate {p.Rate}");
        Line("whole: " + Dur(s.ExportFile()) + " · " + s.Stats);
        s.TestApply(n => n.SetRate(1.25), true);
        Line($"speed 1.25: end {p.End - p.Nodes[0].Pos:0.000} (expect {full / 1.25:0.000}); " + Dur(s.ExportFile()) + " · " + s.Stats);
        s.TestApply(n => n.KeepPitch = true, true);
        Line("keep pitch 1.25: " + Dur(s.ExportFile()) + " · " + s.Stats);
        s.TestApply(n => { n.SetRate(1); n.KeepPitch = false; }, true);

        double t0 = p.Nodes[0].Pos;
        s.Press(Key.Escape); p.Cursor = t0 + 10; s.Press(Key.S); s.Frame(surf.Canvas, W, H);
        Line($"split at +10 s: nodes {p.Nodes.Count}");
        foreach (var n in p.Nodes) n.Selected = n.Pos > t0 + 1;
        s.Press(Key.Delete); s.Frame(surf.Canvas, W, H);
        Line($"deleted tail: length {p.End - t0:0.000} (expect 10)");
        s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H);
        Line($"undo: nodes {p.Nodes.Count}, length {p.End - t0:0.000}");
        s.Press(Key.Y, true); s.Frame(surf.Canvas, W, H);
        Line($"redo: nodes {p.Nodes.Count}, length {p.End - t0:0.000}");

        // A column: a second file under the first one, both play together.
        s.DropFiles(new[] { files[^1] }, 300, 460, false);
        WaitLoaded(s, surf);
        p.Nodes[^1].Pos = t0; p.Nodes[^1].GainDb = -6; p.Touch();
        Line($"column of 2: nodes {p.Nodes.Count}, end {p.End - t0:0.000} s");
        Line("mix: " + Dur(s.ExportFile()) + " · " + s.Stats);
        p.Start = t0 + 2; p.EndMark = t0 + 8; p.Touch();
        Line("markers +2..+8: " + Dur(s.ExportFile()) + " · " + s.Stats);

        // 3. Muted playback on every backend: does the playhead advance in real time and stop at the end marker?
        foreach (string be in new[] { null, "openal", "none" })
        {
            s.Player.Prefer = be;
            p.Cursor = p.Start;
            s.TogglePlay();
            Run(s, surf, 0.4);
            double a = p.Cursor; Run(s, surf, 1.5); double b = p.Cursor;
            Line($"play [{be ?? "default"} -> {s.Player.Backend}]: advanced {b - a:0.00} s in 1.50 s");
            s.TogglePlay();
        }
        s.Player.Prefer = null;
        p.EndMark = p.Start + 1; p.Touch(); p.Cursor = p.Start;
        s.TogglePlay(); Run(s, surf, 1.6);
        Line($"stops at the end marker: playing {s.Player.Playing}, playhead back at start {Math.Abs(p.Cursor - p.Start) < 1e-6}");
        s.Press(Key.L); p.Cursor = p.Start;
        s.TogglePlay();
        double lo = 1e9, hi = -1e9; var lw = Stopwatch.StartNew();
        while (lw.Elapsed.TotalSeconds < 2.6) { s.Frame(surf.Canvas, W, H); lo = Math.Min(lo, p.Cursor - p.Start); hi = Math.Max(hi, p.Cursor - p.Start); Thread.Sleep(3); }
        Line($"loop of 1 s for 2.6 s: playhead stayed in [{lo:0.00}, {hi:0.00}], still playing {s.Player.Playing}");
        s.TogglePlay();
        Line($"version {Updater.Current}");
        File.WriteAllText(Path.Combine(outDir, "report.txt"), sb.ToString());
        return 0;
    }

    public static int Shot(string png, string[] files)
    {
        Cfg.ReadOnly = true;
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, W, H);
        var p = s.P;
        // A row of two cuts, a column under the first one, a faster copy further right.
        s.DropFiles(new[] { files[0] }, 260, 200, false);
        WaitLoaded(s, surf);
        double t0 = p.Nodes[0].Pos;
        s.Press(Key.Escape); p.Cursor = t0 + 22; s.Press(Key.S); s.Frame(surf.Canvas, W, H);
        p.Nodes[1].Pos += 3; p.Nodes[1].FadeIn = 2.5; p.Nodes[0].FadeOut = 1.5;
        s.DropFiles(new[] { files[^1] }, 260, 360, false);
        WaitLoaded(s, surf);
        var c = p.Nodes[^1];
        c.Pos = t0 + 8; c.Y = p.Nodes[0].Y + 144; c.SetRate(1.25); c.GainDb = -6;
        if (files.Length > 2) { s.DropFiles(new[] { files[1] }, 260, 500, false); WaitLoaded(s, surf); p.Nodes[^1].Pos = t0 + 30; p.Nodes[^1].Y = p.Nodes[0].Y + 288; }
        s.Press(Key.Escape);
        p.Start = t0 + 4; p.EndMark = t0 + 52; p.Cursor = t0 + 17; p.Touch();
        s.Press(Key.F);
        foreach (var n in p.Nodes) n.Selected = n == c;
        Run(s, surf, 1.2);
        s.TogglePlay(); Run(s, surf, 0.5);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png, data.ToArray());
        s.TogglePlay();
        s.OpenSettings(); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".settings.png", data.ToArray());
        return 0;
    }

    public static int UpdateTest(string report)
    {
        var info = Task.Run(Updater.Check).Result;
        if (info == null) { File.WriteAllText(report, $"current {Updater.Current}: up to date"); return 0; }
        Task.Run(() => Updater.Apply(info)).Wait();
        File.WriteAllText(report, $"current {Updater.Current} -> {info.Version}, sha256 from release: {info.Sha256 != null}, swapped");
        return 0;
    }
}
