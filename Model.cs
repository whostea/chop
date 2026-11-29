namespace Chop;

static class Db
{
    /// <summary>dB to linear gain; -60 dB and below is treated as silence.</summary>
    public static float Gain(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);
}

/// <summary>
/// A piece of an audio file placed on the canvas. X is time: Pos/Len are seconds on the timeline.
/// Y is free: it only arranges the node visually, everything that overlaps in time plays together.
/// SrcStart is seconds into the source; Rate is the node's own speed (nightcore or time-stretch).
/// Hgt is the node's height in world units: pull the bottom edge to see more of the waveform.
/// </summary>
sealed class Node
{
    public const float H = 96, MinH = 40, MaxH = 900;   // default / limits of the height in world units

    public Clip Clip;
    public string Label;           // custom name; null = the file name
    public double Pos, Len, SrcStart;
    public float Y, Hgt = H;
    public double Rate = 1; public bool KeepPitch; public int Semis;
    public double GainDb;
    public double FadeIn = 0.005, FadeOut = 0.005;
    public bool Mute, Selected;
    /// <summary>The node spans its whole source, so it follows the exact length once decoding finishes.</summary>
    public bool Whole;

    // View state: springs that make the card ease to its place, pop in, lift while dragged.
    public Spring Vx = new(0, 420, 0.82f), Vy = new(0, 420, 0.82f), Pop = new(0.6f, 380, 0.6f), Lift = new(0, 500, 0.9f), Sel = new(0, 600, 1f), Hot = new(0, 600, 1f), Live = new(0, 300, 1f);
    public bool Placed; public double LastPos; public float LastY;

    /// <summary>Automation over the node's length, one Bezier curve per effect (null or empty = off). U is 0..1 across the node.</summary>
    public List<ZPt>[] Auto = new List<ZPt>[Fx.Count];
    public bool HasAuto { get { foreach (var a in Auto) if (a is { Count: > 0 }) return true; return false; } }
    public double AutoAt(int fx, double u) => Auto[fx] is { Count: > 0 } a ? Bez.ValueAt(a, u) : Fx.Def[fx];

    public string Name => Label ?? Clip.Name;
    public double End => Pos + Len;
    public float Bottom => Y + Hgt;
    public double MaxLen => Math.Max(0.001, (Clip.Seconds - SrcStart) / Rate);

    /// <summary>Source second playing at u seconds into the node.</summary>
    public double SrcAt(double u) => SrcStart + u * Rate;

    public Node Clone()
    {
        var n = (Node)MemberwiseClone();
        n.Vx = new(Vx.X, 420, 0.82f); n.Vy = new(Vy.X, 420, 0.82f); n.Pop = new(1, 380, 0.6f); n.Lift = new(0, 500, 0.9f);
        n.Sel = new(Sel.X, 600, 1f); n.Hot = new(0, 600, 1f); n.Live = new(0, 300, 1f);
        n.Auto = CopyAuto();
        return n;
    }

    List<ZPt>[] CopyAuto()
    {
        var a = new List<ZPt>[Fx.Count];
        for (int i = 0; i < a.Length; i++) a[i] = Auto[i] is { Count: > 0 } l ? new List<ZPt>(l) : null;
        return a;
    }

    /// <summary>Fresh view springs for a node coming back from an undo snapshot.</summary>
    public void Revive()
    {
        Vx = new(0, 420, 0.82f); Vy = new(0, 420, 0.82f); Pop = new(1, 380, 0.6f); Lift = new(0, 500, 0.9f);
        Sel = new(Selected ? 1 : 0, 600, 1f); Hot = new(0, 600, 1f); Live = new(0, 300, 1f);
    }

    /// <summary>Frozen copy for the audio engine: structure and automation (copied, so edits never race the audio thread).</summary>
    public Node Freeze() { var n = (Node)MemberwiseClone(); n.Auto = CopyAuto(); return n; }

    /// <summary>Changing the speed keeps the same source span, so the node gets shorter or longer.</summary>
    public void SetRate(double r)
    {
        r = Math.Clamp(r, 0.25, 4);
        Len *= Rate / r;
        Rate = r;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
    }

