using System.Text.Json;
using System.Text.Json.Serialization;

namespace Chop;

/// <summary>
/// The .chop project file: plain JSON with everything on the canvas and where the view was.
/// Audio is referenced, never copied: each file is stored with its absolute path and its path relative
/// to the project file, so a folder moved together with its project still opens.
/// The same format is the session file (%LOCALAPPDATA%\Chop\session.chop) the app autosaves and restores.
/// </summary>
static class ProjectFile
{
    public const string Ext = ".chop";
    public const int Version = 1;

    public sealed class Doc
    {
        public int Format = Version;
        public string App;
        public int Rate = 48000;
        public double MasterDb, Start, Cursor;
        public double? EndMark;
        public View View;
        /// <summary>Session file only: the project file the canvas belongs to, and whether it has unsaved changes.</summary>
        public string ProjectPath;
        public bool Dirty;
        [JsonIgnore] public List<string> Files = new(); // written as the top-level "files" with relative paths
        public List<NodeD> Nodes = new();
        public List<ZoneD> Zones = new();
        public List<MediaD> Media = new();
        public List<MarkD> Marks = new();
        public List<CommentD> Comments = new();
    }

    public sealed class View { public double T, Y, Z; }

    public sealed class NodeD
    {
        public int File;
        public string Label;
        public double Pos, Len, Src, Rate = 1, GainDb, FadeIn, FadeOut;
        public float Y, Hgt = Node.H;
        public bool KeepPitch, Mute, Whole;
        public int Semis;
        public List<Pt>[] Auto;
    }

    public sealed class ZoneD { public double T0, T1; public float Y, Hgt; public List<Pt> Pts; public bool Export; public string Name; public int Hue; }
    public sealed class MediaD { public int File; public double T, Wt; public float Y, Hw; }
    public sealed class MarkD { public double T; public string Text; public int Hue; }
    public sealed class CommentD { public double T0, T1; public float Y0, Y1; public string Text; public int Hue; }

    /// <summary>A curve point; the handles of Auto points are recomputed on load.</summary>
    public sealed class Pt
    {
        public double U, V, InU, InV, OutU, OutV; public bool A;
        public static Pt Of(ZPt p) => new() { U = p.U, V = p.V, InU = p.InU, InV = p.InV, OutU = p.OutU, OutV = p.OutV, A = p.Auto };
        public ZPt To() => new(U, V) { InU = InU, InV = InV, OutU = OutU, OutV = OutV, Auto = A };
    }

    sealed class FileRef { public string Path, Rel; }

    static readonly JsonSerializerOptions Opt = new()
    {
        IncludeFields = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    /// <summary>Captures the project; call it on the thread that owns the project (inside Stage.Sync).</summary>
    public static Doc Capture(Project p)
    {
        var d = new Doc
        {
            App = typeof(ProjectFile).Assembly.GetName().Version?.ToString(3),
            Rate = p.Rate, MasterDb = p.MasterDb, Start = p.Start, Cursor = p.Cursor,
            EndMark = double.IsNaN(p.EndMark) ? null : p.EndMark,
        };
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int FileOf(string path)
        {
            if (index.TryGetValue(path, out int i)) return i;
            index[path] = i = d.Files.Count;
            d.Files.Add(path);
            return i;
        }
        foreach (var n in p.Nodes)
            d.Nodes.Add(new NodeD
            {
                File = FileOf(n.Clip.Path), Label = n.Label, Pos = n.Pos, Len = n.Len, Src = n.SrcStart, Rate = n.Rate, GainDb = n.GainDb,
                FadeIn = n.FadeIn, FadeOut = n.FadeOut, Y = n.Y, Hgt = n.Hgt, KeepPitch = n.KeepPitch, Mute = n.Mute, Whole = n.Whole, Semis = n.Semis,
                Auto = n.HasAuto ? n.Auto.Select(a => a is { Count: > 0 } ? a.Select(Pt.Of).ToList() : null).ToArray() : null,
            });
        foreach (var q in p.Zones) d.Zones.Add(new ZoneD { T0 = q.T0, T1 = q.T1, Y = q.Y, Hgt = q.Hgt, Pts = q.Pts.Select(Pt.Of).ToList(), Export = q.Export, Name = q.Export ? q.Name : null, Hue = q.Hue });
        foreach (var m in p.Media) d.Media.Add(new MediaD { File = FileOf(m.Asset.Path), T = m.T, Wt = m.Wt, Y = m.Y, Hw = m.Hw });
        foreach (var m in p.Marks) d.Marks.Add(new MarkD { T = m.T, Text = m.Text, Hue = m.Hue });
        foreach (var c in p.Comments) d.Comments.Add(new CommentD { T0 = c.T0, T1 = c.T1, Y0 = c.Y0, Y1 = c.Y1, Text = c.Text, Hue = c.Hue });
        return d;
    }

    /// <summary>JSON text of a captured document. Files are written as {path, rel} pairs.</summary>
    public static string Serialize(Doc d, string saveTo)
    {
        string dir = saveTo == null ? null : Path.GetDirectoryName(Path.GetFullPath(saveTo));
        var refs = d.Files.Select(f => new FileRef { Path = f, Rel = Rel(dir, f) }).ToList();
        var w = new Wire { Doc = d, Files = refs };
        return JsonSerializer.Serialize(w, Opt);
    }

    sealed class Wire
    {
        [JsonPropertyName("chop")] public Doc Doc;
        [JsonPropertyName("files")] public List<FileRef> Files;
    }

    static string Rel(string dir, string path)
    {
        if (dir == null) return null;
        try
        {
            string r = Path.GetRelativePath(dir, path);
            return Path.IsPathRooted(r) ? null : r;
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads a project. Each file is looked for at its absolute path, then next to the project by its relative
    /// path; Doc.Files gets whichever exists (or the original path when neither does).
    /// </summary>
    public static Doc Read(string path)
    {
        var w = JsonSerializer.Deserialize<Wire>(File.ReadAllText(path), Opt) ?? throw new InvalidDataException("empty project file");
        var d = w.Doc ?? throw new InvalidDataException("not a Chop project");
        if (d.Format > Version) throw new InvalidDataException($"made by a newer Chop ({d.App}); update to open it");
        string dir = Path.GetDirectoryName(Path.GetFullPath(path));
        d.Files = (w.Files ?? new()).Select(f =>
        {
            if (f.Path != null && File.Exists(f.Path)) return f.Path;
            if (f.Rel != null)
            {
                string near = Path.GetFullPath(Path.Combine(dir, f.Rel));
                if (File.Exists(near)) return near;
            }
            return f.Path ?? f.Rel;
        }).ToList();
        return d;
    }

    /// <summary>Writes atomically: a crash or power cut mid-write leaves the previous file intact.</summary>
    public static void WriteText(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, true);
    }

    public static bool Is(string path) => path.EndsWith(Ext, StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the canvas is autosaved; tests point it elsewhere.</summary>
    public static string SessionPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Chop", "session" + Ext);
}
