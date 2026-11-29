# Chop

An audio sandbox on an infinite canvas. Drop sound files anywhere: **X is time, Y is free**. Whatever overlaps in time plays together — stack files in a column and you get a mix, put them in a row and you get a sequence. No tracks, no wires. Cut, move, speed up, fade, then drag the result straight out into Explorer, a DAW or a messenger.

![Chop](docs/screenshot.png)

## What it does

- **Canvas, not tracks.** Navigate it like a node graph: one zoom for both axes at the cursor, right-drag pans (with inertia), `F` frames everything. Pull a node's bottom edge to make it taller and see more of its waveform. Nodes snap to each other, to the markers and to the playhead.
- **Export zones: many cuts at once.** A frame on the canvas renders what it covers (its stretch of time, and only the nodes it overlaps in height) to its own file. `E` frames the selected nodes, `Alt`-drag on empty space draws one, the dock has a button. The tab above each frame has a play button (plays just that cut), its name (double-click to rename; the file is named after it) and a `DRAG` handle: drag it out to Explorer, a DAW or a chat, or click it to copy the file. Select several frames and one drag takes them all; `Ctrl+Shift+E` renders every frame into the export folder. Frames are saved with the project and change nothing in playback.
- **Nothing gets lost.** The canvas autosaves a second after every change (and on exit, and right before an update restarts the app) and comes back exactly as it was on the next start. `Ctrl+S` saves a `.chop` project file: plain JSON that references the audio (absolute and relative paths, so a folder moved together with its project still opens). Double-click a `.chop` in Explorer, drop it on the canvas or `Ctrl+O` it to open; `Ctrl+Z` brings back the canvas it replaced. Nodes whose file is gone stay where they were, silent, until the file is back.
- **Start and end markers.** The playhead runs from `START` to `END`; that stretch is also what gets exported. Drag across the ruler to select it in one go (outside it the canvas goes dim), press `R` to fit it to the selected nodes or zone, or drag the flags, or press `[` and `]` at the playhead.
- **Lengths before decoding.** The duration is read from the file header in well under a millisecond (WAV, AIFF, FLAC, MP3, Ogg Vorbis/Opus, MP4/M4A), so a dragged file already shows its real size while it is still in the air. Decoding then streams in behind it and the node is playable right away.
- **Thousands of files, little RAM.** Samples live on disk, not in memory: WAV is read in place, everything else is decoded once into a cache file (`%LOCALAPPDATA%\Chop\cache`, 20 GB by default, oldest files go first) that is memory-mapped, so the OS pages it in and out as needed. Waveforms come from small peak files and are decoded only for what is on screen, nearest first, on all cores at the lowest priority; playback and export ask for exactly the range they need and jump the queue. A drop of ~1000 long MP3s (16 GB) stays around 300 MB of private memory with frames at ~4 ms. Drawing scales the same way: far-out cards are plain bars, shadows are cached nine-patches instead of per-frame blurs, and the window only redraws when something on it changes — a thousand cards on a 2560×1440 screen draw in ~6 ms even on the CPU rasterizer. Waveforms are built from a fine 64-frame min/max level (made once from the cached samples when you zoom into a clip) and drawn as one opaque rect per pixel column, so zooming into a 20-minute file stays at a few ms per frame.
- **Fast mixer.** Playback and export share one engine; an export of a few minutes takes tens of milliseconds (hundreds of times faster than realtime), voices render in parallel, and the current range is pre-rendered in the background so dragging it out is instant.
- **Per-node speed 0.5× – 2×.** `keep pitch` off is classic nightcore (pitch follows speed); on keeps the pitch (time-stretch). Plus pitch shift ±12 semitones, gain, mute, fades, trim, split, duplicate, rename. Full undo/redo.
- **Speed zones.** Press `Z` for a zone node: between its edges the whole project plays faster or slower along a Bézier curve you draw inside it (0.5× – 2×), with the pitch kept. The tracks themselves never stretch; the playhead just runs through that stretch of time at the curve's speed, and the export follows it.
- **Images and videos.** Drop pictures, GIFs or videos (silent, looping) next to the audio as references; move and resize them like nodes.
- **Automation curves.** Right-click a node: its panel opens right under it with speed, pitch and gain, and a curve editor running along the node's own length for **gain, pan, low-pass and high-pass** — Bézier points with handles, heard live and rendered into the export.
- **Glass dock.** Transport, volume, snapping and settings sit in a dock at the bottom. Drag the zone button onto the canvas to drop a speed zone where you want it.
- **Notes and comments.** `M` pins a note to the timeline at the playhead, `C` wraps the selection in a titled frame that moves everything inside it.
- **Edits never click.** Changing gain, fades or a trim while playing keeps the running voices; anything that really moves the sound is cross-faded over a few milliseconds.
- **Two volumes.** `master` is part of the mix and of the export; `app` only changes what you hear.
- **Springs everywhere.** Camera, cards, sliders, panels and the playhead ease with damped springs instead of snapping.
- **WAV (16 / 24-bit, 32-bit float) or MP3** output. MP3 export currently needs Windows.
- **Cross-platform:** C# on Avalonia + Skia. WASAPI on Windows, OpenAL Soft on Linux and macOS. Only the Windows build is tested so far.
- **Self-updating** from GitHub releases (Windows), with an installer.

## Controls

