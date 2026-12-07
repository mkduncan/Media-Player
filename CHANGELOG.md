# Changelog

All notable changes to Media Player are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/). The current version is defined in `Directory.Build.props`.

## [Unreleased]

## [1.3.0] - Unreleased

### Added
- **Permissive default face recognition (Apache-2.0 OpenCV SFace)**: added `face_recognition_sface_2021dec.onnx` (~37 MB, 128-d embeddings, pinned to immutable commit `48b10fa505aeb51fbd127fc60a5c660040e823b7` and SHA-256) as the default playlist-scan recognition model alongside commit-pinned MIT YuNet so default live detection and playlist face scans never require non-commercial InsightFace `buffalo_l` models.
- **First-use face-analysis consent notice**: prompts for explicit user confirmation summarizing local processing, DPAPI storage, erasure, model licences, and legal responsibilities before any ONNX model download or playlist face scan begins.
- **DPAPI encryption & structured subject persistence (`playlist.db` `user_version = 3`)**: encrypts stored face embeddings at rest for the current Windows user (`ProtectedData.Protect`, `DataProtectionScope.CurrentUser`) with legacy plaintext read compatibility, stores structured per-subject attributes in `VideoFaceSubjects`, restores the saved playlist at startup, and removes rows from `playlist.db` on Remove/Clear.
- **Playback seam, track selection, and keyboard-accessible menus**: introduced `IPlaybackBackend` / `LibVlcPlaybackBackend`, added **Playback > Subtitles** and **Playback > Audio Track** menus, added **View > Sort By**, **View > Columns**, **File > Clear Playlist...**, **File > Open File Location**, and **Tools > Rescan Playlist for Faces**, and upgraded the seek bar (`SeekTrackBar`) with keyboard/UIA seeking, 120 px minimum width, and formatted `"mm:ss / mm:ss"` accessible values.
- **Hardened evaluation harness (`tools/FaceEval`)**: pinned `HuggingFaceM4/FairFace` to commit `54d573cdb8b5af490ba8da9da2799628f6e5c496` with per-file SHA-256 verification and disjoint `--fast` CI split (`[700..839]`), added 95% Wilson and bootstrap confidence intervals, parameterized `--tune-align` and `--fit-fairface-template`, `--fit-grouping`, product-path `--grouping-real` with `UnmatchedDetections` tracking, strict floor validation failing on unknown/missing keys, warm multi-repetition median/min/max timing separating decode from inference, and nullable `"not applicable"` baseline ECE.
- **CodeQL & CI hardening**: added `.github/workflows/codeql.yml`, zero-skipped TRX verification, published single-file smoke test steps, coverage collection, release accuracy-floor gating, and SLSA build-provenance attestation (`actions/attest-build-provenance`).

