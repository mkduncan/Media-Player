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
  Playback/                 IPlaybackBackend seam (LibVlcPlaybackBackend with UI-thread in-memory PrintWindow capture and black-frame detection), navigation/shuffle, PlayNextQueue, BookmarkChapterExporter, ClipExporter (FFmpeg A-B stream-copy and exact-start clip export with first-frame verification; the list of the Save Clip dialog is saved clip by clip), ClipJoiner (or as one file, ADR-009), CopiedStreams (covers and text subtitles in copies of a file), ExactFrame (FFmpeg reference frames for paused jumps), seek gating, LibVLC options
  Playlist/                 Column specs, column layout, multi-level sort stack, PlaylistUndoHistory (bounded undo/redo), path index, M3U/XSPF/JSON I/O (local-only path validation), SQLite store (`user_version = 11`, PlaybackPositions, WatchHistory, OwnOrder, Bookmarks, and MediaTrackPreferences with `ContentFingerprint`, DPAPI FaceSubjects / structured VideoFaceSubjects)
  Library/                  Folder scanning, FfmpegBinaryResolver (explicit PATH lookup), ffprobe/ffmpeg runner (Display Matrix rotation, anamorphic SAR, HDR10 PQ tone-mapping, duration-scaled burst & adaptive sampling), metadata parser, per-volume SQLite cache, thumbnails, path validation, watched folders (`WatchedFolderService` reports that a folder may have changed; `WatchedFolderContents` reads it; `WatchedFolderMemory` knows what the user removed)
  Infrastructure/           BackgroundWorkCoordinator (serialized cancellable work queue with atomic same-kind cancel drain), ThrottledProgress, DriveEjectNotice, WindowsMediaControls (the window's entry in Windows' media controls), and AssistiveTechnology (whether a screen reader runs, and how long Windows wants messages to stay)
  FaceAnalysis/             Fail-closed SHA-256 model manager (MIT YuNet + Apache-2.0 SFace defaults pinned by commit SHA), reference preprocessing (`FacePreprocessor`), 5-point ArcFace/SFace/FairFace alignment, fixed-112×112 area-averaged quality scoring (`FaceQualityScorer`), adaptive-gap shot detection and two-stage tracklets (`FaceTrackletBuilder`), quality-gated average-linkage clustering with weighted 10th-percentile anti-chaining guard, calibrated attribute aggregation & pooled-CDF central-80% age ranges (`FaceAttributeAggregator`), versioned label sets (`FaceModelLabelSet`), batched ONNX inference, partial content-hash playlist scanner, overlay window
