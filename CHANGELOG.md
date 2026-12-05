# Changelog

All notable changes to Media Player are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/). The current version is defined in `Directory.Build.props`.

## 1.0.0 - 2026-12-05

Initial public release of Media Player.

### Added
- **LibVLC playback engine**: play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, 5 s and 30 s keyboard jumps, playback speed (`0.25×`–`4×`), volume and mute with drag tooltips, peak and loudness audio normalization, 90° video rotation steps, four display modes (Fit, Stretch, Original size, Full screen), repeat one/all, and shuffle all/random.
- **Playlist and media library**: recursive folder scanning with live progress and cancellation, `ffprobe` stream and embedded tag parsing (`title`, `artist`, `album`, `genre`, `comment`, and custom tags, including Matroska nanosecond `DURATION` tags), field and `tag:value` filtering (`Ctrl+F`), multi-level sorting (up to 3 levels), hideable and drag-reorderable columns, thumbnail view with themed placeholders and LRU-capped 2 GB disk cache, and M3U/M3U8/XSPF/JSON import and export.
- **Per-volume cache and tools**: per-volume SQLite scan cache, Cache Statistics, Database Viewer with search and CSV export, Clean Cache (invalid-entry cleanup and full cache wipe), and automatic quarantine and recovery for corrupt SQLite cache or playlist database files.
- **Optional local face detection**: off-by-default SCRFD face detection (`det_10g.onnx`) and IoU cross-frame tracking with SHA-256-verified on-demand model downloads, summary bar, transparent click-through overlay, and a separate off-by-default **Estimate Age and Gender** (`genderage.onnx`) toggle.
- **Desktop integration, theming, and accessibility**: single-instance per-user named pipe forwarding, `MEDIAPLAYER_DATA_DIR` storage override, five WCAG-checked themes (Dark, Light, Cyberpunk, Retro, Frost) with matching Windows title bars, menus, scroll bars, headers, and DPI-aware vector icons, full session persistence, keyboard context menus (`Shift+F10` / `Apps`), and accessible control names.
- **Help, security, and release automation**: keyboard shortcuts dialog (`F1`) with all 19 shortcuts, Open Log Folder, About dialog with version and license notices, `SECURITY.md`, bundled `LICENSE` and `THIRD-PARTY-NOTICES.txt` (including full LGPL-2.1 and Apache-2.0 texts), self-contained single-file `win-x64` publish profile, CI vulnerability gate, and automated tagged GitHub releases with `SHA256SUMS.txt`.

### Changed
- **Face analysis scope**: gated optional age and gender estimation (`genderage.onnx`) behind its own off-by-default setting (**View > Estimate Age and Gender**) so enabling **View > Enable Face Detection** performs detection and tracking only.
- **Playlist filter updates**: active metadata filters now re-evaluate automatically once background `ffprobe` scanning populates stream and tag metadata.

### Removed
- **Race/ethnicity classification**: removed the optional FairFace model download, SHA-256 entry, ethnicity labels, UI output, and related code entirely prior to the initial public release.
