# Architecture

Media Player is a Windows desktop WinForms application (`src/MediaPlayer`, assembly `MediaPlayer.exe`, root namespace `MediaPlayer`) accompanied by an xUnit test suite (`tests/MediaPlayer.Tests`). This document describes the codebase structure and the invariants that keep playback, threading, and persistence safe.

## Repository Layout

```text
MediaPlayer.sln
Directory.Build.props       Shared compiler, analyzer, and product settings
Directory.Packages.props    Central NuGet package version pinning
src/MediaPlayer/
  App/                      Entry point, exception handling, AppPaths, single-instance pipe, logging, settings, constants
  Assets/                   Multi-resolution embedded AppIcon.ico
  UI/                       MainForm (partial class split by concern), PlaylistListView, ManageFaceSubjectsForm, DatabaseViewerForm, theming, dialogs, vector icons
  Playback/                 Pure playback helpers: navigation/shuffle, seek gating, LibVLC options
  Playlist/                 Column specs, column layout, multi-level sort stack, path index, M3U/XSPF/JSON I/O, SQLite store (including FaceSubjects / VideoFaceSubjects)
  Library/                  Folder scanning, ffprobe/ffmpeg runner (Display Matrix rotation, anamorphic SAR, HDR10 PQ tone-mapping, adaptive scene-change sampling), metadata parser, per-volume SQLite cache, thumbnails, path validation
  Infrastructure/           BackgroundWorkCoordinator (serialized cancellable work queue) and ThrottledProgress
  FaceAnalysis/             Fail-closed SHA-256 model manager, YuNet (MIT) + SCRFD fallback detectors, reference preprocessing (`FacePreprocessor`), 5-point ArcFace/FairFace alignment, quality scoring (`FaceQualityScorer`), shot-aware ByteTrack tracklets (`FaceTrackletBuilder`), average-linkage agglomerative clustering, calibrated attribute aggregation (`FaceAttributeAggregator`), versioned label sets (`FaceModelLabelSet`), batched ONNX inference, partial content-hash playlist scanner, overlay window
tests/MediaPlayer.Tests/    Unit, integration, database, migration, folder ACL, UI/a11y, real-model ONNX E2E, and smoke tests
tools/                      Icon generator (New-AppIcon.ps1), changelog release-notes builder (Get-ReleaseNotes.ps1), and FaceEval benchmark harness (tools/FaceEval/)
docs/                       Architecture, accessibility, face-analysis evaluation report, ADR decision log, manual testing record, and screenshots
```

`MainForm` is organized into partial files by responsibility (`Playback`, `Playlist`, `PlaylistColumns`, `Thumbnails`, `BackgroundWork`, `Settings`, `VlcEngine`, `MediaOptions`, `FaceAnalysis`, `Help`, `Icons`, and `Misc`). Logic that does not require WinForms lives in standalone types so it can be unit-tested directly.

## Startup and Shutdown

1. `Program.Main` (`App/Main.cs`) initializes rotating logs under `%LocalAppData%\MediaPlayer\Logs` and registers UI-thread, `AppDomain`, and unobserved-task exception handlers.
2. It acquires the per-user mutex `Local\MediaPlayer_{SID}` (suffixed with a hash of `MEDIAPLAYER_DATA_DIR` when a custom data directory is configured so isolated profiles never collide with a desktop instance). If another instance already holds it, command-line paths are forwarded over a user-restricted named pipe (`SingleInstanceChannel`, `PipeOptions.CurrentUserOnly`) and the secondary process exits.
3. `MainForm.InitializeAsync` loads `settings.json`, initializes LibVLC, builds the UI, restores saved window/splitter/column/sort preferences, opens the SQLite stores off the UI thread, and processes any startup or forwarded paths.
4. On exit, `OnFormClosing`:
   - persists settings synchronously;
   - cancels queued/active background tasks;
   - drains and disposes face-analysis resources before touching LibVLC;
   - stops and disposes LibVLC on a worker thread with a 3-second bound so a blocked native call cannot hang exit;
   - disposes GDI/WinForms components (`ToolTip`, scaled fonts, timers, `ImageList`, synchronization primitives).

## Threading Rules

- **UI thread only for controls.** Marshal all UI interactions through `UiHelpers.SafeInvoke` or `RunOnUiThreadAsync`.
- **LibVLC callbacks never re-enter LibVLC.** Callbacks such as `EndReached` and `EncounteredError` execute on LibVLC threads and only post work to the UI thread.
- **Playback commands are serialized.** Play, pause, stop, next, previous, rotation/normalization reloads, and seeks route through `RunPlaybackActionAsync` (`_playbackSemaphore`).
- **Playlist state is guarded by `_stateLock`.** `_playlist`, `_currentIndex`, `_playerState`, shuffle state, `_playlistPathIndex`, and `_sortStack` are read and mutated under `_stateLock`. Never hold `_stateLock` across an `await` or UI call.
- **Background jobs are serialized.** Media scans, thumbnail generation, cache maintenance, and playlist face scans run through `BackgroundWorkCoordinator`. Child `ffmpeg` and `ffprobe` processes invoke executables via `ProcessStartInfo.ArgumentList` (preventing quoting/injection bugs) and are killed by PID on timeout, cancellation, or shutdown.