tests/MediaPlayer.Tests/    Unit, integration, database, migration, folder ACL, UI/a11y, real-model ONNX E2E, and smoke tests
tools/                      Icon generator (New-AppIcon.ps1), changelog release-notes builder (Get-ReleaseNotes.ps1), and FaceEval benchmark harness (tools/FaceEval/)
docs/                       Architecture, accessibility, face-analysis evaluation report, ADR decision log, manual testing record, and screenshots
```

`MainForm` is organized into partial files by responsibility (`Playback`, `PlaybackTools`, `ExactFrame`, `VideoMouse`, `Fullscreen`, `MediaControls`, `StopAfter`, `SoundDevice`, `ContinueWatching`, `Playlist`, `PlaylistColumns`, `OwnOrder`, `WatchHistory`, `WatchedFolders`, `Thumbnails`, `BackgroundWork`, `Settings`, `VlcEngine`, `MediaOptions`, `FaceAnalysis`, `Help`, `Icons`, and `Misc`). Logic that does not require WinForms lives in standalone types so it can be unit-tested directly.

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
- **Playback commands are serialized.** Play, pause, stop, next, previous, rotation/normalization reloads, and seeks (including slider drag updates) route through `RunPlaybackActionAsync` / `_playbackSemaphore` over `IPlaybackBackend`.
- **Playlist state is guarded by `_stateLock`.** `_playlist`, `_currentIndex`, `_playerState`, shuffle state, `_playlistPathIndex`, and `_sortStack` are read and mutated under `_stateLock`. Never hold `_stateLock` across an `await` or UI call.
- **Background jobs are serialized.** Recursive folder enumeration (including drag-and-drop and Explorer forwarded folders, `BackgroundWorkKind.MediaScan`), `ffprobe` metadata probing, batch thumbnail generation (`BackgroundWorkKind.ThumbnailGeneration`), cache maintenance (`BackgroundWorkKind.CacheCleanup`), and playlist face scans (`BackgroundWorkKind.FaceScan`) run through `BackgroundWorkCoordinator` (cancelling a work kind atomically drains matching queued items and cancels the active token; folder/file additions queue without cancelling active `MediaScan` jobs). On-scroll reloads of evicted visible thumbnails run directly through per-path deduplicated `ThumbnailCache` so scrolling remains responsive without racing `.partial.png` temp files. Child `ffmpeg` and `ffprobe` executables are resolved once from absolute local `PATH` entries via `FfmpegBinaryResolver` (ignoring the working directory and `ffmpeg.config.json`), invoked via `ProcessStartInfo.ArgumentList`, and killed by process tree on timeout, cancellation, or shutdown.

## Jumps While Paused

LibVLC 3 stops up to five frames before the time of a seek and, while it stays paused, reports a time that is wrong for good.

- **The program keeps the clock.** Every seek goes through `SeekToTime` or `SeekToFraction`, which hold the requested time until playback goes on. `GetPlaybackTimeMs` returns that time, so relative seeks, bookmarks, A–B marks and saved positions start from it.
- **The picture is compared, not trusted.** After an exact jump `SearchExactFrameAsync` reads the frames around the target with FFmpeg, takes a 256-pixel snapshot of what VLC shows, and steps forward until both are the same frame. `next_frame` sometimes passes a frame without showing it; then VLC seeks again a little earlier. Each step takes the playback lock for itself, so any other command goes first and ends the search.
- **A step while paused spoils VLC's timing.** After `next_frame`, playback goes on about a second too late, and later seeks while paused show no subtitle. So `TogglePlayPauseAsync` seeks to the shown time once more after it has started playback, and the backend lets VLC play for a moment before such a seek when a subtitle track is on (`RepairTimingBeforeSeek`).
- **Stepping back is a jump.** VLC has no step backwards. `StepFrameBackAsync` looks up the time of the frame before in FFmpeg's list and jumps there.
- **Snapshots need the colour filter off.** With VLC's `adjust` filter on the graphics card a snapshot is garbled although the screen is right. `SwitchColorsOffForCapture` turns the filter off while a picture is taken.
- **Rotation and mirrored display matrices are engine settings.** The video output reads `video-filter=transform` from the player, not from the media, and LibVLC 3.0.24's MP4 demuxer drops reflection signs from `tkhd` display matrices while applying its display orientation after the transform filter. `TryPlayIndexAsync` reads the matrix from MP4/MOV/M4V/3GP files itself (`Mp4DisplayMatrix`, on another thread, up to 3 s) in parallel with content fingerprinting; `VideoOrientationTransform.ComputeVlcFilter` solves `vlcApplied⁻¹ × userRotation × trueOrientation` across the dihedral group `D4`, restarts the LibVLC engine before `OpenAndPlay` only when the needed filter differs from `_runningVlcTransform`, and drives both `SaveStillFrameAsync` axis-swap handling (`SwapsAxes`) and `ExactFrameReferences` FFmpeg filters. User rotation changes restart the engine at the same place (`RestartEngineKeepingPlaceAsync`).

## What Was Seen

- **Three states come from two tables.** `WatchEntry` is half seen while `PlaybackPositions` has a place, otherwise seen or new by `WatchHistory.Seen`. So a video that is watched again is half seen, and a place that an older version saved counts.
- **`VideoFileInfo.Watch` is a copy for the list.** `MainForm.WatchHistory.cs` holds what the database knows about every video, and `RebuildPlaylistPathIndexLocked` gives each entry its part. While a video plays, its row changes, but the list is not sorted or filtered again.
- **A mark is undone by the rows it replaced,** except where a video was played since (`WatchHistory.UpdatedUtc` is no longer the time of the mark).

## Mouse, Full Screen, and Media Keys

- **The video view gets the mouse because VLC's window does not take it.** VLC puts a window of its own on `VideoView`. `LibVlcPlaybackBackend` sets `EnableMouseInput` and `EnableKeyInput` to `false` for each new player, which disables that window, so Windows gives mouse messages to the view below it. A message filter (`VideoMouseFilter`) sees the wheel and every movement, because in full screen a movement over the controls counts too.
- **The picture is never resized for the controls.** In full screen `_controlPanel` leaves the docking and lies above the lower edge of the picture, and `HideControlBar` only hides it. It stays while it has the keyboard focus, while a menu of the video is open, and whenever `AssistiveTechnology` says so.
- **A screen reader is recognized by what it tells Windows** (`SPI_GETSCREENREADER`), and Narrator, which does not, by its own state in the registry and its process. `UiaClientsAreListening` is true on every computer that was looked at, with and without a screen reader, so it cannot tell.
- **One path for media keys.** Windows delivers them through the window's `SystemMediaTransportControls`, called through hand-written COM interfaces, because `Directory.Build.props` leaves the .NET library for the whole Windows Runtime out of the program (`IncludeWindowsSDKRefFrameworkReferences`). `WM_APPCOMMAND` is not handled. Only without such an entry (the setting is off, or the interface is missing) are the key messages of the window itself used, so that no press counts twice.

## Playlist Model

- `_playlist` is the canonical play order. Multi-key sorting (`PlaylistSortStack.Apply`) stably reorders `_playlist` itself, keeping visible order and next/previous order identical without using `ListViewItemSorter`; when a playlist search filter is active, Next/Previous advance strictly through the visible filtered entries.
- `PlaylistPathIndex` provides O(1) path-to-index lookup and is rebuilt whenever `_playlist` is reordered.
- Scan metadata (`MediaProbeParser`) extracts video/audio stream properties, container and stream-tag durations (including Matroska 9-digit nanosecond `DURATION` tags), and container/stream tags (`title`, `artist`, `album`, `genre`, `comment`, plus all custom tags). Additions arriving while a scan is active are queued and processed automatically when the active scan finishes.
- Scan UI updates coalesce row refreshes and stream batches to the `ListView` with a generation counter that drops stale refreshes; thumbnails load visible rows first and reload evicted disk-cached rows on scroll.
- `PlaylistColumns` defines 21 default column specs (44 extended columns, including `Face Subjects`, `Unique Subjects`, and `Face Scan Hash`) and single- or multi-clause `tag:value` filtering (including `subject:`, `age:` ranges/comparators, `gender:`, `race:`/`ethnicity:`, `uncertain`, `include:uncertain`, and legacy label aliases); `PlaylistColumnLayout` manages display order and hidden columns by stable key.
- `PlaylistFiles` imports/exports M3U/M3U8, XSPF (with DTDs prohibited), and JSON (local drive-letter paths only, rejecting UNC/device/extended/`file://host` paths before filesystem calls; `face_*` metadata omitted from JSON export unless opted in) with 16 MB / 100,000-entry limits, truncation reporting, and atomic temp-file writes.

