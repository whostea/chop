namespace Chop;

static class Db
{
    /// <summary>dB to linear gain; -60 dB and below is treated as silence.</summary>
    public static float Gain(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);
}

/// <summary>A point of a node's speed curve: U seconds from the node's start on the timeline, F speed factor.</summary>
struct CurvePt { public double U, F; public CurvePt(double u, double f) { U = u; F = f; } }

/// <summary>
/// A piece of an audio file placed on the canvas. X is time: Pos/Len are seconds on the timeline.
/// Y is free: it only arranges the node visually, everything that overlaps in time plays together.
/// SrcStart is seconds into the source. Speed is Rate times an optional curve along the node, so a
/// track can be ramped from one tempo to another; the node then covers the integral of that speed.
/// </summary>
sealed class Node
{
    public const float H = 96;     // node height in world units

    public Clip Clip;
    public string Label;           // custom name; null = the file name
    public double Pos, Len, SrcStart;
    public float Y;
    public double Rate = 1; public bool KeepPitch; public int Semis;
    public List<CurvePt> Curve = new();   // sorted by U; empty = constant speed
    public double GainDb;
    public double FadeIn = 0.005, FadeOut = 0.005;
    public bool Mute, Selected;
    /// <summary>The node spans its whole source, so it follows the exact length once decoding finishes.</summary>
    public bool Whole;

    // View state: springs that make the card ease to its place, pop in, lift while dragged.
    public Spring Vx = new(0, 420, 0.82f), Vy = new(0, 420, 0.82f), Pop = new(0.6f, 380, 0.6f), Lift = new(0, 500, 0.9f), Sel = new(0, 600, 1f), Hot = new(0, 600, 1f), Live = new(0, 300, 1f);
    public bool Placed; public double LastPos; public float LastY;

    public string Name => Label ?? Clip.Name;
    public double End => Pos + Len;
    public bool HasCurve => Curve.Count > 0;
    public double MaxLen => Math.Max(0.001, TimeAtSrc(Clip.Seconds));

    /// <summary>Curve factor at u seconds into the node: flat outside the points, linear between them.</summary>
    public double Factor(double u)
    {
        int n = Curve.Count;
        if (n == 0) return 1;
        if (u <= Curve[0].U) return Curve[0].F;
        for (int i = 1; i < n; i++)
            if (u <= Curve[i].U)
            {
                var a = Curve[i - 1]; var b = Curve[i];
                return b.U > a.U ? a.F + (b.F - a.F) * (u - a.U) / (b.U - a.U) : b.F;
            }
        return Curve[n - 1].F;
    }

    public double RateAt(double u) => Rate * Factor(u);

    /// <summary>Source second playing at u seconds into the node: SrcStart plus the integral of the speed.</summary>
    public double SrcAt(double u)
    {
        if (Curve.Count == 0) return SrcStart + u * Rate;
        if (u <= 0) return SrcStart + u * Rate * Curve[0].F;
        double s = SrcStart, pu = 0, pf = Curve[0].F;
        foreach (var p in Curve)
        {
            double pU = Math.Max(0, p.U);
            if (pU >= u)
            {
                double fu = pU > pu ? pf + (p.F - pf) * (u - pu) / (pU - pu) : p.F;
                return s + Rate * (pf + fu) / 2 * (u - pu);
            }
            s += Rate * (pf + p.F) / 2 * (pU - pu);
            pu = pU; pf = p.F;
        }
        return s + Rate * pf * (u - pu);
    }

    /// <summary>Inverse of SrcAt: how far into the node a source second is reached.</summary>
    public double TimeAtSrc(double src)
    {
        if (Curve.Count == 0) return (src - SrcStart) / Rate;
        double lo = 0, hi = Math.Max(1, (src - SrcStart) / (Rate * 0.25) + 1);
        for (int i = 0; i < 60; i++) { double mid = (lo + hi) / 2; if (SrcAt(mid) < src) lo = mid; else hi = mid; }
        return hi;
    }

    /// <summary>The node's start moved d timeline seconds into itself (trim left, split tail): re-anchor the curve.</summary>
    public void ShiftCurve(double d)
    {
        if (Curve.Count == 0) return;
        double f0 = Factor(Math.Max(0, d));
        var pts = Curve.Where(p => p.U - d > 1e-9).Select(p => new CurvePt(p.U - d, p.F)).ToList();
        if (d > 0) pts.Insert(0, new CurvePt(0, f0));
        Curve = pts;
    }

