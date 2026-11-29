using System.Diagnostics;

namespace Chop;

/// <summary>
/// Project files and the session. The canvas is autosaved to the session file a second after every change
/// and on exit (also right before an update restarts the app), and restored on the next start, so closing
/// Chop never loses anything. Ctrl+S writes a .chop project file the user names; opening one (drop it,
/// Ctrl+O, or double-click it in Explorer) replaces the canvas, and Ctrl+Z brings the previous one back.
/// </summary>
sealed partial class Stage
{
    /// <summary>The .chop file the canvas was saved to or opened from; null for an unnamed canvas.</summary>
    public string ProjectPath;
    int savedEdits;
    public bool Dirty => P.Edits != savedEdits;
    /// <summary>Autosave to ProjectFile.SessionPath. The window turns it on; tests never touch the real session.</summary>
    public bool AutoSave;

    int autoRev = -1; long autoAt; bool autoWake; string autoLast;
    Task autoTask = Task.CompletedTask;
    readonly object autoGate = new();

    string ProjectName => ProjectPath == null ? null : Path.GetFileNameWithoutExtension(ProjectPath);

    ProjectFile.Doc Capture()
    {
        var d = ProjectFile.Capture(P);
        d.View = new ProjectFile.View { T = camT, Y = camY, Z = tgtZ };
        return d;
    }

    string SessionJson()
    {
        var d = Capture();
        d.ProjectPath = ProjectPath; d.Dirty = Dirty;
        return ProjectFile.Serialize(d, null);
    }

    /// <summary>Called at the end of every frame: a changed canvas is written out at most once a second, off the UI thread.</summary>
    void AutoSaveTick()
    {
        if (!AutoSave) return;
        if (P.Revision == autoRev && autoLast != null) return;
        long now = Environment.TickCount64;
        if (now - autoAt < 1000)
        {
            // Too soon after the last write: come back when the second is up (frames stop when nothing moves).
            if (!autoWake) { autoWake = true; Task.Delay((int)(1000 - (now - autoAt)) + 20).ContinueWith(_ => { autoWake = false; Host?.Frame(); }); }
            return;
        }
        autoRev = P.Revision; autoAt = now;
        // Only the cheap copy happens here; turning it into text and writing it runs in the background.
        var d = Capture(); d.ProjectPath = ProjectPath; d.Dirty = Dirty;
        string path = ProjectFile.SessionPath;
        lock (autoGate) autoTask = autoTask.ContinueWith(_ =>
        {
            try
            {
                string json = ProjectFile.Serialize(d, null);
                if (json == autoLast) return;
                ProjectFile.WriteText(path, json);
                autoLast = json;
            }
            catch { }
        });
    }

    /// <summary>Writes the session now and waits for it (exit, update restart). Call inside Sync.</summary>
    public void SaveSession() => WriteSession(SessionJson());

    /// <summary>For the UI thread (window closing): only the capture holds Sync, the waiting and writing happen outside it.</summary>
    public void SaveSessionFromUi()
    {
        string json;
        lock (Sync) json = SessionJson();
        WriteSession(json);
    }

    void WriteSession(string json)
    {
        if (!AutoSave) return;
        Task t; lock (autoGate) t = autoTask;
        try { t.Wait(3000); } catch { }
        try { ProjectFile.WriteText(ProjectFile.SessionPath, json); autoLast = json; } catch { }
    }

    /// <summary>Brings back the canvas from the last run. Call inside Sync, before anything is added.</summary>
    public bool RestoreSession()
    {
        string path = ProjectFile.SessionPath;
        if (!File.Exists(path)) return false;
        try
        {
            var d = ProjectFile.Read(path);
            if (d.Nodes.Count == 0 && d.Media.Count == 0 && d.Marks.Count == 0 && d.Comments.Count == 0 && d.Zones.Count == 0) return false;
            Load(d, false);
            P.ClearHistory();
            ProjectPath = d.ProjectPath != null && File.Exists(d.ProjectPath) ? d.ProjectPath : null;
            savedEdits = d.Dirty ? -1 : P.Edits;
            autoLast = null;
            return true;
        }
        catch (Exception ex)
        {
            // Keep the unreadable file for a look, never overwrite it with an empty canvas.
            try { File.Copy(path, path + ".broken", true); } catch { }
            Toast("couldn't restore the last session: " + ex.Message);
            return false;
        }
    }

