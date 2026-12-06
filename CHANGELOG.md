# Changelog

All notable changes to Media Player are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/). The current version is defined in `Directory.Build.props`.

## [Unreleased]

### Added
- **Automated playlist-wide face-subject scanning**: added **Tools > Scan Playlist for Faces** (also in the playlist context menu) and opt-in **View > Auto-Scan Added Videos for Faces** (`FaceAnalysisAutoScanPlaylist`, off by default) to sample frames across every video in the playlist via `ffmpeg`, cluster unique human subjects per video using 5-point similarity face alignment (`FaceAligner`) and ArcFace 512-d embeddings (`w600k_r50.onnx`, SHA-256 verified), and classify each unique individual's age, gender, and race/ethnicity according to the enabled face-analysis modules.
- **Indexable face-subject metadata and search filters**: tagged scanned videos with `face_subjects_count`, `face_subjects_summary`, `face_ages`, `face_genders`, `face_races`, and per-subject `face_subject_1..N` tags persisted across `MediaCache`, `playlist.db` (with automatic schema upgrade and indexes), and JSON playlists; added the sortable **Face Subjects** playlist column (plus **Unique Subjects** and **Face Scan Hash** in extended columns), `subject:`, `age:` (exact, range, and comparator syntax), `gender:`, `race:`/`ethnicity:`, and compound multi-tag playlist filtering, and expanded Database Viewer search to cover `Metadata`.
- **Hash-based re-scan avoidance (`face_scan_hash`)**: saved a deterministic SHA-256 signature combining each video's file identity (path, byte size, UTC modification timestamp), scanner version, and enabled module set so automated and repeated playlist scans immediately skip unchanged videos without invoking `ffmpeg` or loading ONNX models, re-scanning only when a file changes on disk or additional face-analysis modules are enabled.

### Changed
- **Single-download `buffalo_l` extraction**: extracting `buffalo_l.zip` now also extracts and SHA-256-verifies `w600k_r50.onnx` alongside `det_10g.onnx` and `genderage.onnx`, while only loading each model into memory when needed.
- **Metadata preservation across folder rescans**: merging `ffprobe` scan results into playlist entries now merges container tags cleanly while preserving existing `face_*` tags and saved scan hashes.

## 1.1.0 - 2026-12-06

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

## 1.0.0 - 2026-12-05

Initial public release of Media Player.

### Added
- **LibVLC playback engine**: play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, 5 s and 30 s keyboard jumps, playback speed (`0.25×`–`4×`), volume and mute with drag tooltips, peak and loudness audio normalization, 90° video rotation steps, four display modes (Fit, Stretch, Original size, Full screen), repeat one/all, and shuffle all/random.
- **Playlist and media library**: recursive folder scanning with live progress and cancellation, `ffprobe` stream and embedded tag parsing (`title`, `artist`, `album`, `genre`, `comment`, and custom tags, including Matroska nanosecond `DURATION` tags), field and `tag:value` filtering (`Ctrl+F`) with automatic post-scan re-evaluation, multi-level sorting (up to 3 levels), hideable and drag-reorderable columns, thumbnail view with themed placeholders and LRU-capped 2 GB disk cache, and M3U/M3U8/XSPF/JSON import and export.
- **Per-volume cache and tools**: per-volume SQLite scan cache, Cache Statistics, Database Viewer with search and CSV export, Clean Cache (invalid-entry cleanup and full cache wipe), and automatic quarantine and recovery for corrupt SQLite cache or playlist database files.
- **Optional local face detection and attribute estimation**: off-by-default SCRFD face detection (`det_10g.onnx`) and IoU cross-frame tracking with SHA-256-verified on-demand model downloads, summary bar, transparent click-through overlay, and opt-in age, gender, and FairFace 7-class race/ethnicity estimation (`genderage.onnx`, `fairface_ethnicity.onnx`).
- **Desktop integration, theming, and accessibility**: single-instance per-user named pipe forwarding, `MEDIAPLAYER_DATA_DIR` storage override, five WCAG-checked themes (Dark, Light, Cyberpunk, Retro, Frost) with matching Windows title bars, menus, scroll bars, headers, and DPI-aware vector icons, full session persistence, keyboard context menus (`Shift+F10` / `Apps`), and accessible control names.
- **Help, security, and release automation**: keyboard shortcuts dialog (`F1`) with all 19 shortcuts, Open Log Folder, About dialog with version and license notices, `SECURITY.md`, bundled `LICENSE` and `THIRD-PARTY-NOTICES.txt` (including full LGPL-2.1 and Apache-2.0 texts), self-contained single-file `win-x64` publish profile, CI vulnerability gate, and automated tagged GitHub releases with `SHA256SUMS.txt`.
