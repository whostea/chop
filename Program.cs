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
using Avalonia.Rendering.Composition;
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
            if (args.Length >= 3 && args[0] == "--fftbench") return Tests.FftBench(args[1], args[2..]);
            if (args.Length >= 2 && args[0] == "--updatetest") return Tests.UpdateTest(args[1]);
        }
        catch (Exception ex)
        {
            File.WriteAllText(args[1] + ".err.txt", ex.ToString());
            return 1;
        }
        Updater.Cleanup();
        if (Environment.GetEnvironmentVariable("CHOP_FFT") is string fv) { Cfg.ReadOnly = true; Cfg.I.BackgroundFft = fv == "1"; } // profiling
        StartFiles = args.Where(File.Exists).ToArray();
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                CompositionMode = new[]
                {
                    Win32CompositionMode.LowLatencyDxgiSwapChain,
                    Win32CompositionMode.WinUIComposition,
                    Win32CompositionMode.DirectComposition,
                    Win32CompositionMode.RedirectionSurface,
                }
            })
            .StartWithClassicDesktopLifetime(args);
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
        Width = 1360; Height = 800; MinWidth = 1000; MinHeight = 740;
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
    static readonly IBrush BgBrush = new SolidColorBrush(Color.FromRgb(11, 12, 15));
    static readonly object Wake = new();
    CompositionCustomVisual visual;
    int wakePending;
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var comp = ElementComposition.GetElementVisual(this)?.Compositor;
        if (comp == null || visual != null) return;
        visual = comp.CreateCustomVisual(new VisualHandler(this));
        visual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, visual);
        visual.SendHandlerMessage(Wake);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        visual?.SendHandlerMessage(false);
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var s = base.ArrangeOverride(finalSize);
        if (visual != null) { visual.Size = new Vector(s.Width, s.Height); visual.SendHandlerMessage(Wake); }
        return s;
    }

    public void Start()
    {
        Focus();
        if (Program.StartFiles.Length > 0)
            Stage.Push(new In { Kind = InKind.Drop, X = 520, Y = 240, Files = Program.StartFiles });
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

    // Keep the control hit-testable across the full window; the custom composition visual paints at native 240 Hz on the render thread.
    public override void Render(DrawingContext context) => context.FillRectangle(BgBrush, new Rect(Bounds.Size));

    sealed class VisualHandler(Surface s) : CompositionCustomVisualHandler
    {
        bool running = true, scheduled;

        public override void OnMessage(object message)
        {
            if (message is bool on) running = on;
            if (running) Invalidate();
        }

        public override void OnAnimationFrameUpdate()
        {
            scheduled = false;
            if (running) Invalidate();
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (!running) return;
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;
            using var lease = feature.Lease();
            float w = (float)EffectiveSize.X, h = (float)EffectiveSize.Y;
            if (w <= 0 || h <= 0) return;
            long t0 = Stopwatch.GetTimestamp();
            bool more = s.Stage.Frame(lease.SkCanvas, w, h, lease.GrContext);
            if (DumpPath != null && GpuSync && lease.GrContext != null) lease.GrContext.Flush(true, true); // wait for the GPU: frame cost incl. GPU
            if (DumpPath != null) { long dtk = Stopwatch.GetTimestamp() - t0; s.StageTicks += dtk; if (s.autoStarted && s.frameMs.Count < 100000) s.frameMs.Add(dtk * 1000.0 / Stopwatch.Frequency); if (AutoPlay && !s.autoStarted && s.Stage.P.Nodes.Count > 0 && s.Stage.Idle) { s.autoStarted = true; s.Stage.TogglePlay(); s.StageTicks = 0; s.frameMs.Clear(); s.frames = 0; s.up.Restart(); } }
            if (s.Dump(lease)) more = true;
            if (more && !scheduled)
            {
                scheduled = true;
                RegisterForNextAnimationFrameUpdate();
            }
        }
    }

    // CHOP_DUMP=file.png: after a few seconds the real window writes one of its own frames there and closes.
    // This checks the whole windowed path (render thread, input queue, scaling) without capturing the screen.
    static readonly string DumpPath = Environment.GetEnvironmentVariable("CHOP_DUMP");
    readonly Stopwatch up = Stopwatch.StartNew(); int frames; bool dumped;
    // CHOP_AUTOPLAY=1 with CHOP_DUMP: start playback once the files are in, so the frame cost is measured while playing.
    static readonly bool AutoPlay = Environment.GetEnvironmentVariable("CHOP_AUTOPLAY") == "1";
    bool autoStarted; long StageTicks; readonly List<double> frameMs = new();
    static readonly bool GpuSync = Environment.GetEnvironmentVariable("CHOP_GPUSYNC") == "1";

    bool Dump(ISkiaSharpApiLease lease)
    {
        frames++;
        if (DumpPath == null) return false;
        if (dumped) return true;
        if (up.Elapsed.TotalSeconds < 3.5) return true;
        double sec = up.Elapsed.TotalSeconds;
        dumped = true;
        try
        {
            var surf = lease.SkSurface;
            using var img = surf?.Snapshot();
            using var data = img?.Encode(SKEncodedImageFormat.Png, 100);
            if (data != null) File.WriteAllBytes(DumpPath, data.ToArray());
            File.WriteAllText(DumpPath + ".txt", $"frames {frames} in {sec:0.00} s = {frames / sec:0} fps, control {Bounds.Width}x{Bounds.Height}, surface {img?.Width}x{img?.Height}, nodes {Stage.P.Nodes.Count}, Stage.Frame {StageTicks * 1000.0 / Stopwatch.Frequency / Math.Max(1, frames):0.000} ms/frame, playing {Stage.Player.Playing}, frame ms median {Pct(0.5):0.000} p95 {Pct(0.95):0.000} (gpu sync {GpuSync})");
        }
        catch (Exception ex) { File.WriteAllText(DumpPath + ".txt", ex.ToString()); }
        Dispatcher.UIThread.Post(() => window.Close());
        return true;
    }

    double Pct(double q) { if (frameMs.Count == 0) return 0; var a = frameMs.ToArray(); Array.Sort(a); return a[(int)(q * (a.Length - 1))]; }

    public void Frame()
    {
        if (visual == null) return;
        if (Dispatcher.UIThread.CheckAccess()) { visual.SendHandlerMessage(Wake); return; }
        if (Interlocked.Exchange(ref wakePending, 1) != 0) return;
        Dispatcher.UIThread.Post(() => { wakePending = 0; visual?.SendHandlerMessage(Wake); }, DispatcherPriority.Render);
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
        // A handled key press produces no text input, so while a name is being typed the keys are let through
        // (and a shortcut such as M does not leak its own letter into the box it has just opened).
        e.Handled = !Stage.Editing || e.Key == Key.Tab;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text)) Stage.Push(new In { Kind = InKind.Text, Text = e.Text });
        e.Handled = true;
    }

    // ---------- IHost (called from the render thread, executed on the UI thread) ----------

    static void Ui(Action a) => Dispatcher.UIThread.Post(a);

    static readonly Cursor[] Cursors = { new(StandardCursorType.Arrow), new(StandardCursorType.SizeWestEast), new(StandardCursorType.Hand), new(StandardCursorType.SizeAll), new(StandardCursorType.Ibeam), new(StandardCursorType.BottomRightCorner) };
    public void SetCursor(int kind) => Ui(() => Cursor = Cursors[kind]);

    public void Title(string s) => Ui(() => window.Title = s);

    public void ToggleFullscreen() => Ui(() => window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen);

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
        public void ToggleFullscreen() { }
    }

    const int W = 1600, H = 900;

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

        // Speed curve: a ramp from 1x to 1.2x over the original length. The node must end where the
        // integral of the speed has covered the whole source, and both engines must render that length.
        s.TestApply(n => { n.Curve.Add(new CurvePt(0, 1)); n.Curve.Add(new CurvePt(n.Len, 1.2)); n.FitLen(); }, true);
        Line($"curve 1x -> 1.2x: node {p.Nodes[0].Len:0.000} s (expect {full * (Math.Sqrt(1.4) - 1) / 0.2:0.000}); " + Dur(s.ExportFile()) + " · " + s.Stats);
        s.TestApply(n => n.KeepPitch = true, true);
        Line("curve, keep pitch: " + Dur(s.ExportFile()) + " · " + s.Stats);
        s.TestApply(n => { n.Curve.Clear(); n.KeepPitch = false; n.FitLen(); }, true);
        Line($"curve removed: node {p.Nodes[0].Len:0.000} s");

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

        // Mouse edits: an edge must land exactly under the pointer, and the card must not scale while it is held.
        {
            s.Press(Key.Escape);
            Run(s, surf, 1.2); // let the camera settle
            var n0 = p.Nodes[0];
            double pps = s.Pps, len0 = n0.Len, pos0 = n0.Pos;
            float ym = s.ScreenY(n0.Y + Node.H * 0.6), xe = s.ScreenX(n0.End);
            s.Mouse(surf.Canvas, W, H, InKind.Move, xe - 2, ym);
            s.Mouse(surf.Canvas, W, H, InKind.Down, xe - 2, ym);
            float scale = 1, lift = 0;
            for (int i = 1; i <= 10; i++) { s.Mouse(surf.Canvas, W, H, InKind.Move, xe - 2 - i * 12, ym); Thread.Sleep(8); scale = Math.Max(scale, n0.Pop.X); lift = Math.Max(lift, n0.Lift.X); }
            float edge = s.ScreenX(n0.End);
            s.Mouse(surf.Canvas, W, H, InKind.Up, xe - 122, ym);
            Line($"trim right by 120 px: length changed by {(len0 - n0.Len) * pps:0.00} px, edge {edge - (xe - 122):0.00} px from the pointer (expect 2.00), card scale {scale:0.000}, lift {lift:0.000}");
            float xs = s.ScreenX(n0.Pos);
            s.Mouse(surf.Canvas, W, H, InKind.Move, xs + 2, ym);
            s.Mouse(surf.Canvas, W, H, InKind.Down, xs + 2, ym);
            for (int i = 1; i <= 10; i++) s.Mouse(surf.Canvas, W, H, InKind.Move, xs + 2 + i * 6, ym);
            s.Mouse(surf.Canvas, W, H, InKind.Up, xs + 62, ym);
            Line($"trim left by 60 px: start moved {(n0.Pos - pos0) * pps:0.00} px, source offset {n0.SrcStart * pps:0.00} px");
            int before = p.Nodes.Count;
            float xc = s.ScreenX(n0.Pos + n0.Len * 0.37);
            double tc = n0.Pos + n0.Len * 0.37;
            s.Mouse(surf.Canvas, W, H, InKind.Move, xc, ym);
            s.Press(Key.S); s.Frame(surf.Canvas, W, H);
            Line($"S under the mouse: nodes {before} -> {p.Nodes.Count}, cut {(n0.End - tc) * pps:0.00} px from the pointer");
            s.Press(Key.Z, true); s.Press(Key.Z, true); s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H);
            Line($"3 x undo: nodes {p.Nodes.Count}, first node {p.Nodes[0].Len:0.000} s");
            s.Mouse(surf.Canvas, W, H, InKind.Move, 900, 880);
        }

        // Names, notes, comments.
        foreach (var n in p.Nodes) n.Selected = n == p.Nodes[0];
        s.Press(Key.F2); s.Type("intro"); s.Press(Key.Enter);
        Line($"rename: '{p.Nodes[0].Name}'");
        p.Cursor = t0 + 3; s.Press(Key.M); s.Type("drop here"); s.Press(Key.Enter);
        Line($"note: {p.Marks.Count} at +{p.Marks[0].T - t0:0.00} s '{p.Marks[0].Text}'");
        foreach (var n in p.Nodes) n.Selected = n == p.Nodes[0];
        s.Press(Key.C); s.Type("verse"); s.Press(Key.Enter);
        Line($"comment: {p.Comments.Count} '{p.Comments[0].Text}' spans {p.Comments[0].T1 - p.Comments[0].T0:0.00} s around a {p.Nodes[0].Len:0.00} s node");
        s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H);
        Line($"undo of the rename: comment '{p.Comments[0].Text}'");
        Line(Clicks(outDir));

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

    /// <summary>
    /// Live mixer on a sine: edits that change nothing audible must keep the running voice, and an edit
    /// that does move the sound must cross-fade instead of jumping.
    /// </summary>
    static string Clicks(string outDir)
    {
        string path = Path.Combine(outDir, "sine.wav");
        using (var w = new NAudio.Wave.WaveFileWriter(path, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(48000, 1)))
        {
            var d = new float[48000 * 3];
            for (int i = 0; i < d.Length; i++) d[i] = 0.5f * MathF.Sin(i * 2 * MathF.PI * 440 / 48000);
            w.WriteSamples(d, 0, d.Length);
        }
        var c = Clip.Create(path); c.LoadTask.Wait();
        var pr = new Project { Rate = 48000 };
        var n = new Node { Clip = c, Pos = 0, Len = c.Seconds, Whole = true };
        pr.Nodes.Add(n);
        var mix = new Mixer(48000);
        mix.Load(pr); mix.SetRange(10, -1, -1); mix.Seek(0);
        var buf = new float[2048]; float prev = 0; bool have = false;
        float Pull(int blocks)
        {
            float worst = 0;
            for (int b = 0; b < blocks; b++)
            {
                mix.Read(buf, 0, buf.Length);
                for (int i = 0; i < buf.Length; i += 2) { if (have) worst = Math.Max(worst, Math.Abs(buf[i] - prev)); prev = buf[i]; have = true; }
            }
            return worst;
        }
        Pull(2); float natural = Pull(18);
        int b0 = mix.Built;
        n.GainDb = -3; n.Y += 36; n.Len -= 0.5; n.FadeOut = 0.2; mix.Load(pr);
        float s1 = Pull(4);
        n.Pos += 0.25; n.SrcStart += 0.25; n.Len -= 0.25; mix.Load(pr);
        float s2 = Pull(4);
        int b1 = mix.Built;
        n.Pos -= 0.0137; mix.Load(pr);
        float s3 = Pull(4);
        int b2 = mix.Built;
        n.Mute = true; float s4 = Pull(4);
        return $"live edits on a 440 Hz sine (biggest step between samples; the sine itself has {natural:0.0000}): gain/trim right/fade {s1:0.0000}, trim left {s2:0.0000}, voices rebuilt {b1 - b0}; move {s3:0.0000}, voices rebuilt {b2 - b1}; mute {s4:0.0000}";
    }

    /// <summary>Background visualiser cost on its own (CPU raster, 1920x1080), plus one frame of it as an image.</summary>
    public static int FftBench(string png, string[] files)
    {
        Cfg.ReadOnly = true;
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, W, H);
        s.DropFiles(new[] { files[0] }, 260, 200, false);
        WaitLoaded(s, surf);
        s.P.Cursor = s.P.Nodes[0].Pos + 20;
        s.TogglePlay(); Run(s, surf, 0.5);
        using var big = SKSurface.Create(new SKImageInfo(1920, 1080));
        s.BenchFft(big.Canvas, 1920, 1080, 30); // warm up
        double ms = s.BenchFft(big.Canvas, 1920, 1080, 300);
        using (var img = big.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png, data.ToArray());
        s.TogglePlay();
        File.WriteAllText(png + ".txt", $"visualiser update+draw: {ms:0.000} ms per frame at 1920x1080 (CPU raster)");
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
        c.Pos = t0 + 8; c.Y = p.Nodes[0].Y + 144; c.GainDb = -6;
        // A tempo ramp: flat for the first half, then up to 1.2x.
        c.Curve.Add(new CurvePt(0, 1)); c.Curve.Add(new CurvePt(c.Len * 0.45, 1)); c.Curve.Add(new CurvePt(c.Len, 1.2)); c.FitLen();
        c.Curve[^1] = new CurvePt(c.Len, 1.2); c.FitLen();
        if (files.Length > 2) { s.DropFiles(new[] { files[1] }, 260, 500, false); WaitLoaded(s, surf); p.Nodes[^1].Pos = t0 + 30; p.Nodes[^1].Y = p.Nodes[0].Y + 288; p.Nodes[^1].Mute = true; }
        p.Nodes[0].Label = "intro";
        p.Marks.Add(new Mark { T = t0 + 12, Text = "drop", Hue = 0 });
        p.Marks.Add(new Mark { T = t0 + 34, Text = "bridge", Hue = 1 });
        p.Marks.Add(new Mark { T = t0 + 44, Hue = 4 });
        p.Comments.Add(new Comment { T0 = t0 - 1, T1 = t0 + 27, Y0 = p.Nodes[0].Y - 40, Y1 = p.Nodes[0].Y + Node.H + 14, Text = "verse A", Hue = 2 });
        s.Press(Key.Escape);
        p.Start = t0 + 4; p.EndMark = t0 + 52; p.Cursor = t0 + 17; p.Touch();
        s.Press(Key.F);
        foreach (var n in p.Nodes) n.Selected = n == c;
        Run(s, surf, 1.2);
        s.TogglePlay(); Run(s, surf, 0.5);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png, data.ToArray());
        s.TogglePlay();
        s.SetCurveMode(true); Run(s, surf, 0.6);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".curve.png", data.ToArray());
        s.SetCurveMode(false);
        foreach (var n in p.Nodes) n.Selected = n == p.Nodes[0];
        s.Press(Key.F2); s.Type("intro (renamed)"); Run(s, surf, 0.5);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".rename.png", data.ToArray());
        s.Press(Key.Escape);
        s.Press(Key.F1); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".help.png", data.ToArray());
        s.Press(Key.F1);
        s.FakeDownload(true);
        s.OpenSettings(); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".settings.png", data.ToArray());
        return 0;
    }

    public static int UpdateTest(string report)
    {
        var info = Task.Run(Updater.Check).Result;
        if (info == null) { File.WriteAllText(report, $"current {Updater.Current}: up to date"); return 0; }
        var sw = Stopwatch.StartNew();
        var job = Task.Run(() => Updater.Apply(info));
        var log = new StringBuilder();
        while (!job.Wait(2000)) log.AppendLine($"{sw.Elapsed.TotalSeconds:0}s: {Updater.Got}/{Updater.Total} bytes, {Updater.Speed / 1e3:0} KB/s");
        job.Wait();
        File.WriteAllText(report, $"current {Updater.Current} -> {info.Version}, compressed: {info.GzUrl != null}, sha256 from release: {info.Sha256 != null}, swapped in {sw.Elapsed.TotalSeconds:0.0} s" + Environment.NewLine + log);
        return 0;
    }
}
