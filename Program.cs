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
            if (args.Length >= 3 && args[0] == "--wavebench") return Tests.WaveBench(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--uibench") return Tests.UiBench(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--stress") return Tests.Stress(args[1], args[2]);
            if (args.Length >= 3 && args[0] == "--fftbench") return Tests.FftBench(args[1], args[2..]);
            if (args.Length >= 2 && args[0] == "--updatetest") return Tests.UpdateTest(args[1]);
        }
        catch (Exception ex)
        {
            File.WriteAllText(args[1] + ".err.txt", ex.ToString());
            return 1;
        }
        Updater.Cleanup();
        Updater.RegisterProjectType();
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
        Closed += (_, _) => { surface.Stage.SaveSessionFromUi(); surface.Stage.Player.Dispose(); };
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
        // The canvas of the last run comes back, unless Chop was started to open a project.
        Stage.AutoSave = true;
        // On the render thread, never under Sync here (see Stage.Later); queued work runs before the dropped files.
        if (!Program.StartFiles.Any(ProjectFile.Is)) Stage.Later(() => Stage.RestoreSession());
        if (Program.StartFiles.Length > 0)
            Stage.Push(new In { Kind = InKind.Drop, X = 520, Y = 240, Files = Program.StartFiles });
        if (Cfg.I.CheckUpdates) Stage.Later(() => Stage.CheckUpdate(false));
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
            bool more = s.Stage.Frame(lease.SkCanvas, w, h, lease.GrContext, lease.SkSurface);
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

    static readonly Cursor[] Cursors = { new(StandardCursorType.Arrow), new(StandardCursorType.SizeWestEast), new(StandardCursorType.Hand), new(StandardCursorType.SizeAll), new(StandardCursorType.Ibeam), new(StandardCursorType.BottomRightCorner), new(StandardCursorType.SizeNorthSouth) };
    public void SetCursor(int kind) => Ui(() => Cursor = Cursors[kind]);

    public void Title(string s) => Ui(() => window.Title = s);

    public void ToggleFullscreen() => Ui(() => window.WindowState = window.WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen);

    public void Open(string pathOrUrl) => Ui(() => { try { Process.Start(new ProcessStartInfo(pathOrUrl) { UseShellExecute = true }); } catch { } });

    public void Reveal(string path) => Ui(() =>
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", "/select,\"" + path + "\"");
            else if (OperatingSystem.IsMacOS()) Process.Start("open", new[] { "-R", path });
            else Process.Start(new ProcessStartInfo(Path.GetDirectoryName(path) ?? path) { UseShellExecute = true });
        }
        catch { }
    });

    public void CopyText(string text) => Ui(async () =>
    {
        try { if (window.Clipboard != null) await window.Clipboard.SetTextAsync(text); } catch { }
    });

    public void DragFiles(string[] paths) => Ui(async () =>
    {
        try
        {
            var files = new List<IStorageFile>();
            foreach (var p in paths) if (await window.StorageProvider.TryGetFileFromPathAsync(p) is { } f) files.Add(f);
            if (files.Count == 0 || lastPress == null) return;
            var data = new DataObject();
            data.Set(DataFormats.Files, files.ToArray());
            await DragDrop.DoDragDrop(lastPress, data, DragDropEffects.Copy);
        }
        catch { }
        // The drag swallowed the button release: tell the stage it is up.
        Stage.Push(new In { Kind = InKind.Up, Button = 0, X = (float)lastPos.X, Y = (float)lastPos.Y });
    });

    public void CopyFiles(string[] paths) => Ui(async () =>
    {
        try
        {
            var files = new List<IStorageFile>();
            foreach (var p in paths) if (await window.StorageProvider.TryGetFileFromPathAsync(p) is { } f) files.Add(f);
            if (files.Count == 0 || window.Clipboard == null) return;
            var data = new DataObject();
            data.Set(DataFormats.Files, files.ToArray());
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
        var r = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Add audio, images or video, or open a .chop project", AllowMultiple = true });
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
        public string[] Dragged;
        public void DragFiles(string[] paths) => Dragged = paths;
        public void CopyFiles(string[] paths) { Copied = paths[0]; CopiedAll = paths; }
        public string[] CopiedAll;
        public void PickFolder(Action<string> done) { }
        public void PickFiles(Action<string[]> done) { }
        public void SaveAs(string suggested, Action<string> done) { }
        public void Open(string pathOrUrl) { }
        public string Revealed, Text;
        public void Reveal(string path) => Revealed = path;
        public void CopyText(string text) => Text = text;
        public void SetCursor(int kind) { }
        public void ToggleFullscreen() { }
    }

    const int W = 1600, H = 900;

    static void Run(Stage s, SKSurface surf, double sec)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < sec) { s.Frame(surf.Canvas, W, H, null, surf); Thread.Sleep(4); }
    }

    static void WaitLoaded(Stage s, SKSurface surf)
    {
        for (int i = 0; i < 20000; i++)
        {
            s.Frame(surf.Canvas, W, H, null, surf);
            if (s.P.Nodes.Count > 0 && s.P.Nodes.All(n => !n.Clip.Loading) && s.Idle) return;
            Thread.Sleep(2);
        }
    }

    static string Dur(string f)
    {
        using var r = new NAudio.Wave.WaveFileReader(f);
        return $"{Path.GetFileName(f)} = {r.TotalTime.TotalSeconds:0.000} s";
    }

    /// <summary>Everything the canvas holds, as one comparable line.</summary>
    static string Sig(Project p)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        foreach (var n in p.Nodes)
            sb.Append(string.Format(inv, "[{0}|{1}|{2:0.######}|{3:0.######}|{4:0.######}|{5:0.###}|{6:0.##}|{7}|{8}|{9:0.###}|{10}|{11}|{12}]",
                Path.GetFileName(n.Clip.Path), n.Label, n.Pos, n.Len, n.SrcStart, n.Y, n.Hgt, n.Rate, n.Semis, n.GainDb, n.Mute, n.KeepPitch,
                string.Join(",", n.Auto.Select(a => a == null ? "-" : string.Join(";", a.Select(q => q.U.ToString("0.####", inv) + ":" + q.V.ToString("0.####", inv)))))));
        foreach (var q in p.Zones) sb.Append(string.Format(inv, "Z[{0:0.###}..{1:0.###} {2}]", q.T0, q.T1, string.Join(";", q.Pts.Select(x => x.U.ToString("0.###", inv) + ":" + x.V.ToString("0.###", inv)))));
        foreach (var m in p.Marks) sb.Append(string.Format(inv, "M[{0:0.###} {1}]", m.T, m.Text));
        foreach (var c in p.Comments) sb.Append(string.Format(inv, "C[{0:0.###} {1}]", c.T0, c.Text));
        sb.Append(string.Format(inv, "S{0:0.###} E{1:0.###} R{2}", p.Start, p.End, p.Rate));
        return sb.ToString();
    }

    static void ExportZoneTest(string[] files, string outDir, SKSurface surf, Action<string> Line)
    {
        var host = new NoHost();
        var s = new Stage { Host = host, TestMode = true };
        var p = s.P;
        s.Frame(surf.Canvas, W, H, null, surf);
        s.DropFiles(new[] { files[0], files[0], files[^1] }, 300, 300, true);
        WaitLoaded(s, surf);
        // Three rows: two of the same file at t = 0, the third further right.
        p.Nodes[0].Pos = 0; p.Nodes[0].Y = 0; p.Nodes[1].Pos = 0; p.Nodes[1].Y = 200; p.Nodes[2].Pos = 5; p.Nodes[2].Y = 400;
        foreach (var n in p.Nodes) n.Hgt = 96;
        p.Touch();
        s.Press(Key.F); Run(s, surf, 1.2);
        var n0 = p.Nodes[0]; var n1 = p.Nodes[1];

        // E around one selected node.
        foreach (var n in p.Nodes) n.Selected = n == n0;
        s.Press(Key.E);
        var e1 = p.Zones.FirstOrDefault(q => q.Export);
        Line($"export zone by E: made {e1 != null}, covers {e1?.T0:0.00}..{e1?.T1:0.00} s, nodes inside {s.ExCount(e1)}");
        e1.T0 = 2; e1.T1 = 6; p.Touch();

        // Alt-drag on empty canvas draws a second one, around the second row only.
        s.AltDrag(surf.Canvas, W, H, s.ScreenX(1), s.ScreenY(n1.Y - 20), s.ScreenX(4), s.ScreenY(n1.Bottom + 20));
        var e2 = p.Zones.Where(q => q.Export).FirstOrDefault(q => q != e1);
        Line($"Alt-drag: second zone {e2 != null}, {e2?.T0:0.00}..{e2?.T1:0.00} s, nodes inside {(e2 == null ? -1 : s.ExCount(e2))}, export zones {p.Zones.Count(q => q.Export)}, playback zones {p.FrozenZones().Length}");
        Run(s, surf, 0.5);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 90)) File.WriteAllBytes(Path.Combine(outDir, "exportzones.png"), data.ToArray());

        // Drag the tab out: one file of exactly the zone.
        var (dx, dy) = s.ExDragPoint(e1);
        s.Mouse(surf.Canvas, W, H, InKind.Move, dx, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Down, dx, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Move, dx + 40, dy + 10);
        s.Mouse(surf.Canvas, W, H, InKind.Up, dx + 40, dy + 10);
        string f1 = host.Dragged?.FirstOrDefault();
        Line($"drag the DRAG tab: {host.Dragged?.Length ?? 0} file, {(f1 == null ? "none" : Dur(f1))}");

        // Only the nodes inside: the zone around row 1 must equal that node alone rendered over the same time.
        var solo = p.Nodes.Where(n => n != n0).ToList();
        foreach (var n in solo) n.Mute = true;
        p.Start = 2; p.EndMark = 6; p.Touch();
        string whole = s.ExportFile();
        foreach (var n in solo) n.Mute = false;
        p.Touch();
        bool same = f1 != null && File.ReadAllBytes(f1).AsSpan(100).SequenceEqual(File.ReadAllBytes(whole).AsSpan(100));
        Line($"zone takes only the nodes it overlaps: bit-identical to the same node rendered alone {same}");

        // Click (no drag) copies; with both selected, one drag takes both.
        (dx, dy) = s.ExDragPoint(e2);
        s.Mouse(surf.Canvas, W, H, InKind.Move, dx, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Down, dx, dy); s.Mouse(surf.Canvas, W, H, InKind.Up, dx, dy);
        Line($"click on DRAG: copied {host.CopiedAll?.Length ?? 0} file {Path.GetFileName(host.Copied)}");
        e1.Selected = e2.Selected = true;
        host.Dragged = null;
        (dx, dy) = s.ExDragPoint(e1);
        s.Mouse(surf.Canvas, W, H, InKind.Move, dx, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Down, dx, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Move, dx + 40, dy);
        s.Mouse(surf.Canvas, W, H, InKind.Up, dx + 40, dy);
        Line($"two selected, drag one tab: {host.Dragged?.Length ?? 0} files ({string.Join(", ", host.Dragged?.Select(Path.GetFileName) ?? Array.Empty<string>())})");

        // Rename by double-clicking the title; the file follows the name.
        var (tx, ty) = s.ExTitlePoint(e1);
        s.Mouse(surf.Canvas, W, H, InKind.Move, tx, ty);
        s.Mouse(surf.Canvas, W, H, InKind.Down, tx, ty); s.Mouse(surf.Canvas, W, H, InKind.Up, tx, ty);
        s.Mouse(surf.Canvas, W, H, InKind.Down, tx, ty, 0, 2); s.Mouse(surf.Canvas, W, H, InKind.Up, tx, ty, 0, 2);
        s.Type("kick loop"); s.Press(Key.Enter);
        Line($"rename: '{e1.Name}', file {Path.GetFileName(s.ExportZone(e1))} · the other keeps '{e2.Name}'");

        // Play button: plays just that cut.
        var (px, py) = s.ExPlayPoint(e2);
        p.Cursor = 0;
        s.Mouse(surf.Canvas, W, H, InKind.Move, px, py);
        s.Mouse(surf.Canvas, W, H, InKind.Down, px, py); s.Mouse(surf.Canvas, W, H, InKind.Up, px, py);
        Run(s, surf, 1.0);
        Line($"play button: solo {s.SoloZone == e2}, playhead {p.Cursor:0.00} s inside {e2.T0:0.00}..{e2.T1:0.00}");
        s.TogglePlay();

        // Saved with the project; Ctrl+Shift+E writes them all.
        string pj = Path.Combine(outDir, "zones.chop");
        s.WriteProject(pj);
        var s2 = new Stage { Host = new NoHost(), TestMode = true };
        s2.Frame(surf.Canvas, W, H, null, surf);
        s2.OpenProject(pj);
        Line($"saved and reopened: export zones {s2.P.Zones.Count(q => q.Export)}, names {string.Join(", ", s2.P.Zones.Where(q => q.Export).Select(q => q.Name == "" ? "(auto)" : q.Name))}");
        host.Revealed = null;
        s.Press(Key.E, true, true);
        Line($"Ctrl+Shift+E: shows {Path.GetFileName(host.Revealed)} in the export folder");
        // Moving a frame or its edges never reloads the mix: it is not part of playback.
    }

    static void ProjectTest(Stage s, string[] files, string outDir, SKSurface surf, Action<string> Line)
    {
        var p = s.P;
        // Give it something of everything: an automation curve, a mark, a comment, a custom range.
        p.Nodes[0].Auto[Fx.Pan] = new List<ZPt> { new(0, -1), new(1, 1) }; Bez.Smooth(p.Nodes[0].Auto[Fx.Pan]);
        p.Nodes[0].Label = "verse one"; p.Start = p.Nodes[0].Pos + 1; p.EndMark = p.Start + 5; p.Touch();
        string proj = Path.Combine(outDir, "proj", "song.chop");
        bool ok = s.WriteProject(proj);
        string before = Sig(p);
        string expA = s.ExportFile();
        var s2 = new Stage { Host = new NoHost(), TestMode = true };
        s2.Frame(surf.Canvas, W, H, null, surf);
        s2.OpenProject(proj);
        WaitLoaded(s2, surf);
        string after = Sig(s2.P);
        string expB = s2.ExportFile();
        bool same = File.ReadAllBytes(expA).AsSpan().Slice(100).SequenceEqual(File.ReadAllBytes(expB).AsSpan().Slice(100));
        Line($"project: saved {ok} ({new FileInfo(proj).Length / 1024.0:0.0} KB, {p.Nodes.Count} nodes, {p.Zones.Count} zones, {p.Marks.Count} notes, {p.Comments.Count} comments), reopened identical {before == after}, export of the reopened project bit-identical {same}, name '{s2.ProjectPath != null && Path.GetFileName(s2.ProjectPath) == "song.chop"}', unsaved {s2.Dirty}");
        if (before != after) { Line("  before: " + before); Line("  after:  " + after); }

        // Session: autosave after an edit, restore in a fresh stage as after a restart.
        ProjectFile.SessionPath = Path.Combine(outDir, "session.chop");
        s2.EnableAutoSave();
        s2.Press(Key.Z); // a speed zone at the playhead: an edit
        s2.Frame(surf.Canvas, W, H, null, surf);
        s2.ForceAutoSave();
        string live = Sig(s2.P);
        var s3 = new Stage { Host = new NoHost(), TestMode = true };
        bool restored;
        lock (s3.Sync) restored = s3.RestoreSession();
        s3.Frame(surf.Canvas, W, H, null, surf);
        Line($"session: autosaved after an edit, restored {restored}, identical {Sig(s3.P) == live}, project name kept {s3.ProjectPath == s2.ProjectPath}, unsaved mark kept {s3.Dirty}");
        // Ctrl+S on a named project writes it in place, Ctrl+N clears, Ctrl+Z brings the canvas back.
        s3.Press(Key.S, true);
        Line($"Ctrl+S: unsaved {s3.Dirty}, project now has {ProjectFile.Read(proj).Zones.Count} zones");
        int nn = s3.P.Nodes.Count;
        s3.Press(Key.N, true);
        int afterNew = s3.P.Nodes.Count;
        s3.Press(Key.Z, true);
        Line($"Ctrl+N: nodes {nn} -> {afterNew}, Ctrl+Z -> {s3.P.Nodes.Count}");

        // A folder moved with its project: files are found by their relative paths. Then a file goes missing.
        string d1 = Path.Combine(outDir, "moveme"), d2 = Path.Combine(outDir, "moved");
        try { Directory.Delete(d1, true); } catch { }
        try { Directory.Delete(d2, true); } catch { }
        Directory.CreateDirectory(Path.Combine(d1, "audio"));
        string wav = Path.Combine(d1, "audio", "a" + Path.GetExtension(files[0])); // not a WAV: those are mapped in place and stay locked
        File.Copy(files[0], wav);
        var s4 = new Stage { Host = new NoHost(), TestMode = true };
        s4.Frame(surf.Canvas, W, H, null, surf);
        s4.DropFiles(new[] { wav }, 300, 300, false);
        WaitLoaded(s4, surf);
        s4.WriteProject(Path.Combine(d1, "p.chop"));
        Directory.Move(d1, d2);
        var s5 = new Stage { Host = new NoHost(), TestMode = true };
        s5.Frame(surf.Canvas, W, H, null, surf);
        s5.OpenProject(Path.Combine(d2, "p.chop"));
        WaitLoaded(s5, surf);
        Line($"moved folder: node found at {Path.GetRelativePath(outDir, s5.P.Nodes[0].Clip.Path)}, missing {s5.P.Nodes[0].Clip.Missing}");
        string movedWav = s5.P.Nodes[0].Clip.Path;
        File.Delete(movedWav);
        var s6 = new Stage { Host = new NoHost(), TestMode = true };
        s6.Frame(surf.Canvas, W, H, null, surf);
        s6.OpenProject(Path.Combine(d2, "p.chop"));
        Run(s6, surf, 0.5);
        string ex = null;
        try { s6.P.EndMark = 2; s6.P.Touch(); ex = s6.ExportFile(); } catch (Exception e) { ex = "threw " + e.Message; }
        Line($"missing file: nodes kept {s6.P.Nodes.Count}, missing {s6.P.Nodes.FirstOrDefault()?.Clip.Missing}, length kept {s6.P.Nodes.FirstOrDefault()?.Len:0.000} s, export {(ex == null ? "none" : ex.StartsWith("threw") ? ex : Dur(ex))}");
    }

    public static int SelfTest(string outDir, string[] files)
    {
        Directory.CreateDirectory(outDir);
        Cfg.ReadOnly = true;
        Cfg.I.ExportDir = outDir; Cfg.I.Format = "WAV"; Cfg.I.Normalize = false; Cfg.I.Loop = false; Cfg.I.MonitorDb = -60; Cfg.I.WavBits = 24;
        var sb = new StringBuilder();
        void Line(string t) { sb.AppendLine(t); File.AppendAllText(Path.Combine(outDir, "selftest.live.txt"), t + Environment.NewLine); }

        // 1. Header probe against a full decode.
        foreach (string f in files)
        {
            var sw = Stopwatch.StartNew();
            var meta = Probe.Read(f);
            double probeMs = sw.Elapsed.TotalMilliseconds;
            var c = Clip.Create(f);
            c.WaitPcm();
            Line($"{Path.GetFileName(f)}: header {meta?.Seconds:0.000} s in {probeMs:0.00} ms | decoded {c.Seconds:0.000} s, {c.Rate} Hz x{c.Channels} via {c.Decoder}, open {c.OpenMs:0} ms, all {c.DecodeMs:0} ms ({c.Seconds / (c.DecodeMs / 1000):0}x realtime) {c.Error}");
        }

        // 2. Editing and export through the stage.
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var host = new NoHost();
        var s = new Stage { Host = host, TestMode = true };
        var p = s.P;
        s.Frame(surf.Canvas, W, H, null, surf);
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

        // Automation: a gain curve down to silence and a low-pass sweep change what is rendered.
        {
            var nA = p.Nodes[0];
            float Peak(string f) { using var wr = new NAudio.Wave.WaveFileReader(f); var rd = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wr); var buf = new float[1 << 16]; float pk = 0; int k; while ((k = rd.Read(buf, 0, buf.Length)) > 0) for (int i = 0; i < k; i++) pk = Math.Max(pk, Math.Abs(buf[i])); return pk; }
            float p0 = Peak(s.ExportFile());
            s.TestApply(n => n.Auto[Fx.Gain] = new List<ZPt> { new(0, -1), new(1, -1) }, true);
            float p1 = Peak(s.ExportFile());
            s.TestApply(n => n.Auto[Fx.Gain] = null, true);
            s.TestApply(n => { var l = new List<ZPt> { new(0, 0.2), new(1, 0.2) }; n.Auto[Fx.LowPass] = l; }, true);
            float p2 = Peak(s.ExportFile());
            s.TestApply(n => { n.Auto[Fx.LowPass] = null; n.Auto[Fx.Pan] = new List<ZPt> { new(0, -1), new(1, -1) }; }, true);
            string pf = s.ExportFile(); float pr = 0;
            using (var wr = new NAudio.Wave.WaveFileReader(pf)) { var rd = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(wr); var buf = new float[1 << 16]; int k; while ((k = rd.Read(buf, 0, buf.Length)) > 0) for (int i = 1; i < k; i += 2) pr = Math.Max(pr, Math.Abs(buf[i])); }
            s.TestApply(n => n.Auto[Fx.Pan] = null, true);
            Line($"automation: peak {p0:0.000}; gain curve at -inf -> {p1:0.0000}; low-pass at {Fx.HzText(Fx.Hz(0.2))} -> {p2:0.000}; pan hard left -> right channel peak {pr:0.0000}");
        }

        // Speed zones: the export lasts the integral of 1 / speed, the pitch is kept, the tracks do not stretch.
        {
            double z0 = p.Nodes[0].Pos;
            var half = new SpeedZone { T0 = z0 + 5, T1 = z0 + 15, Y = 300 };
            half.Pts.Add(new ZPt(0, -1)); half.Pts.Add(new ZPt(1, -1)); half.Smooth();
            p.Zones.Add(half); p.Touch(); s.Player.Reload(p);
            Line($"zone 0.5x over 10 s: expect {full + 10:0.000} s; " + Dur(s.ExportFile()) + " · " + s.Stats + $" · node still {p.Nodes[0].Len:0.000} s");
            var ramp = new SpeedZone { T0 = z0 + 20, T1 = z0 + 30, Y = 500 };
            ramp.Pts.Add(new ZPt(0, 0)); ramp.Pts.Add(new ZPt(1, 1)); ramp.Smooth();
            p.Zones.Add(ramp); p.Touch(); s.Player.Reload(p);
            double want = SpeedZone.PlayTime(p.FrozenZones(), p.Start, p.End);
            Line($"+ ramp 1x -> 2x over 10 s: expect {want:0.000} s; " + Dur(s.ExportFile()) + " · " + s.Stats);
            p.Zones.Clear(); p.Touch(); s.Player.Reload(p);
            Line($"zones removed: " + Dur(s.ExportFile()));
        }

        double t0 = p.Nodes[0].Pos;
        s.Press(Key.Escape); p.Cursor = t0 + 10; s.Press(Key.S); s.Frame(surf.Canvas, W, H, null, surf);
        Line($"split at +10 s: nodes {p.Nodes.Count}");
        foreach (var n in p.Nodes) n.Selected = n.Pos > t0 + 1;
        s.Press(Key.Delete); s.Frame(surf.Canvas, W, H, null, surf);
        Line($"deleted tail: length {p.End - t0:0.000} (expect 10)");
        s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H, null, surf);
        Line($"undo: nodes {p.Nodes.Count}, length {p.End - t0:0.000}");
        s.Press(Key.Y, true); s.Frame(surf.Canvas, W, H, null, surf);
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
            s.Press(Key.S); s.Frame(surf.Canvas, W, H, null, surf);
            Line($"S under the mouse: nodes {before} -> {p.Nodes.Count}, cut {(n0.End - tc) * pps:0.00} px from the pointer");
            s.Press(Key.Z, true); s.Press(Key.Z, true); s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H, null, surf);
            Line($"3 x undo: nodes {p.Nodes.Count}, first node {p.Nodes[0].Len:0.000} s");
            n0 = p.Nodes[0]; pos0 = n0.Pos; // undo swaps in copies

            // Taller node: pull the bottom edge.
            float h0 = n0.Hgt, y00 = n0.Y, yb = s.ScreenY(n0.Bottom) - 2, xm = s.ScreenX(n0.Pos + n0.Len * 0.5);
            s.Mouse(surf.Canvas, W, H, InKind.Move, xm, yb);
            s.Mouse(surf.Canvas, W, H, InKind.Down, xm, yb);
            for (int i = 1; i <= 8; i++) s.Mouse(surf.Canvas, W, H, InKind.Move, xm, yb + i * 10);
            s.Mouse(surf.Canvas, W, H, InKind.Up, xm, yb + 80);
            Line($"bottom edge down 80 px: height {h0:0} -> {n0.Hgt:0} world units ({(n0.Hgt - h0) * s.ZoomLevel:0} px), moved {n0.Pos - pos0:0.000} s / {n0.Y - y00:0} up-down");

            // One zoom for both axes, anchored at the cursor.
            double wt = n0.Pos + n0.Len * 0.3; float wy = n0.Y + 20;
            float sx0 = s.ScreenX(wt), sy0 = s.ScreenY(wy);
            double zz0 = s.ZoomLevel;
            for (int i = 0; i < 3; i++) s.Wheel(surf.Canvas, W, H, sx0, sy0, 1);
            Run(s, surf, 0.6);
            Line($"wheel x3 at a point: zoom {zz0:0.###} -> {s.ZoomLevel:0.###} (x{s.ZoomLevel / zz0:0.000}, both axes), point moved {s.ScreenX(wt) - sx0:0.00}, {s.ScreenY(wy) - sy0:0.00} px");
            for (int i = 0; i < 3; i++) s.Wheel(surf.Canvas, W, H, sx0, sy0, -1);
            Run(s, surf, 0.6);

            // Right click without a drag opens the node's controls; a right drag pans and opens nothing.
            float rx = s.ScreenX(n0.Pos + n0.Len * 0.5), ry = s.ScreenY(n0.Y + n0.Hgt * 0.6);
            s.Mouse(surf.Canvas, W, H, InKind.Move, rx, ry);
            s.Mouse(surf.Canvas, W, H, InKind.Down, rx, ry, 1);
            s.Mouse(surf.Canvas, W, H, InKind.Up, rx, ry, 1);
            bool opened = s.Ctx == n0;
            s.Press(Key.Escape);
            s.Mouse(surf.Canvas, W, H, InKind.Down, rx, ry, 1);
            for (int i = 1; i <= 5; i++) s.Mouse(surf.Canvas, W, H, InKind.Move, rx + i * 20, ry);
            s.Mouse(surf.Canvas, W, H, InKind.Up, rx + 100, ry, 1);
            Line($"right click: controls open {opened}; right drag: controls open {s.Ctx != null}");
            Run(s, surf, 1.0);

            // Speed zone: Z adds one under the node and opens its panel; dragging its body moves it; its curve is
            // drawn in the panel under it (click adds a point, dragging bends it).
            s.Press(Key.Escape); foreach (var n in p.Nodes) n.Selected = n == n0;
            s.Press(Key.Z);
            var zn = p.Zones[^1];
            Line($"Z: zone {zn.Len:0.000} s, panel open {s.Ctx == zn}");
            s.Press(Key.Escape);
            s.Press(Key.F); Run(s, surf, 1.2);
            double zt0 = zn.T0, np0 = n0.Pos;
            float zx = s.ScreenX(zn.T0 + zn.Len * 0.5), zy = s.ScreenY(zn.Y + zn.Hgt * 0.5);
            s.Mouse(surf.Canvas, W, H, InKind.Move, zx, zy);
            s.Mouse(surf.Canvas, W, H, InKind.Down, zx, zy);
            for (int i = 1; i <= 5; i++) s.Mouse(surf.Canvas, W, H, InKind.Move, zx + i * 20, zy);
            s.Mouse(surf.Canvas, W, H, InKind.Up, zx + 100, zy);
            Line($"zone body dragged 100 px: moved {(zn.T0 - zt0) * s.Pps:0.0} px, node moved {n0.Pos - np0:0.000} s");
            zx = s.ScreenX(zn.T0 + zn.Len * 0.5); zy = s.ScreenY(zn.Y + zn.Hgt * 0.5);
            s.Mouse(surf.Canvas, W, H, InKind.Move, zx, zy);
            s.Mouse(surf.Canvas, W, H, InKind.Down, zx, zy, 1);
            s.Mouse(surf.Canvas, W, H, InKind.Up, zx, zy, 1);
            Run(s, surf, 1.0);
            var (ea, eu0, eu1) = s.Editor;
            Line($"right click on the zone: panel open {s.Ctx == zn}, editor {ea.Width:0}x{ea.Height:0} px under the zone {ea.Top > s.ScreenY(zn.Bottom)}, aligned with it: u0 {eu0:0} vs {s.ScreenX(zn.T0):0}, u1 {eu1:0} vs {s.ScreenX(zn.T1):0}");
            float ex = eu0 + (eu1 - eu0) * 0.5f, ey = ea.MidY;
            s.Mouse(surf.Canvas, W, H, InKind.Move, ex, ey);
            s.Mouse(surf.Canvas, W, H, InKind.Down, ex, ey);
            for (int i = 1; i <= 6; i++) s.Mouse(surf.Canvas, W, H, InKind.Move, ex, ey - i * 6);
            s.Mouse(surf.Canvas, W, H, InKind.Up, ex, ey - 36);
            var (lo2, hi2) = zn.Range();
            Line($"click+drag up in the zone's curve: points {zn.Pts.Count}, speed {lo2:0.00}..{hi2:0.00}x, zone moved {zn.T0 - zt0 - 100 / s.Pps:0.000} s, plays {SpeedZone.PlayTime(new[] { zn }, zn.T0, zn.T1):0.000} s of {zn.Len:0.000}");

            // Gain curve of a node, drawn in its panel.
            s.Press(Key.Escape);
            s.OpenControls(n0); Run(s, surf, 1.0);
            s.SetLane(Fx.Gain); s.Frame(surf.Canvas, W, H, null, surf);
            (ea, eu0, eu1) = s.Editor;
            float gx = eu0 + (eu1 - eu0) * 0.5f;
            s.Mouse(surf.Canvas, W, H, InKind.Move, gx, ea.Bottom - 14);
            s.Mouse(surf.Canvas, W, H, InKind.Down, gx, ea.Bottom - 14);
            s.Mouse(surf.Canvas, W, H, InKind.Up, gx, ea.Bottom - 14);
            var ga = n0.Auto[Fx.Gain];
            Line($"node panel: u0 {eu0:0} vs node {s.ScreenX(n0.Pos):0}..{s.ScreenX(n0.End):0}; click low in the middle of the gain curve: points {ga?.Count}, value there {Fx.Format(Fx.Gain, n0.AutoAt(Fx.Gain, 0.5))}, at the ends {Fx.Format(Fx.Gain, n0.AutoAt(Fx.Gain, 0))}");
            s.Press(Key.Escape); Run(s, surf, 0.6);
            // Double click on a node's body opens its panel and leaves the markers alone.
            {
                s.Press(Key.F); Run(s, surf, 1.2);
                double ms0 = p.Start, me0 = p.EndMark;
                float dx = s.ScreenX(n0.Pos + n0.Len * 0.5), dy = s.ScreenY(n0.Y + n0.Hgt * 0.7);
                s.Mouse(surf.Canvas, W, H, InKind.Move, dx, dy);
                s.Mouse(surf.Canvas, W, H, InKind.Down, dx, dy); s.Mouse(surf.Canvas, W, H, InKind.Up, dx, dy);
                s.Mouse(surf.Canvas, W, H, InKind.Down, dx, dy, 0, 2); s.Mouse(surf.Canvas, W, H, InKind.Up, dx, dy, 0, 2);
                Line($"double click on the node body: panel open {s.Ctx == n0}, markers unchanged {p.Start == ms0 && (p.EndMark == me0 || double.IsNaN(p.EndMark) && double.IsNaN(me0))}");
                s.Press(Key.Escape);
            }
            // Export range: drag on the ruler, R on a node, double click on the ruler, the node's file.
            {
                s.Press(Key.F); Run(s, surf, 1.2);
                float ax = s.ScreenX(n0.Pos + n0.Len * 0.2), bx = s.ScreenX(n0.Pos + n0.Len * 0.6), rgy = 42;
                s.Mouse(surf.Canvas, W, H, InKind.Move, ax, rgy);
                s.Mouse(surf.Canvas, W, H, InKind.Down, ax, rgy);
                s.Mouse(surf.Canvas, W, H, InKind.Move, (ax + bx) / 2, rgy);
                s.Mouse(surf.Canvas, W, H, InKind.Move, bx, rgy);
                Run(s, surf, 0.5);
                using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 90)) File.WriteAllBytes(Path.Combine(outDir, "range.png"), data.ToArray());
                s.Mouse(surf.Canvas, W, H, InKind.Up, bx, rgy);
                Line($"ruler drag: range {p.End - p.Start:0.00} s (want {n0.Len * 0.4:0.00}), from +{p.Start - n0.Pos:0.00} s (want {n0.Len * 0.2:0.00}), playhead at its start {Math.Abs(p.Cursor - p.Start) < 1e-6}");
                foreach (var n in p.Nodes) n.Selected = n == n0;
                s.Press(Key.R);
                Line($"R on a node: range edges off by {Math.Abs(p.Start - n0.Pos) + Math.Abs(p.End - n0.End):0.000000} s");
                float cx = s.ScreenX(n0.Pos + n0.Len * 0.4);
                s.Mouse(surf.Canvas, W, H, InKind.Move, cx, rgy);
                s.Mouse(surf.Canvas, W, H, InKind.Down, cx, rgy); s.Mouse(surf.Canvas, W, H, InKind.Up, cx, rgy);
                s.Mouse(surf.Canvas, W, H, InKind.Down, cx, rgy, 0, 2); s.Mouse(surf.Canvas, W, H, InKind.Up, cx, rgy, 0, 2);
                Line($"double click on the ruler: start {p.Start:0.00}, end follows the nodes {double.IsNaN(p.EndMark)}");
                var nh = (NoHost)s.Host;
                foreach (var n in p.Nodes) n.Selected = n == n0;
                s.Wheel(surf.Canvas, W, H, W / 2, 120, -4); Run(s, surf, 0.8);
                s.OpenControls(n0); Run(s, surf, 0.8);
                using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 90)) File.WriteAllBytes(Path.Combine(outDir, "panel.png"), data.ToArray());
                s.Press(Key.Escape);
                s.Press(Key.R, true);
                s.Press(Key.C, true, true);
                Line($"Ctrl+R shows {Path.GetFileName(nh.Revealed)} (node {n0.Clip.Name}), Ctrl+Shift+C copied the same path {nh.Text == n0.Clip.Path}");
                s.Press(Key.Escape);
            }
            Line($"3 x undo: zones {p.Zones.Count}");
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
        s.Press(Key.Z, true); s.Frame(surf.Canvas, W, H, null, surf);
        Line($"undo of the rename: comment '{p.Comments[0].Text}'");
        Line(Clicks(outDir));
        Line(ZoneClicks(outDir));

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
            Line($"play [{be ?? "default"} -> {s.Player.Backend}]: advanced {b - a:0.00} s in 1.50 s (playing {s.Player.Playing}, from {a - t0:0.00} s, range {p.Start - t0:0.00}..{p.End - t0:0.00})");
            s.TogglePlay();
        }
        s.Player.Prefer = null;
        p.EndMark = p.Start + 1; p.Touch(); p.Cursor = p.Start;
        s.TogglePlay(); Run(s, surf, 1.6);
        Line($"stops at the end marker: playing {s.Player.Playing}, playhead back at start {Math.Abs(p.Cursor - p.Start) < 1e-6}");
        s.Press(Key.L); p.Cursor = p.Start;
        s.TogglePlay();
        double lo = 1e9, hi = -1e9; var lw = Stopwatch.StartNew();
        while (lw.Elapsed.TotalSeconds < 2.6) { s.Frame(surf.Canvas, W, H, null, surf); lo = Math.Min(lo, p.Cursor - p.Start); hi = Math.Max(hi, p.Cursor - p.Start); Thread.Sleep(3); }
        Line($"loop of 1 s for 2.6 s: playhead stayed in [{lo:0.00}, {hi:0.00}], still playing {s.Player.Playing}");
        s.TogglePlay();
        s.Press(Key.L);

        // 4. Project files and the session.
        ProjectTest(s, files, outDir, surf, Line);
        // 5. Export zones.
        ExportZoneTest(files, outDir, surf, Line);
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
        var c = Clip.Create(path); c.WaitPcm();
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

    /// <summary>A sine through a speed ramp: SoundTouch must not click and the length must follow the zone.</summary>
    static string ZoneClicks(string outDir)
    {
        string path = Path.Combine(outDir, "sine.wav");
        var c = Clip.Create(path); c.WaitPcm();
        var pr = new Project { Rate = 48000 };
        pr.Nodes.Add(new Node { Clip = c, Pos = 0, Len = c.Seconds, Whole = true });
        var z = new SpeedZone { T0 = 0.5, T1 = 2.5 };
        z.Pts.Add(new ZPt(0, 0)); z.Pts.Add(new ZPt(0.5, 1)); z.Pts.Add(new ZPt(1, -1)); z.Smooth();
        pr.Zones.Add(z);
        var mix = new Mixer(48000) { Offline = true };
        mix.Load(pr); mix.SetRange(c.Seconds, -1, -1); mix.Seek(0);
        var zs = new ZoneStretch(mix, pr.FrozenZones());
        var buf = new float[4096]; long frames = 0; float worst = 0, prev = 0; bool have = false; int n;
        while ((n = zs.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i += 2) { if (have) worst = Math.Max(worst, Math.Abs(buf[i] - prev)); prev = buf[i]; have = true; }
            frames += n / 2;
        }
        double want = SpeedZone.PlayTime(pr.FrozenZones(), 0, c.Seconds);
        return $"sine through a zone 1x -> 2x -> 0.5x: {frames / 48000.0:0.000} s out (expect {want:0.000}), biggest step {worst:0.0000} (clean sine: 0.0288)";
    }

    /// <summary>Background visualiser cost on its own (CPU raster, 1920x1080), plus one frame of it as an image.</summary>
