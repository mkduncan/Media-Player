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
- All tests must pass (233 test methods / 312 test cases, 0 skipped; keep coverage growing).
- For UI or playback changes, also run the app (`dotnet run --project src/MediaPlayer`) and exercise the change manually, since unit tests do not cover live LibVLC rendering.

## Core Invariants

- **UI thread.** Touch WinForms controls only on the UI thread, via `UiHelpers.SafeInvoke` or `RunOnUiThreadAsync`. LibVLC callbacks run on native threads and must only post work to the UI thread — never call back into LibVLC from inside them.
- **LibVLC `MediaPlayer` alias.** Because the root namespace is `MediaPlayer`, files referencing LibVLC's `MediaPlayer` class alias it as `using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;`.
- **Playback serialization.** Route transport, reload, and seek actions through `RunPlaybackActionAsync`.
- **Playlist state locking.** Hold `_stateLock` only to read or mutate `_playlist`, `_currentIndex`, `_playerState`, shuffle state, `_playlistPathIndex`, or `_sortStack`. Never hold `_stateLock` across an `await` or UI call. Mutate the sort stack through `ChangeSortStack`.
- **Play order equals view order.** Sorting reorders `_playlist` directly. Do not attach a `ListViewItemSorter`.
- **Atomic writes.** Write settings, playlists, and thumbnails to a sibling temp file and move into place. Persist settings through debounced `RequestSaveUserSettings`.
- **Safe child processes.** Pass arguments to `ffmpeg`/`ffprobe` through `FfmpegProcessRunner` using `ProcessStartInfo.ArgumentList` rather than interpolated shell strings.
- **Shortcuts.** Keep `MainForm.KeyboardShortcuts` (displayed in the `F1` dialog) in sync with every shortcut.
- **Dependencies.** Manage all package versions in `Directory.Packages.props` with stable releases. Use `Microsoft.Data.Sqlite` for SQLite databases and `System.Text.Json` for new JSON code.

## Testing Patterns

- `InternalsVisibleTo("MediaPlayer.Tests")` exposes internal types to the test project.
- WinForms control tests run on an STA thread via `StaTestHelper` and isolate storage via `AppPaths.OverrideDataDirectoryForTests` so no test touches `%LocalAppData%\MediaPlayer`.
- Database tests use `PersistentDiskDatabase.CreateIsolatedForTests(dbPath, diskRoot)` or a temp `playlist.db` and belong to `[Collection("DiskDatabase")]`.
- Smoke tests (`Category=Smoke`) consist of two isolated in-process STA tests (`MainForm` construction defaults and `MainForm.Show()` reaching `IsReady` with `playlist.db` initialized) plus one out-of-process test (`BuiltExecutable_StartsReachesReadyAndShutsDownCleanly`) that launches the built `MediaPlayer.exe` with `MEDIAPLAYER_DATA_DIR`, asserts a visible responsive window, `playlist.db`, and `"MainForm ready"` in `app.log`, and verifies clean shutdown (exit code `0` and `settings.json` saved).
- Real-model end-to-end tests (`Category=FaceModels`) verify SHA-256 model pins, YuNet/SCRFD detection, batched vs single-face ArcFace & FairFace ONNX equivalence, calibration, and clustering against cached models in `%LocalAppData%\MediaPlayer\Models\`.

## Git

- Use Conventional Commits with one focused, passing change per commit.
- Stage files explicitly and never commit runtime data (`*.db`, `*.log`, `artifacts/`).
- Do not push unless requested.