    /// <summary>Whole nodes follow the exact length; cut ones never run past the source.</summary>
    public void FitLen()
    {
        double max = MaxLen;
        if (Whole || Len > max) Len = max;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
    }
}

/// <summary>
/// A point of a speed zone's curve. U is 0..1 across the zone, V the speed as log2 (0 = 1x, 1 = 2x, -1 = 0.5x).
/// Handles are offsets in the same units; Auto points get smooth handles computed from their neighbours.
/// </summary>
struct ZPt
{
    public double U, V, InU, InV, OutU, OutV; public bool Auto;
    public ZPt(double u, double v) { U = u; V = v; InU = InV = OutU = OutV = 0; Auto = true; }
}

/// <summary>
/// The effects a node can automate. Values are stored in curve units (V of the points); these map them to sound.
/// Gain: -1..1 (0 = 0 dB, 1 = +12 dB, below 0 down to -48 dB, -1 = silence). Pan: -1 left .. 1 right.
/// Low-pass / high-pass: 0..1 on a log scale, 20 Hz .. 20 kHz (low-pass at 1 and high-pass at 0 are off).
/// </summary>
static class Fx
{
    public const int Gain = 0, Pan = 1, LowPass = 2, HighPass = 3, Count = 4;
    public static readonly string[] Names = { "gain", "pan", "low-pass", "high-pass" };
    public static readonly double[] Min = { -1, -1, 0, 0 }, Max = { 1, 1, 1, 1 }, Def = { 0, 0, 1, 0 };

    public static double Db(double v) => v >= 0 ? 12 * v : 48 * v;
    public static float GainOf(double v) => v <= -0.999 ? 0f : (float)Math.Pow(10, Db(v) / 20);
    public static double Hz(double v) => 20 * Math.Pow(1000, Math.Clamp(v, 0, 1));

    public static string Format(int fx, double v) => fx switch
    {
        Gain => v <= -0.999 ? "-inf" : Db(v).ToString("+0.0;-0.0;0.0") + " dB",
        Pan => Math.Abs(v) < 0.01 ? "C" : (v < 0 ? "L " : "R ") + Math.Abs(v * 100).ToString("0"),
        _ => (fx == LowPass && v >= 0.999) || (fx == HighPass && v <= 0.001) ? "off" : HzText(Hz(v)),
    };

    public static string HzText(double hz) => hz >= 1000 ? (hz / 1000).ToString(hz >= 10000 ? "0" : "0.0") + " kHz" : hz.ToString("0") + " Hz";
}

/// <summary>Piecewise cubic Bezier through points ordered by U, evaluated as a function of U.</summary>
static class Bez
{
    /// <summary>Recompute the handles of Auto points (Catmull-Rom tangents, clamped so the curve never folds back).</summary>
    public static void Smooth(List<ZPt> pts)
    {
        int n = pts.Count;
        for (int i = 0; i < n; i++)
        {
            var p = pts[i];
            double du0 = i > 0 ? p.U - pts[i - 1].U : 0, du1 = i < n - 1 ? pts[i + 1].U - p.U : 0;
            if (p.Auto)
            {
                double slope = 0;
                if (i > 0 && i < n - 1) slope = (pts[i + 1].V - pts[i - 1].V) / Math.Max(1e-9, pts[i + 1].U - pts[i - 1].U);
                p.InU = -du0 / 3; p.InV = p.InU * slope;
                p.OutU = du1 / 3; p.OutV = p.OutU * slope;
            }
            // Handles stay inside their segment so x(s) is monotonic and the curve is a function of U.
            p.InU = Math.Clamp(p.InU, -du0, 0); p.OutU = Math.Clamp(p.OutU, 0, du1);
            pts[i] = p;
        }
    }

    /// <summary>Value at u in 0..1: flat before the first and after the last point.</summary>
    public static double ValueAt(List<ZPt> pts, double u)
    {
        int n = pts.Count;
        if (n == 0) return 0;
        if (u <= pts[0].U) return pts[0].V;
        if (u >= pts[n - 1].U) return pts[n - 1].V;
        int i = 0;
        while (i < n - 2 && u > pts[i + 1].U) i++;
        var a = pts[i]; var b = pts[i + 1];
        double x0 = a.U, x1 = a.U + a.OutU, x2 = b.U + b.InU, x3 = b.U;
        double y0 = a.V, y1 = a.V + a.OutV, y2 = b.V + b.InV, y3 = b.V;
        // Solve x(s) = u by bisection, then evaluate y(s).
        double lo = 0, hi = 1, s = 0.5;
        for (int k = 0; k < 30; k++)
        {
            s = (lo + hi) / 2;
            if (Cubic(x0, x1, x2, x3, s) < u) lo = s; else hi = s;
        }
        return Cubic(y0, y1, y2, y3, s);
    }

