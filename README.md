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
- **Optional — FFmpeg on `PATH`:** Stream metadata (duration, resolution, codecs, frame rate, embedded tags), video thumbnails, and adaptive frame sampling for playlist face scans use `ffprobe` and `ffmpeg` on `PATH` (for example, `winget install Gyan.FFmpeg`). **If FFmpeg is not installed**, playback, playlist management, filename/extension filtering, themes, and keyboard controls continue to work normally while metadata columns and thumbnail previews remain empty; Media Player shows a single dismissible banner explaining how to install FFmpeg.

## Install

1. Download `MediaPlayer-1.2.0-win-x64.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/mkduncan/Media-Player/releases) (substitute the version number for newer releases).
2. Verify the archive checksum in PowerShell:

   ```powershell
   $actual = (Get-FileHash .\MediaPlayer-1.2.0-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()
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
- Metadata columns extracted via `ffprobe`: display name, duration, resolution, audio presence, video/audio codecs, **Face Subjects**, and optional extended columns (`View > Show All Metadata Columns`: container format, frame rate, bitrate, file size, unique subject counts, saved face-scan hashes, embedded tags such as `title`, `artist`, `album`, `genre`, `comment`, and custom tags).
- Show, hide, drag-reorder, and multi-level sort columns (up to 3 sort keys). The visible order is always the play order.
- Real-time filtering (`Ctrl+F`) by selected field or `tag:value` syntax — including compound queries and calibrated face-subject filters (for example `codec:h264`, `ext:mkv`, `res:1920`, `gender:female`, `age:25-40`, `race:southeast asian`, `uncertain`, `include:uncertain race:latino`, or `gender:female race:east asian age:25-40`).
- **Details**, **Thumbnails**, and **Hidden** playlist views (`View > Playlist View`), with background thumbnail generation and an LRU-bounded 2 GB on-disk cache.
- Built-in **Database Viewer** (`Tools > Database Viewer...`) with full metadata search (including indexed face-subject tags) and CSV export.

### Desktop Integration and Polish
- Single instance per Windows user: opening files from Explorer or "Open with" forwards them to the running window over a current-user named pipe.
- Five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**) checked against WCAG contrast targets, with matching Windows title bars, menus, scroll bars, headers, WCAG-visible flat input borders, and DPI-crisp procedural vector icons.
- Persistent window geometry, splitter position, theme, volume, playback preferences, filter, column layout, and multi-column sort order.
- Keyboard-accessible controls with accessible names (see [docs/accessibility.md](docs/accessibility.md)) and automatic recovery from corrupt SQLite cache or playlist databases.
- Optional on-device face analysis (off by default): MIT-licensed OpenCV YuNet live face detection and tracking, plus automated playlist-wide unique-subject scanning with shot-aware tracklets, agglomerative clustering, persistent subject management (**Tools > Manage Face Subjects...**), calibrated age/gender/race estimation with honest `"uncertain"` abstention, and one-click **Tools > Clear Face Data...** (see [Face Analysis](#face-analysis) and [Privacy and Legal](#privacy-and-legal)).

## Screenshots

### Playlist Face Subjects Column (Calibrated Age Ranges, Confidences & Grouping)
![Playlist Face Subjects column displaying unique subjects, calibrated age ranges, and confidences across multi-shot clips](docs/images/face-subjects.png)

### Thumbnail View and Metadata Filtering (`codec:h264`)
![Thumbnail view showing generated video thumbnails filtered by codec:h264](docs/images/thumbnails-filter.png)

### Light Theme and Library Metadata
![Media Player in Light theme showing themed title bar, crisp input borders, metadata columns, and live playback](docs/images/light-theme.png)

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

# Run the full test suite (233 test methods / 312 test cases, 0 skipped)
dotnet test MediaPlayer.sln

# Run unit/UI/database tests only when optional ONNX models are not cached locally
dotnet test MediaPlayer.sln --filter "Category!=FaceModels"

# Run the application
dotnet run --project src/MediaPlayer

# Publish a self-contained single-file win-x64 build to artifacts/publish/win-x64/
dotnet publish src/MediaPlayer -c Release -p:PublishProfile=win-x64
```

The build enforces warnings as errors, central package management with transitive pinning (`Directory.Packages.props`), code-style analyzers (`.editorconfig`), checked arithmetic (`CheckForOverflowUnderflow`), deterministic builds, single-file hazard analysis, and NuGet vulnerability auditing at all severities. See [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines, [docs/architecture.md](docs/architecture.md) for a technical overview, [docs/accessibility.md](docs/accessibility.md) for accessibility checks, and [docs/manual-testing.md](docs/manual-testing.md) for recorded clean-profile verification on Windows.

## Data Storage and Cache Management

All user data is stored per Windows user under `%LocalAppData%\MediaPlayer\` (which can be overridden with the `MEDIAPLAYER_DATA_DIR` environment variable):

| Path | Contents |
|---|---|
| `settings.json` | Window layout, theme, column order, sort stack, and playback preferences |
| `playlist.db` | SQLite index of scanned playlist entries, indexed face-scan hashes/summaries, and `FaceSubjects` / `VideoFaceSubjects` tables storing subject names, merges, and representative embeddings |
| `DiskCache\*_cache.db` | Per-volume media probe, directory scan, and face-scan metadata cache (SQLite) |
| `thumbnails\` | Cached PNG thumbnails, LRU-capped at 2 GB |
| `Models\` | Optional face-analysis ONNX models (`face_detection_yunet_2023mar.onnx`, and on demand `w600k_r50.onnx`, `genderage.onnx`, `det_10g.onnx`, `fairface_ethnicity.onnx`), downloaded only when enabled |
| `FaceAnalysisSnapshots\` | Temporary frame snapshots and playlist scan frame batches; deleted immediately after analysis and swept on startup |
| `Logs\` | Rotating application logs (**Help > Open Log Folder**) |

Use **Tools > Clean Cache...** to prune missing entries or delete scan caches and thumbnails (keeping settings and models). Use **Tools > Clear Face Data...** to permanently erase all stored face subjects, custom names, embeddings, `face_*` metadata tags, and temporary snapshots in one action without touching your video files or playlists. Corrupt SQLite database files are quarantined automatically (`.corrupt.<timestamp>`) and recreated. Deleting `%LocalAppData%\MediaPlayer\` resets the application completely.

## Face Analysis

All face-analysis features are **off by default**, and no model files are downloaded unless you explicitly enable them in the **View** menu or run **Tools > Scan Playlist for Faces**. Every switch is independent:

- **Live detection and tracking (`View > Enable Face Detection`):** Uses OpenCV Zoo's MIT-licensed **YuNet** detector (`face_detection_yunet_2023mar.onnx`, **~233 KB**, single-pass `9.87 FPS` on CPU; falls back automatically to cached SCRFD `det_10g.onnx` offline) with cross-frame tracking to draw tracked face bounding boxes (**View > Show Face Bounding Boxes**) and show a live tracked-face count (`1 face tracked`, `2 faces tracked`).
- **Optional age and gender estimation (`View > Estimate Age and Gender`, off by default):** Combines calibrated FairFace age/gender heads with InsightFace `genderage.onnx` via a temperature-scaled log-linear gender ensemble (`0.72` FairFace + `0.28` `genderage.onnx`) and FairFace 9-bucket age estimation reported as weighted median + IQR range (with `genderage.onnx` fallback).
- **Optional race/ethnicity classification (`View > Estimate Race / Ethnicity`, off by default):** Evaluates FairFace's 7-class race/ethnicity head (`White`, `Black`, `Latino/Hispanic`, `East Asian`, `Southeast Asian`, `Indian`, `Middle Eastern`) from 5-point similarity-aligned `224×224` face chips (`zoom = 1.15`). Race output is strictly gated on this toggle.
- **Automated playlist-wide unique-subject scanning (`Tools > Scan Playlist for Faces` & `View > Auto-Scan Added Videos for Faces`):**
  - Normalizes video geometry and color spaces during `ffmpeg` frame extraction (Display Matrix rotation, anamorphic SAR, cinema letterbox matte stripping, HDR10 PQ tone-mapping via `zscale + tonemap=hable`, and full-range YUV), selects key frames adaptively across scene cuts (`AdaptiveFrameSelector`), and detects small/distant faces with `2×2` overlapping YuNet tiling.
  - Scores every face with `FaceQualityScorer` (confidence, Laplacian focus variance, face size, landmark pose, exposure, occlusion), builds shot-aware ByteTrack-style tracklets (`FaceTrackletBuilder`), extracts batched 512-d ArcFace embeddings (`w600k_r50.onnx`), and clusters tracklets across shots via average-linkage agglomerative clustering with same-frame cannot-link constraints.
  - Aggregates subject attributes with quality-weighted mean log-probability pooling and **honest abstention**: predictions below calibrated posterior thresholds (`Race < 0.50`, `Gender < 0.70`, `Age < 0.45`) emit `"uncertain"` instead of guessing.
  - **Subject Manager (`Tools > Manage Face Subjects...`):** Inspect, rename, and merge subjects stored in `playlist.db`. Subjects remain **scoped to one video by default** (`View > Link Face Subjects Across Videos` is off by default); custom names and merges survive re-scans.
  - **Searchable metadata & filter syntax:** Writes `face_subjects_count`, `face_subjects_summary`, `face_ages`, `face_age_ranges`, `face_genders`, `face_races`, `face_uncertain`, `face_subject_1..N`, `face_scan_modules`, `face_label_set_version`, and `face_scan_hash` across `MediaCache`, `playlist.db`, and JSON playlists. Search queries match confident predictions by default (`subject:`, `age:25-40`, `age:>=30`, `gender:female`, `race:southeast asian`, or legacy aliases `SE Asian` / `Latino/Hispanic`); query abstained subjects explicitly with `uncertain`, `gender:uncertain`, `race:uncertain`, `age:uncertain`, or widen a query with `include:uncertain`.
  - **Fast partial content hash (`face_scan_hash`):** Hashes file byte length plus the first, middle, and last 64 KB chunks (plus scanner version, enabled modules, and pinned model/label-set versions) so moving, renaming, or touching unchanged videos skips re-scanning immediately while content edits invalidate automatically.

### Measured Accuracy & Performance (`tools/FaceEval`)

Evaluated on held-out **CC-BY-4.0** `HuggingFaceM4/FairFace` validation splits (`test_125`, `n = 700`, disjoint from the `calibration_125` tuning split), `70` multi-scale detection scenes (`150` faces + `10` negative scenes), and `4` multi-shot grouping clips on Windows 10 x64 (`CPUExecutionProvider`):

| Benchmark | `v1.1.0` Baseline | `v1.2.0` Final | Notes |
| --- | ---: | ---: | --- |
| Detection F1 (`IoU >= 0.50`, 10 neg = 0 FP) | `80.0%` | **`85.1%`** | Small-face F1 `86.3% → 96.7%`; `2.87 FPS` tiled / `9.87 FPS` live |
| Race Top-1 / Selective Accuracy (`test_125`) | `64.3%` / — | **`71.0%`** / **`80.7%`** | `76.5%` coverage; 10-bin ECE `0.357 → 0.031` |
| Gender Top-1 / Selective Accuracy (`test_125`) | `84.6%` / — | **`94.8%`** / **`97.1%`** | `93.4%` coverage; ECE `0.154 → 0.010`; all 7 race groups `>= 91.2%` |
| Age Exact / ±1 Bucket / MAE (`test_125`) | `32.0%` / `75.9%` / `9.81 yr` | **`59.7%`** / **`97.0%`** / **`4.74 yr`** | ECE `0.680 → 0.033`; shown as median + IQR range |
| Subject Grouping (`Pred / True`, 4 clips) | `15 / 12` | **`13 / 12`** | `100.0%` Pairwise & BCubed F1; `5/5` geometry/HDR edge cases |
| Peak Working Set RAM | `946.2 MB` | **`631.0 MB`** | `-315 MB (-33%)`; CPU-only (`CPUExecutionProvider`) |

Full confusion matrices, gender-by-race parity tables, calibration methodology, and reproduction commands are published in [docs/face-analysis.md](docs/face-analysis.md) and [docs/decision-log.md](docs/decision-log.md).

### Model Downloads, Verification, and Third-Party Model Licenses

- **Fail-closed SHA-256 verification:** Every downloaded or extracted model is verified against a hardcoded SHA-256 digest before moving atomically into `%LocalAppData%\MediaPlayer\Models\`. Unknown filenames and digest mismatches are rejected.
- **OpenCV Zoo YuNet (`face_detection_yunet_2023mar.onnx`, ~233 KB):** **MIT License** (https://github.com/opencv/opencv_zoo). Downloaded when **Enable Face Detection** or **Scan Playlist for Faces** is used.
- **InsightFace `buffalo_l` (`w600k_r50.onnx`, `genderage.onnx`, `det_10g.onnx` fallback, ~288 MB archive):** Distributed for **non-commercial research purposes only** (https://github.com/deepinsight/insightface). Downloaded only when **Scan Playlist for Faces** or **Estimate Age and Gender** is enabled.
- **FairFace (`fairface_ethnicity.onnx`, ~81 MB / `85,160,429` bytes):** Neither upstream repository (https://github.com/joojs/fairface nor https://github.com/yakhyo/fairface-onnx) publishes a software or model license; under default copyright law no explicit license grant exists—evaluate legal suitability before commercial use or redistribution.

## Privacy and Legal

- **Local-only processing:** All face detection, embedding extraction, clustering, and demographic estimation runs locally on your CPU via ONNX Runtime. Media Player never transmits video frames, face crops, embeddings, subject names, or metadata to any remote server. (Network traffic occurs only when you opt in to downloading a missing ONNX model from GitHub Releases.)
- **Opt-in and scoped by default:** Every face-analysis toggle (`Enable Face Detection`, `Estimate Age and Gender`, `Estimate Race / Ethnicity`, `Auto-Scan Added Videos for Faces`, and `Link Face Subjects Across Videos`) defaults to **off**. Even when playlist scanning is run, subjects remain scoped to individual videos unless you explicitly opt in to cross-video linking.
- **What is stored and how to delete it:** Scanned subject summaries, calibrated tags, custom names, merges, and 512-d representative embeddings are stored locally under `%LocalAppData%\MediaPlayer\` (`playlist.db` and `DiskCache\*_cache.db`); temporary frame batches under `FaceAnalysisSnapshots\` are deleted immediately after each video finishes. Use **Tools > Clear Face Data...** to permanently erase all stored face subjects, embeddings, links, metadata tags, and snapshots in one click (without affecting your video files or playlists).
- **Legal and regulatory compliance (user responsibility):** Automated biometric identifiers (face embeddings) and demographic inference (age, gender, race/ethnicity) are regulated or prohibited in certain jurisdictions and contexts—including **Article 5(1)(g) of the EU AI Act** (which restricts biometric categorization systems inferring sensitive traits such as race or ethnicity in covered use cases) and the **Illinois Biometric Information Privacy Act (BIPA)** (which governs collection, retention, written notice, and informed consent for faceprints/biometric identifiers). Media Player provides these optional capabilities strictly as local, opt-in desktop tools; **you are solely responsible** for determining whether enabling face recognition or demographic estimation is lawful in your jurisdiction and for obtaining any required notice or consent before scanning footage containing identifiable people.

## Security

See [SECURITY.md](SECURITY.md) for private vulnerability reporting ([GitHub Security Advisories](https://github.com/mkduncan/Media-Player/security/advisories/new)) and a summary of safeguards implemented for playlist parsing, path validation, `ffmpeg`/`ffprobe` invocation, fail-closed SHA-256 model downloads, pinned CI actions, and single-instance IPC.

## Development Approach

The repository owner designs, specifies, reviews, and verifies the application and directs AI coding agents through implementation using the engineering conventions and invariants in [AGENTS.md](AGENTS.md). Every change is validated against strict compiler/analyzer settings (`TreatWarningsAsErrors`), 233 xUnit test methods (312 test cases, 0 skipped), reproducible `FaceEval` accuracy floor checks, CI dependency vulnerability auditing, and clean-profile manual testing on Windows.

## License

This project is licensed under the [MIT License](LICENSE).

Self-contained releases include [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) with full attribution and license texts for bundled dependencies, including:
- **LibVLC** and **LibVLCSharp** — LGPL-2.1-or-later
- **SQLitePCLRaw** — Apache-2.0 (bundling **SQLite**, Public Domain)
- **.NET Runtime**, **ONNX Runtime**, **Microsoft.Data.Sqlite**, **FFMpegCore**, and **Newtonsoft.Json** — MIT