## Playlist Model

- `_playlist` is the canonical play order. Multi-key sorting (`PlaylistSortStack.Apply`) stably reorders `_playlist` itself, keeping visible order and next/previous order identical without using `ListViewItemSorter`.
- `PlaylistPathIndex` provides O(1) path-to-index lookup and is rebuilt whenever `_playlist` is reordered.
- Scan metadata (`MediaProbeParser`) extracts video/audio stream properties, container and stream-tag durations (including Matroska 9-digit nanosecond `DURATION` tags), and container/stream tags (`title`, `artist`, `album`, `genre`, `comment`, plus all custom tags).
- Scan UI updates coalesce row refreshes and stream batches to the `ListView` with a generation counter that drops stale refreshes.
- `PlaylistColumns` defines column specs (including `Face Subjects`, `Unique Subjects`, and `Face Scan Hash`) and single- or multi-clause `tag:value` filtering (including `subject:`, `age:` ranges/comparators, `gender:`, `race:`/`ethnicity:`, `uncertain`, `include:uncertain`, and legacy label aliases); `PlaylistColumnLayout` manages display order and hidden columns by stable key.
- `PlaylistFiles` imports/exports M3U/M3U8, XSPF (with DTDs prohibited), and JSON with 16 MB / 100,000-entry limits and atomic temp-file writes.

## Persistence

All per-user paths are centralized in `AppPaths` (`%LocalAppData%\MediaPlayer\`, overridable via `MEDIAPLAYER_DATA_DIR`):

| Store | Format | Notes |
|---|---|---|
| `settings.json` | JSON (`System.Text.Json`) | Debounced async saves plus synchronous close save; gate-serialized with monotonic snapshot counters and atomic temp-file swap. |
| `playlist.db` | SQLite (WAL) | Index of scanned playlist entries (including indexed `FaceScanHash`, `FaceSubjectsSummary`, and `Metadata` JSON) plus `FaceSubjects` and `VideoFaceSubjects` tables persisting user renames and merges across re-scans; legacy schemas upgrade automatically and corrupt files are quarantined and recreated. |
| `DiskCache\{volume}_cache.db` | SQLite (WAL locally, TRUNCATE on network paths) | Per-volume `ffprobe`, directory-sentinel, and face-scan metadata cache (`face_scan_hash` and `face_*` tags); face-scan cache keys use partial content SHA-256 (`FileHash`, first/middle/last 64 KB + length) so touching or moving unchanged files avoids re-scanning while content edits invalidate immediately. Corrupt files are quarantined and recreated automatically. |
| `thumbnails\` | PNG files | Keyed by SHA-256 of path and last-write timestamp; written to `.partial.png` before atomic move; LRU-pruned at 2 GB. |
| `Models\` | ONNX files | Optional face-detection, recognition, and attribute models (`face_detection_yunet_2023mar.onnx`, `det_10g.onnx`, `w600k_r50.onnx`, `genderage.onnx`, and `fairface_ethnicity.onnx`), verified fail-closed by SHA-256 before atomic move. |
| `FaceAnalysisSnapshots\` | Temporary PNGs / JPEGs | Per-frame snapshots while live face detection is active and per-video `scan_*` frame batches during playlist face scans; deleted immediately after analysis and swept on startup. |

## Theming and Icons

- `ThemeManager` provides five palettes (`ThemeColors`) and WCAG contrast helpers (`ReadableOn`, `EnsureContrast`).
- `ThemedToolStripRenderer` themes menus, context menus, and status strips.
- `WindowTheming` applies DWM dark/light title bars (and exact caption/text colors on Windows 11) and Explorer dark/light scrollbars and headers.
- `IconRenderer` draws every icon procedurally on a 24-unit vector grid snapped to whole pixels at the target DPI size; `TransportButton` paints flat buttons with hover, press, keyboard focus rings, primary accent circle, and active-mode indicators.

## Testing

`InternalsVisibleTo("MediaPlayer.Tests")` exposes internal types to `tests/MediaPlayer.Tests`.
- WinForms control tests run on an STA thread via `StaTestHelper` and isolate `AppPaths` via `AppPaths.OverrideDataDirectoryForTests` so no test touches the real user profile.
- Disk-cache tests use isolated temp databases (`PersistentDiskDatabase.CreateIsolatedForTests`) under the non-parallel `DiskDatabase` xUnit collection.
- Smoke tests (`Category=Smoke`) verify isolated in-process `MainForm` construction and `IsReady` startup, plus launching the built `MediaPlayer.exe` under `MEDIAPLAYER_DATA_DIR` and verifying it reaches `MainForm ready`, creates `playlist.db`, and shuts down cleanly with exit code `0`.