    static double Cubic(double a, double b, double c, double d, double s)
    {
        double t = 1 - s;
        return t * t * t * a + 3 * t * t * s * b + 3 * t * s * s * c + s * s * s * d;
    }
}

/// <summary>
/// A play modifier: between T0 and T1 the whole project plays faster or slower along a Bezier curve,
/// with the pitch kept. It is a node of its own on the canvas; the tracks under it do not stretch, the
/// playhead simply runs through that stretch of the timeline at the curve's speed.
/// </summary>
sealed class SpeedZone
{
    public const double MinV = -1, MaxV = 1;   // 0.5x .. 2x
    public double T0, T1; public float Y, Hgt = 150;
    public List<ZPt> Pts = new();
    /// <summary>
    /// An export zone instead of a speed zone: a frame on the canvas. What it covers in time and height (the nodes
    /// it overlaps) renders to its own file, dragged out from the tab above it. It changes nothing in playback.
    /// </summary>
    public bool Export; public string Name = ""; public int Hue;
    public bool Selected;
    public Spring Pop = new(0.6f, 380, 0.6f), Sel = new(0, 600, 1f), Hot = new(0, 600, 1f);

    public double Len => T1 - T0;
    public float Bottom => Y + Hgt;

    public SpeedZone Clone()
    {
        var z = (SpeedZone)MemberwiseClone();
        z.Pts = new List<ZPt>(Pts);
        z.Pop = new(1, 380, 0.6f); z.Sel = new(Sel.X, 600, 1f); z.Hot = new(0, 600, 1f);
        return z;
    }

    public void Smooth() => Bez.Smooth(Pts);
    public double ValueAt(double u) => Bez.ValueAt(Pts, u);

    public double FactorAt(double t) => Len <= 0 || t < T0 || t >= T1 ? 1 : Math.Pow(2, Math.Clamp(ValueAt((t - T0) / Len), MinV, MaxV));

    public (double lo, double hi) Range()
    {
        if (Pts.Count == 0) return (1, 1);
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = 0; i <= 64; i++) { double f = Math.Pow(2, ValueAt(i / 64.0)); lo = Math.Min(lo, f); hi = Math.Max(hi, f); }
        return (lo, hi);
    }

    /// <summary>Product of the speed of every zone at timeline second t.</summary>
    public static double Rate(SpeedZone[] zones, double t)
    {
        double r = 1;
        foreach (var z in zones) r *= z.FactorAt(t);
        return r;
    }

    /// <summary>How long timeline a..b takes to play through the zones (integral of 1 / speed).</summary>
    public static double PlayTime(SpeedZone[] zones, double a, double b)
    {
        if (zones.Length == 0 || b <= a) return Math.Max(0, b - a);
        int n = (int)Math.Clamp((b - a) * 200, 64, 200000);
        double h = (b - a) / n, sum = 0;
        for (int i = 0; i < n; i++) sum += h / Rate(zones, a + (i + 0.5) * h);
        return sum;
    }
}

/// <summary>An image, GIF or silent looping video placed on the canvas (decor and references; not part of the mix).</summary>
sealed class MediaItem
{
    public MediaAsset Asset;
    public double T; public float Y;
    public double Wt; public float Hw = 220;   // width in timeline seconds, height in world units
    public bool Selected, Sized;               // Sized: the aspect ratio has been applied once the asset knew its size
    public Spring Pop = new(0.6f, 380, 0.6f), Sel = new(0, 600, 1f), Hot = new(0, 600, 1f);

    public MediaItem Clone()
    {
        var m = (MediaItem)MemberwiseClone();
        m.Pop = new(1, 380, 0.6f); m.Sel = new(Sel.X, 600, 1f); m.Hot = new(0, 600, 1f);
        return m;
    }
}

