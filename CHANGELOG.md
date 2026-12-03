# Changelog

All notable changes to Media Player are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/). The current version is defined in `Directory.Build.props`.

## 1.0.0 - 2026-12-03

Initial public release of Media Player.

### Added
- **LibVLC playback engine**: play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, 5 s and 30 s keyboard jumps, playback speed (`0.25×`–`4×`), volume and mute with drag tooltips, peak and loudness audio normalization, 90° video rotation steps, four display modes (Fit, Stretch, Original size, Full screen), repeat one/all, and shuffle all/random.
- **Playlist and media library**: recursive folder scanning with live progress and cancellation, `ffprobe` stream and embedded tag parsing (`title`, `artist`, `album`, `genre`, `comment`, and custom tags, including Matroska nanosecond `DURATION` tags), field and `tag:value` filtering, multi-level sorting (up to 3 levels), hideable and drag-reorderable columns, thumbnail view with themed placeholders and LRU-capped disk cache, and M3U/M3U8/XSPF/JSON import and export.
- **Per-volume cache and tools**: per-volume SQLite scan cache, Cache Statistics, Database Viewer with search and CSV export, and Clean Cache with both invalid-entry cleanup and full cache wipe.
- **Optional local face analysis**: on-demand download of SHA-256-verified ONNX models (`det_10g`, `genderage`, and optional `fairface`), IoU face tracking, summary bar, and transparent click-through overlay.
- **Desktop integration and theming**: single-instance per-user named pipe forwarding, five themes (Dark, Light, Cyberpunk, Retro, Frost) with matching Windows title bars, menus, scroll bars, and crisp DPI-aware vector icons, plus full session persistence (window geometry, splitter width, theme, columns, sort order, and playback preferences).
- **Help and diagnostics**: keyboard shortcuts dialog (`F1`), Open Log Folder, and About dialog.
- **Build and release automation**: self-contained single-file `win-x64` publish profile, GitHub Actions CI with vulnerability auditing, and automated tagged GitHub releases.
