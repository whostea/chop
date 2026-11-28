namespace Chop;

static class Db
{
    /// <summary>dB to linear gain; -60 dB and below is treated as silence.</summary>
    public static float Gain(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);
}

/// <summary>
/// A piece of a source clip placed on the timeline (REAPER's "media item").
/// Pos/Len are timeline seconds; SrcStart is the first source frame; Rate is the play rate, so the
/// item covers Len * Rate seconds of source material.
/// </summary>
sealed class Item
{
    public Clip Clip;
    public double Pos, Len, SrcStart;
    public double Rate = 1; public bool KeepPitch; public int Semis;
    public double GainDb;
    public double FadeIn = 0.005, FadeOut = 0.005;
    public bool Selected;

    public double End => Pos + Len;
    public double MaxLen => (Clip.Frames - SrcStart) / Clip.Rate / Rate;
    public Item Clone() => (Item)MemberwiseClone();

    /// <summary>Changing the rate keeps the same source span, so the item gets shorter or longer.</summary>
    public void SetRate(double r)
    {
        r = Math.Clamp(r, 0.25, 4);
        Len = Len * Rate / r; Rate = r;
        FadeIn = Math.Min(FadeIn, Len / 2); FadeOut = Math.Min(FadeOut, Len / 2);
    }
}

sealed class Track
{
    public string Name;
    public double VolDb;
    public bool Mute, Solo;
    public List<Item> Items = new();

    public Track Clone()
    {
        var t = (Track)MemberwiseClone();
        t.Items = Items.Select(i => i.Clone()).ToList();
        return t;
    }
}

/// <summary>Tracks, time selection, edit cursor and snapshot-based undo.</summary>
sealed class Project
{
    public List<Track> Tracks = new() { new Track { Name = "Track 1" } };
    public int Rate = 48000;       // project sample rate; taken from the first clip added
    public double MasterDb;
    public double TimeA, TimeB, Cursor;
    public int Revision;           // bumped on every change; used as a render cache key

    public bool HasTimeSel => TimeB > TimeA;
    public IEnumerable<Item> Items => Tracks.SelectMany(t => t.Items);
    public double End => Items.Select(i => i.End).DefaultIfEmpty(0).Max();
    public void Touch() => Revision++;

    readonly Stack<List<Track>> undo = new(), redo = new();
    string lastTag; long lastPush;

    List<Track> Snapshot() => Tracks.Select(t => t.Clone()).ToList();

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

    bool Swap(Stack<List<Track>> from, Stack<List<Track>> to)
    {
        if (from.Count == 0) return false;
        to.Push(Snapshot());
        Tracks = from.Pop();
        lastTag = null; Revision++;
        return true;
    }
}