/// <summary>A note pinned to a moment on the timeline.</summary>
sealed class Mark
{
    public double T; public string Text = ""; public int Hue;
    public Spring Pop = new(0.4f, 420, 0.6f);
    public Mark Clone() => new() { T = T, Text = Text, Hue = Hue, Pop = new(1, 420, 0.6f) };
}

/// <summary>A titled frame around a group of nodes, like a comment box in a node graph.</summary>
sealed class Comment
{
    public double T0, T1; public float Y0, Y1; public string Text = "Comment"; public int Hue;
    public Spring Pop = new(0.85f, 420, 0.7f);
    public Comment Clone() => new() { T0 = T0, T1 = T1, Y0 = Y0, Y1 = Y1, Text = Text, Hue = Hue, Pop = new(1, 420, 0.7f) };
}

/// <summary>Nodes, zones, media, notes, comments, the start/end markers, and snapshot-based undo.</summary>
sealed class Project
{
    public List<Node> Nodes = new();
    public List<SpeedZone> Zones = new();
    public List<MediaItem> Media = new();
    public List<Mark> Marks = new();
    public List<Comment> Comments = new();
    public int Rate = 48000;          // project sample rate; follows the first clip
    public double MasterDb;
    public double Start;              // where playback and export begin
    public double EndMark = double.NaN; // where they stop; NaN = end of the last node
    public double Cursor;             // playhead
    public int Revision;              // bumped on every change; used as a render cache key
    public int Edits;                 // bumped by every undo step, undo and redo: the "unsaved changes" counter

    double endCache; int endRev = -1, endCount = -1;
    public double ContentEnd
    {
        get
        {
            // Asked many times per frame; recomputed when the project changed.
            if (endRev != Revision || endCount != Nodes.Count)
            {
                double e = 0; foreach (var n in Nodes) if (n.End > e) e = n.End;
                endCache = e; endRev = Revision; endCount = Nodes.Count;
            }
            return endCache;
        }
    }
    public double End => double.IsNaN(EndMark) ? Math.Max(ContentEnd, Start) : Math.Max(EndMark, Start);
    public void Touch() => Revision++;
    public SpeedZone[] FrozenZones() => Zones.Where(z => !z.Export && z.Pts.Count > 0 && z.Len > 0).Select(z => z.Clone()).ToArray();

    sealed record State(List<Node> Nodes, List<SpeedZone> Zones, List<MediaItem> Media, List<Mark> Marks, List<Comment> Comments, double Start, double End);
    readonly Stack<State> undo = new(), redo = new();
    string lastTag; long lastPush;

    // Snapshots share nothing mutable but skip the view springs; restored nodes get fresh ones.
    State Snapshot() => new(Nodes.Select(n => n.Freeze()).ToList(), Zones.Select(z => z.Clone()).ToList(), Media.Select(m => m.Clone()).ToList(),
        Marks.Select(m => m.Clone()).ToList(), Comments.Select(c => c.Clone()).ToList(), Start, EndMark);

    /// <summary>Save state before a change. Pushes with the same tag within 0.7 s merge (slider drags).</summary>
    public void Push(string tag = null)
    {
        long now = Environment.TickCount64;
        Edits++;
        if (tag != null && tag == lastTag && now - lastPush < 700) { lastPush = now; return; }
        lastTag = tag; lastPush = now;
        undo.Push(Snapshot()); redo.Clear();
    }

    public void ClearHistory() { undo.Clear(); redo.Clear(); lastTag = null; }
    public bool Undo() => Swap(undo, redo);
    public bool Redo() => Swap(redo, undo);

    bool Swap(Stack<State> from, Stack<State> to)
    {
        if (from.Count == 0) return false;
        to.Push(Snapshot());
        var s = from.Pop();
        foreach (var n in s.Nodes) { n.Revive(); n.Placed = false; n.Pop.Snap(0.95f); n.Pop.T = 1; }
        Nodes = s.Nodes; Zones = s.Zones; Media = s.Media; Marks = s.Marks; Comments = s.Comments; Start = s.Start; EndMark = s.End;
        lastTag = null; Revision++; Edits++;
        return true;
    }
}
