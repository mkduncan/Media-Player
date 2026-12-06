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
- **Optional — FFmpeg on `PATH`:** Stream metadata (duration, resolution, codecs, frame rate, embedded tags), video thumbnails, and batch frame sampling for playlist face scans use `ffprobe` and `ffmpeg` on `PATH` (for example, `winget install Gyan.FFmpeg`). **If FFmpeg is not installed**, playback, playlist management, filename/extension filtering, themes, and keyboard controls continue to work normally while metadata columns and thumbnail previews remain empty; Media Player shows a single dismissible banner explaining how to install FFmpeg.

## Install

1. Download `MediaPlayer-1.1.0-win-x64.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/mkduncan/Media-Player/releases) (substitute the version number for newer releases).
2. Verify the archive checksum in PowerShell:

   ```powershell
   $actual = (Get-FileHash .\MediaPlayer-1.1.0-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()
   $expected = (Get-Content .\SHA256SUMS.txt).Split()[0]
   if ($actual -eq $expected) { "Checksum OK" } else { throw "Checksum mismatch: $actual != $expected" }
   ```

3. Extract the archive (containing `MediaPlayer.exe`, `LICENSE`, and `THIRD-PARTY-NOTICES.txt`) and run `MediaPlayer.exe`.

> **Note:** On the first launch of a release build, the self-contained single-file executable extracts LibVLC's native libraries into its local cache, so initial startup takes noticeably longer than subsequent launches that reuse the extracted cache.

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
- Metadata columns extracted via `ffprobe`: display name, duration, resolution, audio presence, video/audio codecs, face subjects, and optional extended columns (`View > Show All Metadata Columns`: container format, frame rate, bitrate, file size, unique subject counts, saved face-scan hashes, embedded tags such as `title`, `artist`, `album`, `genre`, `comment`, and custom tags).
- Show, hide, drag-reorder, and multi-level sort columns (up to 3 sort keys). The visible order is always the play order.
- Real-time filtering (`Ctrl+F`) by selected field or `tag:value` syntax — including compound queries and face-subject filters (for example `codec:h264`, `ext:mkv`, `res:1920`, `genre:ambient`, `gender:female`, `age:25-40`, `race:east asian`, or `gender:female race:east asian age:25-40`).
- **Details**, **Thumbnails**, and **Hidden** playlist views (`View > Playlist View`), with background thumbnail generation and an LRU-bounded 2 GB on-disk cache.
- Built-in **Database Viewer** (`Tools > Database Viewer...`) with full metadata search (including indexed face-subject tags) and CSV export.

### Desktop Integration and Polish
- Single instance per Windows user: opening files from Explorer or "Open with" forwards them to the running window over a current-user named pipe.
- Five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**) checked against WCAG contrast targets, with matching Windows title bars, menus, scroll bars, headers, and DPI-crisp procedural vector icons.
- Persistent window geometry, splitter position, theme, volume, playback preferences, filter, column layout, and multi-column sort order.
- Keyboard-accessible controls with accessible names (see [docs/accessibility.md](docs/accessibility.md)) and automatic recovery from corrupt SQLite cache or playlist databases.
- Optional on-device face analysis (off by default): live SCRFD face detection and tracking overlay, plus automated playlist-wide unique-subject scanning and indexable metadata tagging with ArcFace recognition (`w600k_r50.onnx`) and separate opt-in switches for age/gender estimation and 7-class race/ethnicity classification (see [Face Analysis](#face-analysis)).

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

# Run the full test suite (177 test methods / 256 test cases)
dotnet test MediaPlayer.sln

# Run the application
dotnet run --project src/MediaPlayer

# Publish a self-contained single-file win-x64 build to artifacts/publish/win-x64/
dotnet publish src/MediaPlayer -c Release -p:PublishProfile=win-x64
```

The build enforces warnings as errors, central package management with transitive pinning (`Directory.Packages.props`), code-style analyzers (`.editorconfig`), single-file hazard analysis, and NuGet vulnerability auditing at all severities. See [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines, [docs/architecture.md](docs/architecture.md) for a technical overview, and [docs/accessibility.md](docs/accessibility.md) for accessibility coverage.

## Data Storage and Cache Management

All user data is stored per Windows user under `%LocalAppData%\MediaPlayer\` (which can be overridden with the `MEDIAPLAYER_DATA_DIR` environment variable):

| Path | Contents |
|---|---|
| `settings.json` | Window layout, theme, column order, sort stack, and playback preferences |
| `playlist.db` | SQLite index of scanned playlist entries, including indexed face-scan hashes and subject summaries (use `Ctrl+S` to export a playlist file for reloading later) |
| `DiskCache\*_cache.db` | Per-volume media probe, directory scan, and face-scan metadata cache (SQLite) |
| `thumbnails\` | Cached PNG thumbnails, LRU-capped at 2 GB |
| `Models\` | Optional face-analysis ONNX models (`det_10g.onnx`, `w600k_r50.onnx`, `genderage.onnx`, and `fairface_ethnicity.onnx` if enabled), downloaded on demand |
| `FaceAnalysisSnapshots\` | Temporary frame snapshots and playlist scan frame batches; deleted immediately after analysis and cleaned up on startup |
| `Logs\` | Rotating application logs (**Help > Open Log Folder**) |

Use **Tools > Clean Cache...** to either **Remove invalid entries** (pruning missing files and enforcing the thumbnail cap) or **Delete all cache data** (wiping scan caches across every volume and all cached thumbnails while keeping your settings and downloaded models). Use **Tools > Cache Statistics...** to inspect disk usage. Corrupt SQLite database files are quarantined automatically (`.corrupt.<timestamp>`) and recreated. Deleting `%LocalAppData%\MediaPlayer\` resets the application completely.

## Face Analysis

All face-analysis features are **off by default**, and no model files are downloaded unless you explicitly enable them in the **View** menu or run **Tools > Scan Playlist for Faces**. Every switch is independent:

- **Live detection and tracking (`View > Enable Face Detection`):** Uses InsightFace's SCRFD detector (`det_10g.onnx`) and IoU cross-frame tracking to draw tracked face bounding boxes (**View > Show Face Bounding Boxes**) and show a tracked-face count in the summary bar (`1 face tracked`, `2 faces tracked`).
- **Optional age and gender estimation (`View > Estimate Age and Gender`, off by default):** Independently loads InsightFace's `genderage.onnx` to add an integer age and M/F tag on live bounding boxes (for example `#3 28F`), `Ages` / `Genders` to the summary bar, and median age / majority gender tags per unique subject during playlist face scans.
- **Optional race/ethnicity classification (`View > Estimate Race / Ethnicity`, off by default):** Independently loads FairFace's `fairface_ethnicity.onnx` (7 classes: White, Black, Latino/Hispanic, East Asian, SE Asian, Indian, Middle Eastern) and adds `Races` to the summary bar plus majority race/ethnicity tags per unique subject during playlist face scans. If the download or load fails, the option is automatically unchecked and the error is reported in the status bar while detection continues.
- **Automated playlist-wide unique-subject scanning (`Tools > Scan Playlist for Faces` & `View > Auto-Scan Added Videos for Faces`):**
  - Samples frames across every video in the playlist via `ffmpeg` (using `ArgumentList`, without disturbing live playback), aligns each detected face from SCRFD 5-point landmarks, extracts 512-d ArcFace identity embeddings (`w600k_r50.onnx`), and clusters appearances across scene cuts into unique human subjects (`Subject 1`, `Subject 2`, ...) while preventing faces visible in the same frame from collapsing together.
  - Classifies each unique subject with whichever attribute modules are enabled (**Estimate Age and Gender** and/or **Estimate Race / Ethnicity**), aggregating median age, age range, majority gender, majority race/ethnicity, appearance counts, and first/last seen timestamps.
  - Writes indexable, searchable metadata tags (`face_subjects_count`, `face_subjects_summary`, `face_ages`, `face_genders`, `face_races`, `face_subject_1..N`, `face_scan_modules`, `face_scan_hash`) to the playlist entry, per-volume SQLite cache (`MediaCache`), `playlist.db`, and exported JSON playlists. Filter immediately in the playlist bar using `subject:`, `subjects:`, `people:`, `age:` (supports exact values, ranges like `age:25-40`, and comparators like `age:>=30`), `gender:` (exact token matching so `gender:male` never matches `Female`), `race:` / `ethnicity:`, or compound multi-tag queries (`gender:female race:east asian age:25-40`).
  - **Automatic skip via saved scan hash (`face_scan_hash`):** Each scanned video records a SHA-256 hash combining its file identity (path, byte size, UTC last-modified timestamp), scanner version, and enabled module signature (including videos with zero faces). Subsequent manual or automatic (`View > Auto-Scan Added Videos for Faces`) scans compare the saved hash in memory and SQLite disk cache and skip unchanged videos immediately without invoking `ffmpeg` or loading ONNX models; a video is only re-scanned if the file changes on disk or you enable a different set of face-analysis modules.
- **Local execution:** All ONNX Runtime inference runs locally on the CPU; no video frames or metadata leave your machine.
- **Model downloads, sizes, and SHA-256 verification:**
  - Enabling **Enable Face Detection** or running **Scan Playlist for Faces** for the first time downloads InsightFace's `buffalo_l.zip` archive (**~288 MB**) from InsightFace GitHub Releases and extracts `det_10g.onnx`, `genderage.onnx`, and `w600k_r50.onnx` once so enabling additional modules or running playlist scans later does not re-download the archive (`genderage.onnx` and `w600k_r50.onnx` are only loaded into memory when their corresponding feature is active).
  - Enabling **Estimate Race / Ethnicity** downloads the standalone FairFace model `fairface_ethnicity.onnx` (**~81 MB**, `85,160,429` bytes) from `yakhyo/fairface-onnx`.
  - Every extracted or downloaded model is verified against a hardcoded SHA-256 digest before moving atomically into `%LocalAppData%\MediaPlayer\Models\`.
- **Accuracy and bias:** Age, gender, and race/ethnicity outputs are automated neural-network predictions with known error rates and demographic bias. They are never computed or displayed unless you explicitly turn on the corresponding switch.
- **Model license terms:** Third-party model licenses apply separately from this repository's MIT license:
  - **InsightFace `buffalo_l` (`det_10g.onnx`, `w600k_r50.onnx`, `genderage.onnx`):** Distributed for **non-commercial research purposes only** (see https://github.com/deepinsight/insightface).
  - **FairFace (`fairface_ethnicity.onnx`):** Neither upstream repository (https://github.com/joojs/fairface nor https://github.com/yakhyo/fairface-onnx) publishes a license. Under default copyright law, that means no explicit license grant exists—evaluate legal suitability before commercial use or redistribution.

## Security

See [SECURITY.md](SECURITY.md) for vulnerability reporting instructions and a summary of the safeguards implemented for playlist parsing, path validation, `ffmpeg`/`ffprobe` invocation, SHA-256-pinned model downloads, and single-instance IPC.

## Development Approach

The repository owner designs, specifies, reviews, and verifies the application and directs AI coding agents through implementation using the engineering conventions and invariants in [AGENTS.md](AGENTS.md). Every change is validated against strict compiler/analyzer settings (`TreatWarningsAsErrors`), 177 xUnit test methods (256 test cases), CI dependency vulnerability auditing, and manual live testing on Windows.

## License

This project is licensed under the [MIT License](LICENSE).

Self-contained releases include [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) with full attribution and license texts for bundled dependencies, including:
- **LibVLC** and **LibVLCSharp** — LGPL-2.1-or-later
- **SQLitePCLRaw** — Apache-2.0 (bundling **SQLite**, Public Domain)
- **.NET Runtime**, **ONNX Runtime**, **Microsoft.Data.Sqlite**, **FFMpegCore**, and **Newtonsoft.Json** — MIT
