namespace Chop;

static class Db
{
    /// <summary>dB to linear gain; -60 dB and below is treated as silence.</summary>
    public static float Gain(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);
}

/// <summary>
/// A piece of an audio file placed on the canvas. X is time: Pos/Len are seconds on the timeline.
/// Y is free: it only arranges the node visually, everything that overlaps in time plays together.
/// SrcStart is seconds into the source; Rate is the play rate, so the node covers Len * Rate seconds of source.
/// </summary>
sealed class Node
{
    public const float H = 96;     // node height in world units

    public Clip Clip;
    public double Pos, Len, SrcStart;
    public float Y;
    public double Rate = 1; public bool KeepPitch; public int Semis;
    public double GainDb;
    public double FadeIn = 0.005, FadeOut = 0.005;
    public bool Mute, Selected;

    // View state: springs that make the card ease to its place, pop in, lift while dragged.
    public Spring Vx = new(0, 420, 0.82f), Vy = new(0, 420, 0.82f), Pop = new(0.6f, 380, 0.6f), Lift = new(0, 500, 0.9f), Sel = new(0, 600, 1f), Hot = new(0, 600, 1f), Live = new(0, 300, 1f);
    public bool Placed; public double LastPos; public float LastY;

    public double End => Pos + Len;
    public double MaxLen => Math.Max(0.001, (Clip.Seconds - SrcStart) / Rate);
    /// <summary>The node spans its whole source, so it should follow the exact length once decoding finishes.</summary>
    public bool Whole;

    public Node Clone()
    {
        var n = (Node)MemberwiseClone();
        n.Vx = new(Vx.X, 420, 0.82f); n.Vy = new(Vy.X, 420, 0.82f); n.Pop = new(1, 380, 0.6f); n.Lift = new(0, 500, 0.9f);
        n.Sel = new(Sel.X, 600, 1f); n.Hot = new(0, 600, 1f); n.Live = new(0, 300, 1f);
        return n;
    }

    /// <summary>Changing the rate keeps the same source span, so the node gets shorter or longer.</summary>
    public void SetRate(double r)
    {
        r = Math.Clamp(r, 0.25, 4);
        Len = Len * Rate / r; Rate = r;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
    }
}

/// <summary>Nodes, the start/end markers the playhead runs between, and snapshot-based undo.</summary>
sealed class Project
{
    public List<Node> Nodes = new();
    public int Rate = 48000;          // project sample rate; follows the first clip
    public double MasterDb;
    public double Start;              // where playback and export begin
    public double EndMark = double.NaN; // where they stop; NaN = end of the last node
    public double Cursor;             // playhead
    public int Revision;              // bumped on every change; used as a render cache key

    public double ContentEnd => Nodes.Count == 0 ? 0 : Nodes.Max(n => n.End);
    public double End => double.IsNaN(EndMark) ? Math.Max(ContentEnd, Start) : Math.Max(EndMark, Start);
    public void Touch() => Revision++;

    sealed record State(List<Node> Nodes, double Start, double End);
    readonly Stack<State> undo = new(), redo = new();
    string lastTag; long lastPush;

    State Snapshot() => new(Nodes.Select(n => n.Clone()).ToList(), Start, EndMark);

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
        // Keep the visual position of surviving cards so they glide to the restored place.
        foreach (var n in s.Nodes) { n.Placed = true; }
        Nodes = s.Nodes; Start = s.Start; EndMark = s.End;
        lastTag = null; Revision++;
        return true;
    }
}