### Changed
- **Whole-video burst sampling & adaptive shot boundaries**: scaled frame budgets with video duration (`ComputeTargetFrameBudget`), added fast keyframe seek-burst extraction covering `>= 95%` of duration on 30 s+ clips (`face_scan_coverage`), made `AdaptiveFrameSelector` thin uniformly across the entire clip, made `ShotBoundaryDetector` scale its time-gap limit to the sampling interval, and handled `TimeoutException` in extraction fallback.
- **Outlier-resistant clustering, pooled CDF age ranges, and fixed-scale quality scoring**: replaced the unweighted min-pair veto in `FaceSubjectClusterer` with quality-gated core clustering, a weighted 10th-percentile anti-chaining guard, and minimum subject evidence; aligned subject ordering to screen time descending then first appearance ascending; derived age ranges strictly from the pooled 9-bucket CDF (central 80% interval with probability-mass confidence); moved `FaceQualityScorer` to a fixed 112×112 aligned chip with 2×2 area averaging and dropped the low-quality attribute fallback so ineligible subjects emit `"uncertain"`.
- **Zero-disk in-memory live face analysis**: captured live video frames directly in memory via Win32 `PrintWindow` (writing zero files to `FaceAnalysisSnapshots\`), added EMA box smoothing, per-track sliding-window pooling, live quality gating, explicit `FaceLiveMinDetectionScore`, `"?"` uncertain overlay labels, and periodic live throughput logging.
- **Windows 10/11-only target & clean settings**: updated `TargetFramework` and `SupportedOSPlatformVersion` to `10.0.17763.0`, trimmed legacy Windows 7/8/8.1 entries from `app.manifest`, removed `FFMpegCore` (invoking `FfmpegBinaryResolver` directly), removed 4 unused face-detection settings, renamed audio normalization options honestly to **Volume normalizer** and **ReplayGain**, and removed committed real-person portraits from `tests/MediaPlayer.Tests/TestData/`.

### Fixed
- **Security & path validation**: rejected UNC (`\\server\share`, `//server/share`), `file://host`, device (`\\.\`), and extended (`\\?\`) paths in M3U/XSPF/JSON playlists before filesystem calls; validated media extensions before `File.Exists`; resolved `ffprobe.exe`/`ffmpeg.exe` explicitly from absolute local `PATH` entries only; bounded named-pipe line reads and isolated callback exceptions; enforced fail-closed `IsVerifiedModel` inside every `FacialAnalyzer.Load*` call; removed silent 192-d color-histogram fallback when no recognition model is loaded.
- **Real face-data erasure & re-scan identity**: upgraded **Tools > Clear Face Data...** with `PRAGMA secure_delete = ON`, `VACUUM`, `PRAGMA wal_checkpoint(TRUNCATE)`, deletion of quarantined `*.corrupt.*` database copies, and error propagation; swept `FaceAnalysisSnapshots\` unconditionally on startup; omitted `face_*` tags from JSON playlist export by default; prevented ordinal key reuse and `SampleCount` inflation on re-scans.
- **Playback, playlist, thumbnails, DB recovery & keyboard bugs**: made Next/Previous follow the active filtered view; queued playlist additions arriving during an active scan; moved recursive folder enumeration into `BackgroundWorkCoordinator` and fixed an atomic queue-drain race in `Cancel(kind)`; ensured LibVLC callbacks never call `IsPlaying` on native threads; serialized drag seeks through `_playbackSemaphore`; reloaded evicted visible thumbnails from disk on scroll; recovered from post-open SQLite code-11/26 corruption with a status notice; preserved arrow/typing keys inside focused `ComboBox`es and keyboard `WM_CONTEXTMENU` (`lParam == -1`); added ellipses to dialog menu items; reported `MaxEntries` truncation on playlist import and bounded export.

## [1.2.0] - 2026-12-06

### Added
- **MIT-licensed OpenCV YuNet face detector (`face_detection_yunet_2023mar.onnx`, ~233 KB)**: adopted YuNet as the primary detector with `2×2` overlapping small-face tiling for offline playlist scanning (`85.1%` F1, `87.3%` recall, `96.7%` small-face F1, `0` negative FPs) and single-pass `640×640` live playback detection (`9.87 FPS`), keeping `det_10g.onnx` as an automatic offline fallback ([docs/decision-log.md](docs/decision-log.md)).
- **Shot-aware subject tracking and persistent Subject Manager**: added `ShotBoundaryDetector`, two-stage ByteTrack-style within-shot tracklet association (`FaceTrackletBuilder`), average-linkage agglomerative cross-shot clustering with quality-weighted L2 embeddings, **Tools > Manage Face Subjects...** (rename and merge subjects persisted in `playlist.db` across re-scans), opt-in **View > Link Face Subjects Across Videos** (off by default; subjects stay scoped per video), and one-click **Tools > Clear Face Data...**.
- **Calibrated demographic estimation and honest abstention**: decoded all three FairFace heads (`race`, `gender`, 9-bucket `age`) via 5-point similarity alignment (`zoom = 1.15`), fitted temperature scaling on the disjoint calibration split, added a calibrated FairFace + `genderage.onnx` gender ensemble (`94.8%` top-1 / `97.1%` selective accuracy, ECE `0.010`), reported age as weighted median + IQR range (`59.7%` exact / `97.0%` ±1 bucket, MAE `4.74 yr`, ECE `0.033`), emitted `"uncertain"` below calibrated thresholds, and added versioned label sets (`FaceModelLabelSet`) with confident-by-default search (`uncertain`, `include:uncertain`, overlapping age ranges, and legacy aliases `SE Asian` / `Latino/Hispanic`).
- **Automated playlist-wide face-subject scanning**: added **Tools > Scan Playlist for Faces** (also in the playlist context menu) and opt-in **View > Auto-Scan Added Videos for Faces** (`FaceAnalysisAutoScanPlaylist`, off by default), writing indexable `face_*` tags across `MediaCache`, `playlist.db`, and JSON playlists with the sortable **Face Subjects** playlist column and compound tag filters.
- **Reproducible evaluation harness and CI accuracy floor**: added `tools/FaceEval` (`CC-BY-4.0` FairFace validation splits, multi-scale detection scenes, multi-shot grouping clips, and geometry/color-space edge cases), published measured before-and-after results in [docs/face-analysis.md](docs/face-analysis.md), and added CI accuracy floor checks (`tools/FaceEval/accuracy-floor.json`) plus SHA-256-cached real-model tests.
- **Dependabot configuration**: added `.github/dependabot.yml` for weekly GitHub Actions and NuGet dependency updates.

### Changed
- **Fast partial content hashing for scan caching**: replaced path+mtime hashing with `FaceScanMetadata.ComputePartialContentHash` (file length + first, middle, and last 64 KB chunks) and content-hash cache lookup so moving, renaming, or touching unchanged videos avoids re-scanning while content edits invalidate immediately.
- **Reference-matched preprocessing, HDR/SAR video decoding, and batched ONNX inference**: added `FacePreprocessor`, Display Matrix rotation / anamorphic SAR / letterbox-bar / HDR10 PQ tone-mapping (`zscale + tonemap=hable`) normalization in `FfmpegProcessRunner`, adaptive scene-change frame sampling (`AdaptiveFrameSelector`), per-face quality scoring (`FaceQualityScorer`), single per-frame ARGB conversion, dynamic-batch ONNX inference for ArcFace and FairFace, and per-video frame progress reporting.
- **Fail-closed model verification**: `FaceOnnxModelManager.IsVerifiedModel` now rejects any unknown or unpinned model filename.
- **Hardened CI and release workflows**: pinned every GitHub Action to an immutable commit SHA, added tag-vs-`Directory.Build.props` version enforcement to `release.yml`, and updated `tools/Get-ReleaseNotes.ps1` to rewrite relative links to tagged GitHub URLs and include README's exact PowerShell checksum verification snippet.

### Fixed
- **UI visual polish**: suppressed the initial dotted focus rectangle on the `"Playback"` header row in **Help > Keyboard Shortcuts**, and rendered crisp theme-matched borders on the playlist filter field combo box and search box across all five themes (fixing the invisible white-on-white border in Light theme).

## [1.1.0] - 2026-12-06

### Added
- **Independent face attribute switches**: separated **View > Estimate Age and Gender** (`FaceAnalysisEstimateAgeGender`) and **View > Estimate Race / Ethnicity** (`FaceAnalysisEstimateRace`) into independent, off-by-default settings (with automatic migration from v1.0.0's combined `FaceAnalysisEstimateAttributes` flag).
- **Dismissible missing-FFmpeg notice**: shows a clear, dismissible in-app notice banner once per session when `ffprobe` or `ffmpeg` is missing on `PATH`, explaining that metadata columns and thumbnails are unavailable and how to install FFmpeg.
- **Accessibility documentation**: added [docs/accessibility.md](docs/accessibility.md) and automated accessible-name tests covering all interactive `MainForm` controls.
- **Release notes script**: added `tools/Get-ReleaseNotes.ps1` so tagged releases publish the matching changelog section along with checksum instructions and optional-model license notices.

### Changed
- **Single-download `buffalo_l` caching**: downloading `buffalo_l.zip` (~288 MB) now extracts and SHA-256-verifies both `det_10g.onnx` and `genderage.onnx` on the first download so enabling **Estimate Age and Gender** later does not re-download the archive (`genderage.onnx` is still only loaded into memory when enabled).
- **Consistent face-summary wording**: standardized the summary bar to use `Genders` (matching the **Gender** menu item) instead of `Sexes`, and show only the attributes the user has enabled (`Ages` / `Genders` and/or `Races`).
- **Face analysis disclosure**: documented exact download sizes (~288 MB for `buffalo_l.zip`, ~81 MB / 85,160,429 bytes for `fairface_ethnicity.onnx`), model accuracy/bias caveats, InsightFace's non-commercial research terms, and the fact that neither upstream FairFace repository publishes a license.
- **CI and release workflows**: upgraded GitHub Actions to Node 24 major versions (`actions/checkout@v7`, `actions/setup-dotnet@v6`, `actions/upload-artifact@v7`).

### Fixed
- **Visible FairFace download/load failure**: if `fairface_ethnicity.onnx` fails to download or load, Media Player now unchecks **Estimate Race / Ethnicity** and reports the failure in the status bar instead of silently leaving `Races: { — }`.
- **Keyboard Shortcuts dialog contrast**: replaced unstyled native `ListViewGroup` headers (which rendered dark blue on dark backgrounds) with theme-styled section rows verified against WCAG AA (`>= 4.5:1`) across all five themes.
- **Large and unreadable folder handling**: streamed large playlist additions (> `PlaylistUiBatchSize`) in UI batches, replaced O(N²) batch slicing and linear scan-row lookups with `GetRange` and O(1) path-index lookups, and reported clear status messages when a folder cannot be read due to access permissions.
- **Test isolation and smoke-test fidelity**: isolated all in-process tests from `%LocalAppData%\MediaPlayer` via `AsyncLocal` overrides in `AppPaths` and directory-scoped `PersistentDiskDatabase` keys, scoped single-instance mutex/pipe names to `MEDIAPLAYER_DATA_DIR`, and made the executable smoke test fail on early exit and verify `MainForm ready`, `playlist.db`, and clean exit code `0`.

## [1.0.0] - 2026-12-05

Initial public release of Media Player.

### Added
- **LibVLC playback engine**: play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, 5 s and 30 s keyboard jumps, playback speed (`0.25×`–`4×`), volume and mute with drag tooltips, peak and loudness audio normalization, 90° video rotation steps, four display modes (Fit, Stretch, Original size, Full screen), repeat one/all, and shuffle all/random.
- **Playlist and media library**: recursive folder scanning with live progress and cancellation, `ffprobe` stream and embedded tag parsing (`title`, `artist`, `album`, `genre`, `comment`, and custom tags, including Matroska nanosecond `DURATION` tags), field and `tag:value` filtering (`Ctrl+F`) with automatic post-scan re-evaluation, multi-level sorting (up to 3 levels), hideable and drag-reorderable columns, thumbnail view with themed placeholders and LRU-capped 2 GB disk cache, and M3U/M3U8/XSPF/JSON import and export.
- **Per-volume cache and tools**: per-volume SQLite scan cache, Cache Statistics, Database Viewer with search and CSV export, Clean Cache (invalid-entry cleanup and full cache wipe), and automatic quarantine and recovery for corrupt SQLite cache or playlist database files.
- **Optional local face detection and attribute estimation**: off-by-default SCRFD face detection (`det_10g.onnx`) and IoU cross-frame tracking with SHA-256-verified on-demand model downloads, summary bar, transparent click-through overlay, and opt-in age, gender, and FairFace 7-class race/ethnicity estimation (`genderage.onnx`, `fairface_ethnicity.onnx`).
- **Desktop integration, theming, and accessibility**: single-instance per-user named pipe forwarding, `MEDIAPLAYER_DATA_DIR` storage override, five WCAG-checked themes (Dark, Light, Cyberpunk, Retro, Frost) with matching Windows title bars, menus, scroll bars, headers, and DPI-aware vector icons, full session persistence, keyboard context menus (`Shift+F10` / `Apps`), and accessible control names.
- **Help, security, and release automation**: keyboard shortcuts dialog (`F1`) with all 19 shortcuts, Open Log Folder, About dialog with version and license notices, `SECURITY.md`, bundled `LICENSE` and `THIRD-PARTY-NOTICES.txt` (including full LGPL-2.1 and Apache-2.0 texts), self-contained single-file `win-x64` publish profile, CI vulnerability gate, and automated tagged GitHub releases with `SHA256SUMS.txt`.

[Unreleased]: https://github.com/mkduncan/Media-Player/compare/v1.3.0...HEAD
[1.3.0]: https://github.com/mkduncan/Media-Player/compare/v1.2.0...v1.3.0
[1.2.0]: https://github.com/mkduncan/Media-Player/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/mkduncan/Media-Player/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/mkduncan/Media-Player/releases/tag/v1.0.0
