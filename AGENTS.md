# Agent Guide

Instructions for coding agents working in this repository. Everything in [README.md](README.md) and [CONTRIBUTING.md](CONTRIBUTING.md) also applies.

## Orientation

- Product: **Media Player** (`Constants.AppName`), a C# WinForms app on .NET 10 and LibVLC. The executable is `MediaPlayer.exe` and the root namespace is `MediaPlayer`.
- Application code lives in `src/MediaPlayer/`, organized into feature folders (`App`, `UI`, `Playback`, `Playlist`, `Library`, `Infrastructure`, `FaceAnalysis`). Tests live in `tests/MediaPlayer.Tests/`.
- Read [docs/architecture.md](docs/architecture.md) before changing playback, threading, playlist ordering, or persistence code.
- All per-user paths live under `%LocalAppData%\MediaPlayer\` (overridable via `MEDIAPLAYER_DATA_DIR`) and are centralized in `App/AppPaths.cs`.

## Verify Every Change

```bash
dotnet build MediaPlayer.sln
dotnet test MediaPlayer.sln
```

- The build must finish with 0 warnings (`TreatWarningsAsErrors` is enabled).
- All tests must pass (401 test methods / 570 test cases, 0 skipped; keep coverage growing).
- For UI or playback changes, also run the app (`dotnet run --project src/MediaPlayer`) and exercise the change manually, since unit tests do not cover live LibVLC rendering.

## Core Invariants

- **UI thread.** Touch WinForms controls only on the UI thread, via `UiHelpers.SafeInvoke` or `RunOnUiThreadAsync`. LibVLC callbacks run on native threads and must only post work to the UI thread — never call back into LibVLC from inside them.
- **LibVLC `MediaPlayer` alias.** Because the root namespace is `MediaPlayer`, files referencing LibVLC's `MediaPlayer` class alias it as `using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;`.
- **Playback seam & serialization.** Route playback operations through `IPlaybackBackend` (`LibVlcPlaybackBackend` in production) and serialize transport, reload, and seek actions (including drag seeks) through `RunPlaybackActionAsync` / `_playbackSemaphore`.
- **Playlist state locking.** Hold `_stateLock` only to read or mutate `_playlist`, `_currentIndex`, `_playerState`, shuffle state, `_playlistPathIndex`, or `_sortStack`. Never hold `_stateLock` across an `await` or UI call. Mutate the sort stack through `ChangeSortStack`.
- **Play order equals view order.** Sorting reorders `_playlist` directly (do not attach a `ListViewItemSorter`), and Next/Previous follow the active filtered view when a search filter is applied.
- **Atomic writes & DB schema versioning.** Write settings, playlists, and thumbnails to a sibling temp file and move into place. Persist settings through debounced `RequestSaveUserSettings`. Keep `playlist.db` `PRAGMA user_version` (currently `5`) and `MediaFiles`/`PlaybackPositions` synchronized with Add/Remove/Clear/Startup restore and Clean Cache (never deleting stored `FaceSubjects` on Clear/Open Playlist); encrypt stored face embeddings with Win32 `CryptProtectData` P/Invoke (`CurrentUser`, re-encrypting legacy plaintext blobs on `v4` upgrade).
- **Safe child processes.** Resolve `ffmpeg.exe` / `ffprobe.exe` strictly from absolute local `PATH` entries via `FfmpegBinaryResolver` (never CWD or `ffmpeg.config.json`) and pass arguments through `FfmpegProcessRunner` using `ProcessStartInfo.ArgumentList` rather than interpolated shell strings.
- **Fail-closed models & privacy.** Every ONNX model load enforces `FaceOnnxModelManager.IsVerifiedModel`; default scans use MIT YuNet + Apache-2.0 SFace; live analysis captures frames strictly in memory (`CaptureFrameInMemory`) without writing snapshot files to disk; first-use consent is required before any model download or scan.
- **Shortcuts.** Keep `MainForm.KeyboardShortcuts` (displayed in the `F1` dialog) in sync with every shortcut.
- **Dependencies.** Manage all package versions in `Directory.Packages.props` with stable releases. Use `Microsoft.Data.Sqlite` for SQLite databases and `System.Text.Json` for new JSON code.

## Testing Patterns

- `InternalsVisibleTo("MediaPlayer.Tests")` exposes internal types to the test project.
- WinForms control tests run on an STA thread via `StaTestHelper` and isolate storage via `AppPaths.OverrideDataDirectoryForTests` so no test touches `%LocalAppData%\MediaPlayer`.
- Database tests use `PersistentDiskDatabase.CreateIsolatedForTests(dbPath, diskRoot)` or a temp `playlist.db` and belong to `[Collection("DiskDatabase")]`.
- Smoke tests (`Category=Smoke`) consist of two isolated in-process STA tests (`MainForm` construction defaults and `MainForm.Show()` reaching `IsReady` with `playlist.db` initialized) plus one out-of-process test (`BuiltExecutable_StartsReachesReadyAndShutsDownCleanly`) that launches the built `MediaPlayer.exe` with `MEDIAPLAYER_DATA_DIR`, asserts a visible responsive window, `playlist.db`, and `"MainForm ready"` in `app.log`, and verifies clean shutdown (exit code `0` and `settings.json` saved).
- Real-model end-to-end tests (`Category=FaceModels`) verify SHA-256 pins for all 6 models (including MIT YuNet and Apache-2.0 SFace), session loading, zero-FP blank detection, and batched vs single-face ONNX equivalence on synthetic frames without committing real-person photographs.
- UI scale tests (`Category=Scale`) exercise `RefreshPlaylistViewAsync` on a real `PlaylistListView` with 25,000 entries.

## Git

- Use Conventional Commits with one focused, passing change per commit.
- Stage files explicitly and never commit runtime data (`*.db`, `*.log`, `artifacts/`).
- Do not push unless requested.
