# Chop

A tiny, fast audio trimmer for Windows. Drop a track in, select a piece on the waveform, drag the cut straight out into Explorer, a DAW or a messenger.

![Chop](docs/screenshot.png)

## Features

- **Drag in, drag out.** Drop any audio file on the window; drag the selection (or the `DRAG OUT` button) to wherever you need the file.
- **Instant open.** Decoding is progressive: the window is usable right away and the waveform fills in while the file loads (an hour-long MP3 opens in ~30 ms and finishes decoding in ~5 s).
- **Speed 0.5x – 2x.** With `keep pitch` off it is classic nightcore (pitch follows speed); with it on the pitch stays put (time-stretch).
- **Pitch shift** ±12 semitones, **normalize**, 5 ms edge **fades**, **loop** preview.
- **What you hear is what you export.** Preview and export share one processing chain, and the cut length shown on the button already accounts for speed.
- **WAV (24-bit) or MP3 (320 kbps)** output.
- Reads MP3, WAV, FLAC, OGG, M4A/AAC out of the box; anything else (Opus, video files, multichannel) through `ffmpeg` if it is on `PATH`.

## Controls

| Action | How |
| --- | --- |
| Select | left-drag on the waveform; drag an edge to resize |
| New selection over an existing one | right-drag |
| Select all / clear | double-click or `Ctrl+A` / `Esc` |
| Drag the cut out | drag from inside the selection, or from the `DRAG OUT` button |
| Copy the cut as a file | `Ctrl+C` or click `DRAG OUT` |
| Save as… | `Ctrl+S` |
| Play / stop | `Space` |
| Loop | `L` |
| Zoom / scroll | mouse wheel / `Shift`+wheel or middle-drag |
| Reset a slider | double-click or right-click it |
| Open file / open export folder | `Ctrl+O` / `Ctrl+E` |

Exports are written to `Music\Chop` and are never overwritten, so a DAW that references a dropped file keeps working.

## Download

Grab `Chop.exe` from [Releases](../../releases). It needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64).

## Build

```
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:PublishReadyToRun=true -o dist
```

## Credits

- [NAudio](https://github.com/naudio/NAudio) and [NAudio.Vorbis](https://github.com/naudio/Vorbis) (MIT) — decoding, playback, encoding
- [SoundTouch.Net](https://github.com/owoudenberg/soundtouch.net) (LGPL-2.1) — time-stretch and pitch shift

## License

MIT