/// <summary>
    /// Thousands of files at once: drop a whole folder, frame it, keep drawing while the waveforms come in, then
    /// play somewhere in the middle. Reports frame times, memory and decode progress.
    /// </summary>
    public static int Stress(string report, string folder)
    {
        Cfg.ReadOnly = true;
        var sb = new StringBuilder();
        var proc = Process.GetCurrentProcess();
        string Mem() { proc.Refresh(); return $"private {proc.PrivateMemorySize64 >> 20} MB, working set {proc.WorkingSet64 >> 20} MB, managed {GC.GetTotalMemory(false) >> 20} MB"; }
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".flac", ".wav", ".ogg", ".opus", ".aac" };
        var files = Directory.GetFiles(folder).Where(f => exts.Contains(Path.GetExtension(f))).ToArray();
        sb.AppendLine($"{files.Length} files, {files.Sum(f => new FileInfo(f).Length) >> 20} MB · start: {Mem()}");
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, W, H, null, surf);
        var sw = Stopwatch.StartNew();
        s.DropFiles(files, 300, 300, false); // a row, as a plain drop lands
        sb.AppendLine($"drop: {sw.ElapsedMilliseconds} ms for {s.P.Nodes.Count} nodes · {Mem()}");
        {
            string pj = report + ".chop";
            var w = Stopwatch.StartNew(); s.SaveProjectTo(pj); double save = w.Elapsed.TotalMilliseconds;
            var s2 = new Stage { Host = new NoHost(), TestMode = true };
            w.Restart(); s2.OpenProject(pj); double open = w.Elapsed.TotalMilliseconds;
            sb.AppendLine($"project of {s.P.Nodes.Count} nodes: {new FileInfo(pj).Length / 1024} KB, save {save:0} ms, open {open:0} ms ({s2.P.Nodes.Count} nodes)");
        }
        s.Press(Key.F);
        var times = new List<double>();
        var total = Stopwatch.StartNew();
        double next = 2;
        while (total.Elapsed.TotalSeconds < 40)
        {
            var f = Stopwatch.StartNew();
            s.Frame(surf.Canvas, W, H, null, surf);
            times.Add(f.Elapsed.TotalMilliseconds);
            if (total.Elapsed.TotalSeconds >= next)
            {
                int peaks = s.P.Nodes.Count(n => n.Clip.HasPeaks && !n.Clip.Loading);
                sb.AppendLine($"{total.Elapsed.TotalSeconds:0}s: waveforms {peaks}/{s.P.Nodes.Count}, decoding {Jobs.Busy}+{Jobs.Queued} queued, frame median {Pct(times, 0.5):0.00} ms p95 {Pct(times, 0.95):0.00} · {Mem()}");
                times.Clear(); next += 4;
                if (s.Idle) break;
            }
            Thread.Sleep(1);
        }
        var done = s.P.Nodes.Select(n => n.Clip).Distinct().Where(c => c.HasPeaks && !c.Loading && c.DecodeMs > 0).ToList();
        foreach (var g in done.GroupBy(c => c.Decoder))
            sb.AppendLine($"decoder {g.Key}: {g.Count()} files, avg {g.Average(c => c.Seconds):0} s of audio in {g.Average(c => c.DecodeMs):0} ms ({g.Sum(c => c.Seconds) / (g.Sum(c => c.DecodeMs) / 1000):0}x realtime per worker), open {g.Average(c => c.OpenMs):0} ms");
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 90)) File.WriteAllBytes(report + ".png", data.ToArray());
        // Play from the middle of the row.
        double mid = s.P.ContentEnd / 2;
        s.P.Cursor = mid; s.TogglePlay();
        times.Clear();
        var pw = Stopwatch.StartNew(); double c0 = s.P.Cursor;
        while (pw.Elapsed.TotalSeconds < 6) { var f = Stopwatch.StartNew(); s.Frame(surf.Canvas, W, H, null, surf); times.Add(f.Elapsed.TotalMilliseconds); Thread.Sleep(2); }
        sb.AppendLine($"playing from {Th.Time(mid, 0)} of {Th.Time(s.P.ContentEnd, 0)} for 6 s: playhead advanced {s.P.Cursor - c0:0.00} s, frame median {Pct(times, 0.5):0.00} ms p95 {Pct(times, 0.95):0.00} · {Mem()}");
        s.TogglePlay();
        long cache = Directory.Exists(AudioCache.Dir) ? new DirectoryInfo(AudioCache.Dir).GetFiles().Sum(f => f.Length) : 0;
        sb.AppendLine($"cache on disk: {cache >> 20} MB in {AudioCache.Dir}");
        File.WriteAllText(report, sb.ToString());
        return 0;
    }

    /// <summary>Frame cost with hundreds of nodes on screen: a column drop at 2560x1440, at several zoom levels.</summary>
    public static int UiBench(string report, string folder)
    {
        Cfg.ReadOnly = true;
        const int BW = 2560, BH = 1440;
        var sb = new StringBuilder();
        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".m4a", ".flac", ".wav", ".ogg", ".opus", ".aac" };
        var files = Directory.GetFiles(folder).Where(f => exts.Contains(Path.GetExtension(f))).ToArray();
        using var surf = SKSurface.Create(new SKImageInfo(BW, BH));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, BW, BH, null, surf);
        s.DropFiles(files, 300, 300, true);
        sb.AppendLine($"{files.Length} files -> {s.P.Nodes.Count} nodes");
        s.Press(Key.F);
        for (int i = 0; i < 90; i++) s.Frame(surf.Canvas, BW, BH, null, surf);
        // Let the visible waveforms arrive so the frames measure drawing, not shimmer.
        var wait = Stopwatch.StartNew();
        while (!Jobs.Idle && wait.Elapsed.TotalSeconds < 60) { s.Frame(surf.Canvas, BW, BH, null, surf); Thread.Sleep(20); }
        foreach (var (label, zoomSteps) in new[] { ("fit all", 0), ("zoomed in x8", 6), ("zoomed in x40", 12), ("zoomed in x200", 18), ("zoomed in x1000", 24) })
        {
            if (zoomSteps > 0)
            {
                for (int i = 0; i < 6; i++) s.Wheel(surf.Canvas, BW, BH, BW / 2f, BH / 2f, 1);
                for (int i = 0; i < 60; i++) s.Frame(surf.Canvas, BW, BH, null, surf);
                wait.Restart();
                while (!Jobs.Idle && wait.Elapsed.TotalSeconds < 60) { s.Frame(surf.Canvas, BW, BH, null, surf); Thread.Sleep(20); }
            }
            Prof.Ms.Clear(); Prof.On = true;
            var times = new List<double>();
            for (int i = 0; i < 120; i++)
            {
                var f = Stopwatch.StartNew();
                s.Frame(surf.Canvas, BW, BH, null, surf);
                surf.Canvas.Flush();
                times.Add(f.Elapsed.TotalMilliseconds);
            }
            Prof.On = false;
            int vis = s.VisibleNodes;
            sb.AppendLine($"{label}: {vis} of {s.P.Nodes.Count} nodes on screen (zoom {s.ZoomLevel:0.####}), frame median {Pct(times, 0.5):0.00} ms p95 {Pct(times, 0.95):0.00} · " + string.Join(", ", Prof.Ms.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value / times.Count:0.00}")));
            using var img = surf.Snapshot(); using var data = img.Encode(SKEncodedImageFormat.Png, 80);
            File.WriteAllBytes(report + "." + zoomSteps + ".png", data.ToArray());
        }
        File.WriteAllText(report, sb.ToString());
        return 0;
    }

    /// <summary>Zooming into one tall node from the whole file down to single samples: frame cost at each step.</summary>
    public static int WaveBench(string report, string file)
    {
        Cfg.ReadOnly = true;
        const int BW = 2560, BH = 1440;
        var sb = new StringBuilder();
        using var surf = SKSurface.Create(new SKImageInfo(BW, BH));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, BW, BH, null, surf);
        s.DropFiles(new[] { file }, 300, 300, false);
        var n = s.P.Nodes[0];
        n.Clip.WaitPcm();
        n.Hgt = 160;
        s.Press(Key.F);
        for (int i = 0; i < 90; i++) s.Frame(surf.Canvas, BW, BH, null, surf);
        sb.AppendLine($"{Path.GetFileName(file)}: {n.Clip.Seconds:0.0} s, {n.Clip.Rate} Hz x{n.Clip.Channels}, decoder {n.Clip.Decoder}");
        Prof.On = true;
        for (int step = 0; step < 30; step++)
        {
            Prof.Ms.Clear();
            var times = new List<double>();
            // Zoom in a little every frame, like a held wheel: the waveform is rebuilt each frame at a new scale.
            for (int i = 0; i < 40; i++)
            {
                if (i % 4 == 0) s.Wheel(surf.Canvas, BW, BH, BW / 2f, s.ScreenY(n.Y + n.Hgt / 2), 0.2f);
                var f = Stopwatch.StartNew();
                s.Frame(surf.Canvas, BW, BH, null, surf);
                surf.Canvas.Flush();
                times.Add(f.Elapsed.TotalMilliseconds);
            }
            double fpp = n.Clip.Rate / (s.ZoomLevel * 10);
            sb.AppendLine($"{fpp,9:0.0} frames/px: frame median {Pct(times, 0.5):0.00} ms p95 {Pct(times, 0.95):0.00} · " + string.Join(", ", Prof.Ms.OrderByDescending(kv => kv.Value).Take(8).Select(kv => $"{kv.Key} {kv.Value / times.Count:0.00}")));
        }
        Prof.On = false;
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 80)) File.WriteAllBytes(report + ".png", data.ToArray());
        File.WriteAllText(report, sb.ToString());
        return 0;
    }

    static double Pct(List<double> v, double q) { if (v.Count == 0) return 0; var a = v.ToArray(); Array.Sort(a); return a[(int)(q * (a.Length - 1))]; }

    public static int FftBench(string png, string[] files)
    {
        Cfg.ReadOnly = true;
        using var surf = SKSurface.Create(new SKImageInfo(W, H));
        var s = new Stage { Host = new NoHost(), TestMode = true };
        s.Player.Prefer = "none";
        s.Frame(surf.Canvas, W, H, null, surf);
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
        s.Frame(surf.Canvas, W, H, null, surf);
        var p = s.P;
        // A row of two cuts, a column under the first one, a faster copy further right.
        s.DropFiles(new[] { files[0] }, 260, 200, false);
        WaitLoaded(s, surf);
        double t0 = p.Nodes[0].Pos;
        s.Press(Key.Escape); p.Cursor = t0 + 22; s.Press(Key.S); s.Frame(surf.Canvas, W, H, null, surf);
        p.Nodes[1].Pos += 3; p.Nodes[1].FadeIn = 2.5; p.Nodes[0].FadeOut = 1.5;
        s.DropFiles(new[] { files[^1] }, 260, 360, false);
        WaitLoaded(s, surf);
        var c = p.Nodes[^1];
        c.Pos = t0 + 8; c.Y = p.Nodes[0].Y + 144; c.GainDb = -6;
        if (files.Length > 2) { s.DropFiles(new[] { files[1] }, 260, 500, false); WaitLoaded(s, surf); p.Nodes[^1].Pos = t0 + 30; p.Nodes[^1].Y = p.Nodes[0].Y + 288; p.Nodes[^1].Mute = true; }
        p.Nodes[0].Label = "intro";
        p.Marks.Add(new Mark { T = t0 + 12, Text = "drop", Hue = 0 });
        p.Marks.Add(new Mark { T = t0 + 34, Text = "bridge", Hue = 1 });
        p.Marks.Add(new Mark { T = t0 + 44, Hue = 4 });
        p.Nodes[0].Hgt = 150;
        p.Comments.Add(new Comment { T0 = t0 - 1, T1 = t0 + 27, Y0 = p.Nodes[0].Y - 40, Y1 = p.Nodes[0].Bottom + 14, Text = "verse A", Hue = 2 });
        // A speed zone under everything: slows down, then rushes.
        var zn = new SpeedZone { T0 = t0 + 14, T1 = t0 + 40, Y = p.Nodes.Max(n => n.Bottom) + 36 };
        zn.Pts.Add(new ZPt(0, 0)); zn.Pts.Add(new ZPt(0.3, -0.7)); zn.Pts.Add(new ZPt(0.75, 0.9)); zn.Pts.Add(new ZPt(1, 0)); zn.Smooth();
        p.Zones.Add(zn);
        // A picture on the canvas, drawn with Skia so the test needs no asset.
        string pic = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(png)), "shot_media.png");
        using (var ps = SKSurface.Create(new SKImageInfo(640, 400)))
        {
            using var g = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(640, 400), new[] { new SKColor(255, 92, 147), new SKColor(92, 120, 255), new SKColor(40, 220, 180) }, SKShaderTileMode.Clamp);
            using var pp = new SKPaint { Shader = g };
            ps.Canvas.DrawRect(0, 0, 640, 400, pp);
            using var tp = new SKPaint { Color = SKColors.White, TextSize = 64, IsAntialias = true };
            ps.Canvas.DrawText("reference", 150, 220, tp);
            using var im = ps.Snapshot(); using var d = im.Encode(SKEncodedImageFormat.Png, 100); File.WriteAllBytes(pic, d.ToArray());
        }
        s.AddMediaAt(pic, t0 + 44, p.Nodes[0].Y);
        for (int i = 0; i < 400 && !s.Idle; i++) { s.Frame(surf.Canvas, W, H, null, surf); Thread.Sleep(5); }
        s.Press(Key.Escape);
        p.Start = t0 + 4; p.EndMark = t0 + 52; p.Cursor = t0 + 17; p.Touch();
        s.Press(Key.F);
        foreach (var n in p.Nodes) n.Selected = n == c;
        Run(s, surf, 1.2);
        s.TogglePlay(); Run(s, surf, 0.5);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png, data.ToArray());
        s.TogglePlay();
        c.Auto[Fx.Gain] = new List<ZPt> { new(0, 0), new(0.35, -0.5), new(0.7, 0.4), new(1, 0) }; Bez.Smooth(c.Auto[Fx.Gain]);
        c.Auto[Fx.LowPass] = new List<ZPt> { new(0, 1), new(0.6, 0.45), new(1, 0.9) }; Bez.Smooth(c.Auto[Fx.LowPass]);
        p.Touch(); s.Player.Reload(p);
        s.OpenControls(c); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".controls.png", data.ToArray());
        s.OpenControls(zn); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".zone.png", data.ToArray());
        s.OpenControls(null); s.OpenVolume(true); Run(s, surf, 0.8);
        using (var img = surf.Snapshot()) using (var data = img.Encode(SKEncodedImageFormat.Png, 100)) File.WriteAllBytes(png + ".volume.png", data.ToArray());
        s.OpenVolume(false); Run(s, surf, 0.4);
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