    /// <summary>The node now ends len seconds in (trim right, split head): drop the points past it, keeping the shape.</summary>
    public void CutCurve(double len)
    {
        if (Curve.Count == 0) return;
        double f = Factor(len);
        var pts = Curve.Where(p => p.U < len - 1e-9).ToList();
        pts.Add(new CurvePt(len, f));
        Curve = pts;
    }

    /// <summary>Lowest and highest speed along the node.</summary>
    public (double lo, double hi) RateRange()
    {
        if (Curve.Count == 0) return (Rate, Rate);
        return (Rate * Curve.Min(p => p.F), Rate * Curve.Max(p => p.F));
    }

    public Node Clone()
    {
        var n = (Node)MemberwiseClone();
        n.Curve = new List<CurvePt>(Curve);
        n.Vx = new(Vx.X, 420, 0.82f); n.Vy = new(Vy.X, 420, 0.82f); n.Pop = new(1, 380, 0.6f); n.Lift = new(0, 500, 0.9f);
        n.Sel = new(Sel.X, 600, 1f); n.Hot = new(0, 600, 1f); n.Live = new(0, 300, 1f);
        return n;
    }

    /// <summary>Cheap frozen copy for the audio engine: structure only, no view state.</summary>
    public Node Freeze()
    {
        var n = (Node)MemberwiseClone();
        n.Curve = new List<CurvePt>(Curve);
        return n;
    }

    /// <summary>Changing the base rate keeps the same source span, so the node (and its curve) scales in time.</summary>
    public void SetRate(double r)
    {
        r = Math.Clamp(r, 0.25, 4);
        double k = Rate / r;
        Len *= k;
        for (int i = 0; i < Curve.Count; i++) Curve[i] = new CurvePt(Curve[i].U * k, Curve[i].F);
        Rate = r;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
    }

    /// <summary>After the speed changed: whole nodes follow the new length, cut ones never run past the source.</summary>
    public void FitLen()
    {
        double max = MaxLen;
        if (Whole || Len > max) Len = max;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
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

/// <summary>Nodes, notes, comments, the start/end markers the playhead runs between, and snapshot-based undo.</summary>
sealed class Project
{
    public List<Node> Nodes = new();
    public List<Mark> Marks = new();
    public List<Comment> Comments = new();
    public int Rate = 48000;          // project sample rate; follows the first clip
    public double MasterDb;
    public double Start;              // where playback and export begin
    public double EndMark = double.NaN; // where they stop; NaN = end of the last node
    public double Cursor;             // playhead
    public int Revision;              // bumped on every change; used as a render cache key

    public double ContentEnd => Nodes.Count == 0 ? 0 : Nodes.Max(n => n.End);
    public double End => double.IsNaN(EndMark) ? Math.Max(ContentEnd, Start) : Math.Max(EndMark, Start);
    public void Touch() => Revision++;

    sealed record State(List<Node> Nodes, List<Mark> Marks, List<Comment> Comments, double Start, double End);
    readonly Stack<State> undo = new(), redo = new();
    string lastTag; long lastPush;

    State Snapshot() => new(Nodes.Select(n => n.Clone()).ToList(), Marks.Select(m => m.Clone()).ToList(), Comments.Select(c => c.Clone()).ToList(), Start, EndMark);

    /// <summary>Save state before a change. Pushes with the same tag within 0.7 s merge (slider drags).</summary>
    public void Push(string tag = null)
    {
        long now = Environment.TickCount64;
        if (tag != null && tag == lastTag && now - lastPush < 700) { lastPush = now; return; }
        lastTag = tag; lastPush = now;
        undo.Push(Snapshot()); redo.Clear();
    }

    public bool Undo() => Swap(undo, redo);
    public bool Redo() => Swap(redo, undo);

    bool Swap(Stack<State> from, Stack<State> to)
    {
        if (from.Count == 0) return false;
        to.Push(Snapshot());
        var s = from.Pop();
        foreach (var n in s.Nodes) { n.Placed = false; n.Pop.Snap(0.95f); n.Pop.T = 1; }
        Nodes = s.Nodes; Marks = s.Marks; Comments = s.Comments; Start = s.Start; EndMark = s.End;
        lastTag = null; Revision++;
        return true;
    }
}