| Action | How |
| --- | --- |
| Add audio, images, video | drop files on the canvas (hold `Shift` to stack them as a column), or `Ctrl+O` |
| Pan / zoom | right or middle drag / wheel (both axes, at the cursor). `Shift`+wheel: scroll time, `Ctrl`/`Alt`+wheel: scroll up and down |
| Node height | drag a node's bottom edge |
| Controls and curves of a node or zone | right-click it (without dragging) or double-click its body: the panel opens under it. Pick gain / pan / low-pass / high-pass; click in the curve to add a point, drag points and the selected point's handles (`Alt` breaks the tangent), double-click a point to remove it. `Esc` closes |
| Snapping | the magnet in the dock (off by default); `Shift` flips it while dragging |
| Frame everything / the selection | `F` |
| Move a node | drag it. `Alt`: leave a copy behind |
| Trim / fade | drag a node's edge / the dots in its top corners |
| Select | click, `Ctrl`/`Shift`+click, or drag a box on empty space |
| Playhead | click empty space or the ruler; drag on the ruler to scrub |
| Export zones | `E` around the selection, `Alt`-drag on empty space, or the dock button; drag a tab's `DRAG` out, click it to copy, `Ctrl+Shift+E` renders them all |
| Main range | drag across the ruler (`Alt`-drag on the ruler scrubs). `R`: the range hugs the selection. Double-click the ruler: everything again |
| Start / end | drag the `START` / `END` flags, or `[` / `]` (also `I` / `O`) at the playhead. Double-click a flag to reset it |
| Play / stop, loop | `Space`, `L` |
| Cut a node | `S` cuts the node under the mouse where the mouse is (no node under it: at the playhead) |
| Delete, duplicate | `Del`, `Ctrl+D` |
| Mute | the speaker chip on the node, or `Ctrl+M` |
| Rename | `F2`, or double-click a node's name |
| Note on the timeline | `M` at the playhead, then type. Drag the flag to move it, double-click to rename, `Del` removes it |
| Comment frame | `C` around the selection (or at the mouse). Drag the title to move it with its nodes, the corner to resize |
| Speed zone | `Z`, the zone button, or drag that button onto the canvas. Drag the zone to move it, its edges to resize; its speed curve is edited in its panel (right-click or double-click it) |
| Undo / redo | `Ctrl+Z` / `Ctrl+Y` |
| Speed, pitch, gain | right-click the node |
| Drag the result out | drag the `DRAG OUT` button; a plain click or `Ctrl+C` copies it as a file |
| Project: save, save as, new canvas | `Ctrl+S`, `Ctrl+Shift+S`, `Ctrl+N` (the canvas also autosaves) |
| Save the audio as, show the last export in Explorer | `Ctrl+Alt+S`, `Ctrl+E` |
| Node's file: show in Explorer, copy its path | `Ctrl+R`, `Ctrl+Shift+C`; the node panel also opens it in its default app |
| Full screen | `F11` |
| Reset a slider | double-click or right-click it |
| All shortcuts | `F1` |

Exports go to `Music\Chop` (changeable in settings) and are never overwritten, so a DAW that references a dropped file keeps working.

## Install

**Windows:** download `ChopSetup.exe` from [Releases](../../releases) and run it — it installs for the current user (no admin rights) and adds shortcuts. `Chop.exe` from the same page is the portable version. Both need the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64); Windows offers to download it if it is missing.

**Linux / macOS:** build from source (needs the .NET 10 SDK; `ffmpeg` on `PATH` is used for formats other than WAV, Ogg and MP3):

```
dotnet publish Chop.csproj -c Release -r linux-x64 --self-contained false -o out
```

(`osx-arm64` / `osx-x64` for macOS.) Keep it as a folder there: the bundled OpenAL library is loaded from next to the executable.

## Build (Windows)

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

produces `dist\Chop.exe` and `dist\ChopSetup.exe`. The version lives in `Directory.Build.props`; a release is a GitHub release tagged `vX.Y.Z` with both files attached (the updater looks for the asset named `Chop.exe`).

Headless checks, no window and no sound: `Chop.exe --selftest outDir file...` (header probe vs. decode, editing with a simulated mouse, speed zones, click-free live edits, export, muted playback on every backend) and `Chop.exe --shot out.png file...` (renders the UI into an image). `Chop.exe --wavebench report.txt file` (frame cost while zooming into one long node down to single samples), `Chop.exe --uibench report.txt folder` (frame cost by section with a thousand cards at several zoom levels) and `Chop.exe --stress report.txt folder` drops every audio file of a folder and reports memory, frame times, how fast waveforms fill in and playback from the middle.

## Credits

- [Avalonia](https://github.com/AvaloniaUI/Avalonia) and [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT) — window and drawing
- [NAudio](https://github.com/naudio/NAudio), [NVorbis](https://github.com/NVorbis/NVorbis), [NLayer](https://github.com/naudio/NLayer) (MIT) — decoding, WASAPI, encoding
- [SoundTouch.Net](https://github.com/owoudenberg/soundtouch.net) (LGPL-2.1) — time-stretch and pitch shift
- [Silk.NET](https://github.com/dotnet/Silk.NET) (MIT) with [OpenAL Soft](https://github.com/kcat/openal-soft) (LGPL-2.0) — audio output on Linux and macOS

## License

MIT
