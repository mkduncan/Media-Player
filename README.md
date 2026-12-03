# Media Player

[![CI](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml/badge.svg)](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![Platform: Windows 10/11](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6.svg)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)

A fast, keyboard-friendly video player and media library browser for Windows, built with C#, WinForms, LibVLC, and .NET 10.

![Media Player playing a video with the playlist panel on the left](docs/images/main-window.png)

## Features

### Playback
- Plays virtually any local video format supported by LibVLC, with play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, and 5 s / 30 s keyboard jumps.
- Variable playback speed from `0.25×` to `4×`, volume control with mute, peak or loudness audio normalization, and video rotation in 90° steps.
- Fit-to-window, stretch-to-fill, original-size, and borderless full-screen display modes.
- Shuffle all, random, repeat one, and repeat all modes with right-click mode pickers.
- Automatic failure recovery: unplayable files are skipped after a brief status notice, and playback stops after consecutive failures rather than looping indefinitely.

### Playlist and Library
- Add individual files, entire folders recursively (`Ctrl+O`, `Ctrl+Shift+O`), or drag and drop files, folders, and playlists onto the window.
- Background folder scanning with live progress, cancellation support, and per-volume SQLite caching so rescans only probe new or changed files.
- Open and save **M3U**, **M3U8**, **XSPF**, and **JSON** playlists with atomic writes and strict import limits.
- Rich metadata columns extracted via `ffprobe`: display name, duration, resolution, codecs, frame rate, container format, file size, and embedded tags (`title`, `artist`, `album`, `genre`, `comment`, and custom tags).
- Show, hide, drag-reorder, and multi-level sort columns (up to 3 sort keys). The visible order is always the play order.
- Real-time filtering by selected field or `tag:value` syntax (for example `codec:hevc`, `ext:mkv`, `res:1920`, or `genre:jazz`).
- Details and thumbnail views, with background thumbnail generation and an LRU-bounded 2 GB on-disk cache.
- Built-in **Database Viewer** (`Tools > Database Viewer...`) with search and CSV export.

### Desktop Integration and Polish
- Single instance per Windows user: opening files from Explorer or "Open with" forwards them to the running window over a user-scoped named pipe.
- Five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**) with matching Windows title bars, menus, scroll bars, headers, and DPI-crisp vector icons.
- Persistent window geometry, splitter position, theme, volume, playback preferences, filter, column layout, and multi-column sort order.
- Optional local ONNX face-analysis overlay (see [Face analysis](#face-analysis)).

## Keyboard Shortcuts

Press **F1** inside the app to view the full shortcut reference. Key bindings:

| Keys | Action |
|---|---|
| `Space` or `Ctrl+P` | Play / pause |
| `Ctrl+Shift+S` | Stop |
| `Left` / `Right` | Seek 5 seconds (hold `Shift` for 30 seconds) |
| `Up` / `Down` | Volume (`Ctrl+Up` / `Ctrl+Down` while the playlist has focus) |
| `N` / `P` | Next / previous (`Ctrl+N` / `Ctrl+B`) |
| `[` / `]` | Slower / faster playback speed |
| `M` | Mute / unmute |
| `F` or `F11` | Toggle full screen (`Esc` exits) |
| `Enter` / `Delete` | Play / remove the selected playlist entry |
| `Ctrl+O` / `Ctrl+Shift+O` | Add files / add folder |
| `Ctrl+L` / `Ctrl+S` | Open / save playlist |
| `F1` | Keyboard shortcuts reference |

Single-key shortcuts are automatically ignored while typing in the filter input.

## Install

Download `MediaPlayer-<version>-win-x64.zip` from [GitHub Releases](https://github.com/mkduncan/Media-Player/releases), extract it, and run `MediaPlayer.exe`. The release build is self-contained: it bundles LibVLC and requires no separate .NET runtime installation.

**Optional: FFmpeg.** Duration, resolution, codec, embedded tag metadata, and thumbnails use `ffprobe` and `ffmpeg` on `PATH` (for example, `winget install Gyan.FFmpeg`). Without FFmpeg installed, playback works normally and metadata/thumbnail columns remain empty.

## Build from Source

### Requirements
- Windows 10 or Windows 11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Optional: `ffmpeg` and `ffprobe` on `PATH`

### Commands

```bash
# Build
dotnet build MediaPlayer.sln

# Run the test suite
dotnet test MediaPlayer.sln

# Run the application
dotnet run --project src/MediaPlayer

# Publish a self-contained single-file win-x64 build to artifacts/publish/win-x64/
dotnet publish src/MediaPlayer -c Release -p:PublishProfile=win-x64
```

The build enforces warnings as errors, central package management (`Directory.Packages.props`), code-style analyzers (`.editorconfig`), single-file hazard analysis, and NuGet vulnerability auditing. See [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines and [docs/architecture.md](docs/architecture.md) for a technical overview.

## Data Storage and Cache Management

All user data is stored per Windows user under `%LocalAppData%\MediaPlayer\`:

| Path | Contents |
|---|---|
| `settings.json` | Window layout, theme, column order, sort stack, and playback preferences |
| `playlist.db` | Saved playlist entries (SQLite) |
| `DiskCache\*_cache.db` | Per-volume media probe and directory scan cache (SQLite) |
| `thumbnails\` | Cached PNG thumbnails, LRU-capped at 2 GB |
| `Models\` | Optional face-analysis ONNX models, downloaded on first use |
| `Logs\` | Rotating application logs (**Help > Open Log Folder**) |

Use **Tools > Clean Cache...** to either **Remove invalid entries** (pruning missing files and enforcing the thumbnail cap) or **Delete all cache data** (wiping scan caches across every volume and all cached thumbnails while keeping your playlist, settings, and downloaded models). Use **Tools > Cache Statistics...** to inspect disk usage. Deleting `%LocalAppData%\MediaPlayer\` resets the application completely.

## Face Analysis

**View > Enable Face Analysis** downloads pinned, SHA-256-verified ONNX models on first use and renders tracked face overlays on the video surface. All inference runs locally via ONNX Runtime; no video frames or metadata leave your machine.

Third-party model licenses apply separately from this repository's MIT license. In particular, InsightFace's `buffalo_l` models are distributed for non-commercial research use. Review the upstream model licenses before redistributing models or using this optional feature commercially.

## License

This project is licensed under the [MIT License](LICENSE).

Third-party libraries remain subject to their respective licenses:
- **LibVLC** and **LibVLCSharp** — LGPL-2.1-or-later
- **ONNX Runtime**, **Microsoft.Data.Sqlite**, **FFMpegCore**, and **Newtonsoft.Json** — MIT
