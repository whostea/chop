# Chop

A tiny, fast half-DAW for Windows, laid out like REAPER: drop tracks in, cut, move, change speed and volume, then drag the result straight out into Explorer, a DAW or a messenger.

![Chop](docs/screenshot.png)

## Features

- **Tracks and items.** Track panels on the left (volume, mute, solo), a timeline with items on the right. Move items in time and between tracks, trim their edges, split, duplicate, fade in/out. Full undo/redo.
- **Drag in, drag out.** Drop any audio files on a lane; drag the time selection (from the ruler) or the `DRAG OUT` button to wherever you need the rendered file.
- **Instant open.** Decoding is progressive: the window is usable right away and waveforms fill in while files load (an hour-long MP3 opens in ~30 ms and finishes decoding in ~5 s).
- **Per-item speed 0.5x – 2x.** With `keep pitch` off it is classic nightcore (pitch follows speed); with it on the pitch stays put (time-stretch). Plus pitch shift ±12 semitones.
- **Volume everywhere:** master, per track, per item. Normalize on export.
- **What you hear is what you export.** Playback and export run through the same mixer.
- **WAV (16/24-bit) or MP3 (128–320 kbps)** output.
- **Self-updating.** Checks GitHub releases on start; one click (or automatically, if enabled in settings) installs the new version.
- Reads MP3, WAV, FLAC, OGG, M4A/AAC out of the box; anything else (Opus, video files, multichannel) through `ffmpeg` if it is on `PATH`.

## Controls

| Action | How |
| --- | --- |
| Add audio | drop files on a lane (below the last track = new track), or `Ctrl+O` |
| Select / move an item | click / drag it; `Ctrl`+click adds to the selection |
| Trim | drag an item's left or right edge |
| Fade in / out | drag the handle in an item's top corner |
| Split at the edit cursor | `S` |
| Delete / duplicate items | `Del` / `Ctrl+D` |
| Time selection | drag on the ruler or on empty lane space (right-drag works over items too); double-click an item to select its range |
| Edit cursor | click on the ruler or empty space |
| Drag the result out | drag from inside the time selection on the ruler, or from the `DRAG OUT` button |
| Copy the result as a file | `Ctrl+C` or click `DRAG OUT` |
| Save as… | `Ctrl+S` |
| Play / stop, loop the time selection | `Space`, `L` |
| Speed, pitch, item volume | sliders in the bottom bar: they act on the selected items, or on all items when nothing is selected |
| Track volume / mute / solo / remove | track panel on the left; double-click below the tracks or `Ctrl+T` adds a track |
| Undo / redo | `Ctrl+Z` / `Ctrl+Y` |
| Zoom / scroll | wheel / `Shift`+wheel; `Ctrl`+wheel changes track height, `Alt`+wheel scrolls tracks, middle-drag pans |
| Zoom to fit | `F` |
| No snapping | hold `Shift` while dragging |
| Reset a slider | double-click or right-click it |
| Clear selections | `Esc` |
| Settings | `set` button |

What gets exported: the time selection if there is one, otherwise the span of the selected items, otherwise the whole project — always the full mix of audible tracks. Exports go to `Music\Chop` (changeable in settings) and are never overwritten, so a DAW that references a dropped file keeps working.

## Install

Download `ChopSetup.exe` from [Releases](../../releases) and run it: it installs for the current user (no admin rights), adds shortcuts and an entry in "Installed apps". `Chop.exe` from the same page is the portable version.

Both need the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64); Windows offers to download it if it is missing.

## Build

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

produces `dist\Chop.exe` and `dist\ChopSetup.exe`. The version lives in `Directory.Build.props`; a release is a GitHub release tagged `vX.Y.Z` with both files attached (the updater looks for the asset named `Chop.exe`).

## Credits

- [NAudio](https://github.com/naudio/NAudio) and [NAudio.Vorbis](https://github.com/naudio/Vorbis) (MIT) — decoding, playback, encoding
- [SoundTouch.Net](https://github.com/owoudenberg/soundtouch.net) (LGPL-2.1) — time-stretch and pitch shift

## License

MIT