## Persistence

All per-user paths are centralized in `AppPaths` (`%LocalAppData%\MediaPlayer\`, overridable via `MEDIAPLAYER_DATA_DIR`):

| Store | Format | Notes |
|---|---|---|
| `settings.json` | JSON (`System.Text.Json`) | Debounced async saves plus synchronous close save; gate-serialized with monotonic snapshot counters and atomic temp-file swap. |
| `playlist.db` | SQLite (WAL, `PRAGMA user_version = 11`) | Persistent playlist state restored on startup and kept in sync on Add/Remove/Clear/Undo/Redo (`MediaFiles`, including indexed `FaceScanHash`, `FaceSubjectsSummary`, and `Metadata` JSON), `PlaybackPositions` (per-file resume timestamps, `v5+`, with indexed `ContentFingerprint` in `v7+`, upgraded to multi-sample `v2` fingerprints in `v8+`), `WatchHistory` (which videos were seen, and when they were last played, `v10+`, keyed like the others; a table of its own because versions before `1.21.0` delete the row in `PlaybackPositions` at the end of a video and write whole rows into `MediaFiles`, and leave a table that they do not know alone), `OwnOrder` (the order that the user gave the list, a place for each path, `v11+`; also a table of its own, so that `1.21.0` leaves it alone, with a trigger that lets a place follow its video when a path in `MediaFiles` changes), `Bookmarks` (per-file named bookmarks, `v6+`, with indexed `ContentFingerprint` in `v7+`, `v2` in `v8+` for move/rename reattachment; cleared with `PlaybackPositions` via **Tools > Clean Cache...**), `MediaTrackPreferences` (per-file audio/subtitle tracks and timing delays, `v9+`, keyed by path and `v2` `ContentFingerprint`), plus `FaceSubjects` (embeddings encrypted via Win32 `CryptProtectData` P/Invoke, with legacy `v1.0–v1.2` plaintext blobs re-encrypted and `VACUUM`ed automatically on `v4` upgrade) and structured `VideoFaceSubjects` tables persisting user renames, merges, and per-subject attribute columns across re-scans (preserved on Clear/Open Playlist; cleared only via **Tools > Clear Face Data...**); legacy schemas upgrade automatically and corrupt files (open-time or post-open codes 11/26) are quarantined and recreated with recovery of surviving bookmarks, resume positions, records of what was seen, the own order, and track preferences and a startup/runtime status notice. A recovery by a version before `1.21.0` leaves `WatchHistory` behind in the quarantined copy, and one by a version before `1.22.0` leaves `OwnOrder`. |
| `DiskCache\{volume}_cache.db` | SQLite (WAL locally, TRUNCATE on network paths) | Per-volume `ffprobe`, directory-sentinel, and face-scan metadata cache (`face_scan_hash` and `face_*` tags); face-scan cache keys use partial content SHA-256 (`FileHash`, first/middle/last 64 KB + length) so touching or moving unchanged files avoids re-scanning while content edits invalidate immediately. Corrupt files (open-time or post-open codes 11/26) are quarantined and recreated automatically with a status notice. |
| `thumbnails\` | PNG files | The upright picture without bars; **Playback > Rotation** is applied when it is shown. Keyed by SHA-256 of path and last-write timestamp; deduplicated per path via `SemaphoreSlim` with unique per-attempt `*.<guid>.partial.png` temp files before atomic move; LRU-pruned at 2 GB. On-demand seek-bar preview PNGs live under `thumbnails\seek\` keyed by path, modified time, and the time that the picture was made for: the nearest MP4 keyframe within 0.45 seconds, otherwise the middle of the half second (`SeekPreviewMath.ChoosePictureTimeMs`; 200 MB LRU cap, cleaned by **Tools > Clean Cache...**, extracted via at most one below-normal-priority FFmpeg process at a time in `SeekPreviewService` with fast MP4 keyframe index lookup in `Mp4KeyframeIndex`; without a near MP4 keyframe it decodes from the one before the place, with up to four threads and `-skip_frame noref`, and shown in the click-through `SeekPreviewForm`). |
| `Models\` | ONNX files | Optional face-detection, recognition, and attribute models (`face_detection_yunet_2023mar.onnx`, `face_recognition_sface_2021dec.onnx`, and on-demand `det_10g.onnx`, `w600k_r50.onnx`, `genderage.onnx`, `fairface_ethnicity.onnx`), verified fail-closed via uncached `VerifyModelFileStrict` before atomic move and inside every `FacialAnalyzer.Load*`, detector constructor, and `FaceEval` load. |
| `FaceAnalysisSnapshots\` | Temporary BMPs | Per-frame `scan_*` BMPs streamed one at a time during offline playlist face scans (`<= 1` live `Bitmap` in memory; live analysis captures on the UI thread strictly in memory via `PrintWindow` with black-frame detection and writes zero files here); each BMP is deleted immediately after processing and leftover folders are swept unconditionally on application startup. |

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