    /// <summary>Replaces the canvas with a document. Undoable: the old canvas is one Ctrl+Z away.</summary>
    void Load(ProjectFile.Doc d, bool undoable)
    {
        if (undoable) P.Push();
        Player.Stop();
        ctx = null; edit = null; edIdx = -1; selMark = null; selComment = null; volOpen = false;
        pending.Clear(); mode = Mode.None;

        // Headers of every referenced audio file in parallel; missing files come back as silent placeholders.
        var used = d.Nodes.Select(n => n.File).Distinct().Where(i => i >= 0 && i < d.Files.Count).ToArray();
        var clips = Clip.CreateMany(used.Select(i => d.Files[i]).ToArray());
        var byIndex = new Dictionary<int, Clip>();
        for (int i = 0; i < used.Length; i++) byIndex[used[i]] = clips[i];

        var nodes = new List<Node>();
        foreach (var s in d.Nodes)
        {
            if (!byIndex.TryGetValue(s.File, out var c)) continue;
            var n = new Node
            {
                Clip = c, Label = s.Label, Pos = s.Pos, Len = Math.Max(0.001, s.Len), SrcStart = s.Src, Rate = s.Rate <= 0 ? 1 : s.Rate,
                GainDb = s.GainDb, FadeIn = s.FadeIn, FadeOut = s.FadeOut, Y = s.Y, Hgt = Math.Clamp(s.Hgt, Node.MinH, Node.MaxH),
                KeepPitch = s.KeepPitch, Mute = s.Mute, Whole = s.Whole, Semis = s.Semis, LastPos = s.Pos, LastY = s.Y,
            };
            if (s.Auto != null)
                for (int k = 0; k < Fx.Count && k < s.Auto.Length; k++)
                    if (s.Auto[k] is { Count: > 0 } a) { n.Auto[k] = a.Select(p => p.To()).ToList(); Bez.Smooth(n.Auto[k]); }
            n.Pop.Snap(0.95f); n.Pop.T = 1;
            nodes.Add(n);
        }
        var zones = d.Zones.Select(s =>
        {
            var q = new SpeedZone { T0 = s.T0, T1 = Math.Max(s.T0 + 0.01, s.T1), Y = s.Y, Hgt = s.Hgt > 0 ? s.Hgt : 150, Pts = (s.Pts ?? new()).Select(p => p.To()).ToList(), Export = s.Export, Name = s.Name ?? "", Hue = s.Hue };
            q.Smooth();
            return q;
        }).ToList();
        var media = new List<MediaItem>();
        foreach (var s in d.Media)
        {
            if (s.File < 0 || s.File >= d.Files.Count) continue;
            string f = d.Files[s.File];
            if (!assets.TryGetValue(f, out var a)) assets[f] = a = MediaAsset.Create(f);
            media.Add(new MediaItem { Asset = a, T = s.T, Y = s.Y, Wt = s.Wt, Hw = s.Hw, Sized = true });
        }

        P.Nodes = nodes; P.Zones = zones; P.Media = media;
        P.Marks = d.Marks.Select(m => new Mark { T = m.T, Text = m.Text ?? "", Hue = m.Hue }).ToList();
        P.Comments = d.Comments.Select(c => new Comment { T0 = c.T0, T1 = c.T1, Y0 = c.Y0, Y1 = c.Y1, Text = c.Text ?? "Comment", Hue = c.Hue }).ToList();
        if (d.Rate > 0) P.Rate = d.Rate;
        P.MasterDb = d.MasterDb; P.Start = Math.Max(0, d.Start); P.EndMark = d.EndMark ?? double.NaN; P.Cursor = Math.Max(0, d.Cursor);

        if (d.View is { Z: > 0 } v) { camT = v.T; camY = v.Y; z = tgtZ = Math.Clamp(v.Z, ZMin, ZMax); fly = false; velT = velY = 0; }
        else if (nodes.Count > 0) FrameAll(false);
        Changed(true);

        int missing = nodes.Where(n => n.Clip.Missing).Select(n => n.Clip).Distinct().Count()
            + media.Where(m => !File.Exists(m.Asset.Path)).Select(m => m.Asset).Distinct().Count();
        if (missing > 0) Toast($"{missing} file{(missing == 1 ? " is" : "s are")} missing: their nodes stay silent until the files are back");
    }

    /// <summary>Opens a .chop file in place of the canvas.</summary>
    public void OpenProject(string path)
    {
        ProjectFile.Doc d;
        try { d = ProjectFile.Read(path); }
        catch (Exception ex) { Toast("can't open " + Path.GetFileName(path) + ": " + ex.Message); return; }
        Load(d, P.Nodes.Count + P.Media.Count + P.Zones.Count + P.Marks.Count + P.Comments.Count > 0);
        ProjectPath = Path.GetFullPath(path);
        savedEdits = P.Edits;
        Toast("opened " + Path.GetFileName(path) + (P.Edits > 1 ? " · Ctrl+Z: back to the previous canvas" : ""));
    }

    /// <summary>Ctrl+S: saves to the project file, asking for a name the first time (or always, with Save as).</summary>
    void SaveProject(bool saveAs)
    {
        if (!saveAs && ProjectPath != null) { WriteProject(ProjectPath); return; }
        string suggest = (ProjectName ?? (P.Nodes.Count > 0 ? Path.GetFileNameWithoutExtension(P.Nodes[0].Clip.Path) : "project")) + ProjectFile.Ext;
        Host?.SaveAs(suggest, dst =>
        {
            if (!ProjectFile.Is(dst)) dst += ProjectFile.Ext;
            lock (Sync) WriteProject(dst);
            Host?.Frame();
        });
    }

    public bool WriteProject(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            ProjectFile.WriteText(path, ProjectFile.Serialize(Capture(), path));
            ProjectPath = path; savedEdits = P.Edits;
            Toast("saved " + Path.GetFileName(path));
            autoRev = -1; // the session should remember the new name
            return true;
        }
        catch (Exception ex) { Toast("save failed: " + ex.Message); return false; }
    }

    /// <summary>Ctrl+N: an empty canvas. The old one is one Ctrl+Z away.</summary>
    void NewProject()
    {
        if (P.Nodes.Count + P.Media.Count + P.Zones.Count + P.Marks.Count + P.Comments.Count == 0 && ProjectPath == null) return;
        Load(new ProjectFile.Doc { Rate = P.Rate }, true);
        ProjectPath = null; savedEdits = P.Edits;
        P.Start = 0; P.EndMark = double.NaN; P.Cursor = 0;
        Toast("new canvas · Ctrl+Z brings the old one back");
    }

    // ---------- test hooks ----------
    public void SaveProjectTo(string path) => WriteProject(path);
    public void EnableAutoSave() { AutoSave = true; autoRev = -1; }
    public void ForceAutoSave() { autoAt = 0; AutoSaveTick(); lock (autoGate) autoTask.Wait(); }
}
