# Media Player

[![CI](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml/badge.svg)](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![Platform: Windows 10/11](https://img.shields.io/badge/Platform-Windows%2010%2F11-0078D6.svg)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)

A keyboard-friendly Windows desktop video player and media library browser built with C#, WinForms, LibVLC, and .NET 10.

![Media Player in Dark theme playing a video alongside the playlist metadata columns](docs/images/main-window.png)

## Requirements

- **OS:** Windows 10 or Windows 11 (x64)
- **Runtime:** None required for release binaries (the self-contained build bundles .NET 10 and LibVLC). Building from source requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).
- **Optional — FFmpeg on `PATH`:** Stream metadata (duration, resolution, codecs, frame rate, embedded tags) and video thumbnails use `ffprobe` and `ffmpeg` on `PATH` (for example, `winget install Gyan.FFmpeg`). **If FFmpeg is not installed**, playback, playlist management, filename/extension filtering, themes, and keyboard controls continue to work normally while metadata columns and thumbnail previews remain empty.

## Install

1. Download `MediaPlayer-<version>-win-x64.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/mkduncan/Media-Player/releases).
2. Verify the archive checksum in PowerShell:

   ```powershell
   Get-FileHash .\MediaPlayer-<version>-win-x64.zip -Algorithm SHA256
   ```

   Compare the output against `SHA256SUMS.txt`.
3. Extract the archive (containing `MediaPlayer.exe`, `LICENSE`, and `THIRD-PARTY-NOTICES.txt`) and run `MediaPlayer.exe`.

> **Note:** On the first launch of a release build, the self-contained single-file executable extracts LibVLC's native libraries into its local cache, which can take 20–40 seconds. Subsequent launches reuse the extracted cache.

## Features

### Playback
- Plays local video and animated-image files across 47 supported extensions (including MP4, MKV, AVI, MOV, WebM, TS, MPEG, WMV, FLV, GIF, and WebP) via LibVLC.
- Play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, and 5 s / 30 s keyboard jumps.
- Variable playback speed (`0.25×` to `4×`), volume control with mute, peak or loudness audio normalization, and video rotation in 90° steps.
- Fit-to-window, stretch-to-fill, original-size, and borderless full-screen display modes.
- Shuffle all, random, repeat one, and repeat all modes with right-click and keyboard (`Shift+F10` / `Apps`) mode pickers.
- Automatic failure recovery: unplayable files are skipped after a brief status notice, and playback stops after consecutive failures rather than looping indefinitely.

### Playlist and Library
- Add individual files (`Ctrl+O`), entire folders recursively (`Ctrl+Shift+O`), or drag and drop files, folders, and playlists onto the window.
- Background folder scanning with live progress, cancellation (`Tools > Cancel Background Task`), and per-volume SQLite caching so rescans only probe new or changed files.
- Open and save **M3U**, **M3U8**, **XSPF**, and **JSON** playlists with atomic writes and strict size/entry limits.
- Metadata columns extracted via `ffprobe`: display name, duration, resolution, audio presence, video/audio codecs, and optional extended columns (`View > Show All Metadata Columns`: container format, frame rate, bitrate, file size, embedded tags such as `title`, `artist`, `album`, `genre`, `comment`, and custom tags).
- Show, hide, drag-reorder, and multi-level sort columns (up to 3 sort keys). The visible order is always the play order.
- Real-time filtering (`Ctrl+F`) by selected field or `tag:value` syntax (for example `codec:h264`, `ext:mkv`, `res:1920`, or `genre:ambient`).
- **Details**, **Thumbnails**, and **Hidden** playlist views (`View > Playlist View`), with background thumbnail generation and an LRU-bounded 2 GB on-disk cache.
- Built-in **Database Viewer** (`Tools > Database Viewer...`) with search and CSV export.

### Desktop Integration and Polish
- Single instance per Windows user: opening files from Explorer or "Open with" forwards them to the running window over a current-user named pipe.
- Five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**) checked against WCAG contrast targets, with matching Windows title bars, menus, scroll bars, headers, and DPI-crisp procedural vector icons.
- Persistent window geometry, splitter position, theme, volume, playback preferences, filter, column layout, and multi-column sort order.
- Keyboard-accessible controls with accessible names and automatic recovery from corrupt SQLite cache or playlist databases.
- Optional local face detection and tracking overlay, off by default (see [Face Detection](#face-detection)).

## Screenshots

### Thumbnail View and Metadata Filtering (`codec:h264`)
![Thumbnail view showing generated video thumbnails filtered by codec:h264](docs/images/thumbnails-filter.png)

### Light Theme and Library Metadata
![Media Player in Light theme showing themed title bar, metadata columns, and live playback](docs/images/light-theme.png)

### Keyboard Shortcuts Reference (`F1`)
![Keyboard Shortcuts dialog displaying all 19 grouped keyboard bindings](docs/images/keyboard-shortcuts.png)

## Keyboard Shortcuts

Press **F1** inside the app to open the shortcut reference. The table below matches `Help > Keyboard Shortcuts` (`MainForm.KeyboardShortcuts`) one-to-one:

| Group | Keys | Action |
|---|---|---|
| Playback | `Space` or `Ctrl+P` | Play / pause |
| Playback | `Ctrl+Shift+S` | Stop |
| Playback | `N` or `Ctrl+N` | Next |
| Playback | `P` or `Ctrl+B` | Previous |
| Playback | `Left` / `Right` | Seek 5 seconds |
| Playback | `Shift+Left` / `Shift+Right` | Seek 30 seconds |
| Playback | `[` / `]` | Slower / faster |
| Playback | `Up` / `Down` | Volume (`Ctrl+Up` / `Ctrl+Down` in the playlist) |
| Playback | `M` | Mute |
| View | `F` or `F11` | Full screen |
| View | `Esc` | Leave full screen |
| Playlist | `Ctrl+F` | Focus playlist filter |
| Playlist | `Enter` | Play the selected file |
| Playlist | `Delete` | Remove the selected file |
| Files | `Ctrl+O` | Add files |
| Files | `Ctrl+Shift+O` | Add a folder |
| Files | `Ctrl+L` | Open a playlist |
| Files | `Ctrl+S` | Save the playlist |
| Help | `F1` | Keyboard shortcuts |

Single-key shortcuts are automatically ignored while typing in the filter input, and `Space` activates the focused transport button normally when navigating by keyboard.

## Build from Source

Requires Windows 10 or 11 (x64) and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
# Build (warnings are errors)
dotnet build MediaPlayer.sln

# Run the full test suite (151 test methods / 225 test cases)
dotnet test MediaPlayer.sln

# Run the application
dotnet run --project src/MediaPlayer

# Publish a self-contained single-file win-x64 build to artifacts/publish/win-x64/
dotnet publish src/MediaPlayer -c Release -p:PublishProfile=win-x64
```

The build enforces warnings as errors, central package management with transitive pinning (`Directory.Packages.props`), code-style analyzers (`.editorconfig`), single-file hazard analysis, and NuGet vulnerability auditing at all severities. See [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines and [docs/architecture.md](docs/architecture.md) for a technical overview.

## Data Storage and Cache Management

All user data is stored per Windows user under `%LocalAppData%\MediaPlayer\` (which can be overridden with the `MEDIAPLAYER_DATA_DIR` environment variable):

| Path | Contents |
|---|---|
| `settings.json` | Window layout, theme, column order, sort stack, and playback preferences |
| `playlist.db` | SQLite index of scanned playlist entries (use `Ctrl+S` to export a playlist file for reloading later) |
| `DiskCache\*_cache.db` | Per-volume media probe and directory scan cache (SQLite) |
| `thumbnails\` | Cached PNG thumbnails, LRU-capped at 2 GB |
| `Models\` | Optional face-detection and attribute ONNX models (`det_10g.onnx`, and `genderage.onnx` / `fairface_ethnicity.onnx` if enabled), downloaded on demand |
| `FaceAnalysisSnapshots\` | Temporary frame snapshots used while face detection is active; deleted immediately after each frame and cleaned up on startup |
| `Logs\` | Rotating application logs (**Help > Open Log Folder**) |

Use **Tools > Clean Cache...** to either **Remove invalid entries** (pruning missing files and enforcing the thumbnail cap) or **Delete all cache data** (wiping scan caches across every volume and all cached thumbnails while keeping your settings and downloaded models). Use **Tools > Cache Statistics...** to inspect disk usage. Corrupt SQLite database files are quarantined automatically (`.corrupt.<timestamp>`) and recreated. Deleting `%LocalAppData%\MediaPlayer\` resets the application completely.

## Face Detection

Face detection is **off by default**, and no model files are downloaded unless you enable it:

- **Detection and tracking (`View > Enable Face Detection`):** Uses InsightFace's SCRFD detector (`det_10g.onnx`) and IoU cross-frame tracking to draw tracked face bounding boxes (**View > Show Face Bounding Boxes**) and show a tracked-face count in the summary bar.
- **Optional attribute estimation (`View > Estimate Face Attributes (Age, Gender, Race)`):** Controlled by a separate setting that is **off by default**. When turned on alongside face detection, it additionally loads InsightFace's `genderage.onnx` (age and gender) and FairFace's `fairface_ethnicity.onnx` (7-class race/ethnicity: White, Black, Latino/Hispanic, East Asian, SE Asian, Indian, Middle Eastern), showing age/gender tags on bounding boxes and an `Ages / Sexes / Races` summary bar.
- **Local execution:** All ONNX Runtime inference runs locally on the CPU; no video frames or metadata leave your machine.
- **Model downloads and verification:** Enabling face detection for the first time downloads InsightFace's `buffalo_l.zip` archive (~288 MB) from InsightFace GitHub Releases and extracts `det_10g.onnx` (plus `genderage.onnx` if attribute estimation is enabled). Enabling attribute estimation also downloads the standalone FairFace ONNX model (`fairface_ethnicity.onnx` from `yakhyo/fairface-onnx`). Every model is verified against a hardcoded SHA-256 digest before moving into `%LocalAppData%\MediaPlayer\Models\`.
- **Model license terms:** Third-party model licenses apply separately from this repository's MIT license. InsightFace distributes the `buffalo_l` pretrained models for **non-commercial research purposes only** (see https://github.com/deepinsight/insightface), and the FairFace weights are governed by the upstream FairFace project terms (see https://github.com/joojs/fairface and https://github.com/yakhyo/fairface-onnx). Review those terms before using this optional feature commercially or redistributing models.

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting instructions and a summary of the safeguards implemented for playlist parsing, path validation, `ffmpeg`/`ffprobe` invocation, SHA-256-pinned model downloads, and single-instance IPC.

## Development Approach

The repository owner designs, specifies, reviews, and verifies the application and directs AI coding agents through implementation using the engineering conventions and invariants in [AGENTS.md](AGENTS.md). Every change is validated against strict compiler/analyzer settings (`TreatWarningsAsErrors`), 151 xUnit test methods (225 test cases), CI dependency vulnerability auditing, and manual live testing on Windows.

## License

This project is licensed under the [MIT License](LICENSE).

Self-contained releases include [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) with full attribution and license texts for bundled dependencies, including:
- **LibVLC** and **LibVLCSharp** — LGPL-2.1-or-later
- **SQLitePCLRaw** — Apache-2.0 (bundling **SQLite**, Public Domain)
- **.NET Runtime**, **ONNX Runtime**, **Microsoft.Data.Sqlite**, **FFMpegCore**, and **Newtonsoft.Json** — MIT
