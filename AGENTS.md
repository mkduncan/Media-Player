# Agent Guide

Instructions for coding agents working in this repository. Everything in [README.md](README.md) and [CONTRIBUTING.md](CONTRIBUTING.md) also applies.

## Orientation

- Product: **Media Player** (`Constants.AppName`), a C# WinForms app on .NET 10 and LibVLC. The executable is `MediaPlayer.exe` and the root namespace is `MediaPlayer`.
- Application code lives in `src/MediaPlayer/`, organized into feature folders (`App`, `UI`, `Playback`, `Playlist`, `Library`, `Infrastructure`, `FaceAnalysis`). Unit and integration tests live in `tests/MediaPlayer.Tests/`, and slower media acceptance measurements live outside `MediaPlayer.sln` in `tests/MediaPlayer.Measurements/`.
- Read [docs/architecture.md](docs/architecture.md) before changing playback, threading, playlist ordering, or persistence code.
- All per-user paths live under `%LocalAppData%\MediaPlayer\` (overridable via `MEDIAPLAYER_DATA_DIR`) and are centralized in `App/AppPaths.cs`.

## Verify Every Change

- Full solution builds, full test suites, benchmarks, and measurements run in GitHub Actions CI only — never build `MediaPlayer.sln` or run the full test suite locally on this workstation.
- Push exclusively through `pwsh -NonInteractive -NoProfile -File tools/Push-Checked.ps1`, which runs `git diff --check`, `tools/Test-DocsParity.ps1`, and compiles the program and both test projects, one at a time with `-m:1`, when C# files change (never building `MediaPlayer.sln` or running tests).
- The CI build must finish with 0 warnings (`TreatWarningsAsErrors` is enabled).
- All tests must pass (`0` skipped; exact test counts and Cobertura coverage are reported by CI).
- For UI or playback changes, CI exercises live LibVLC integration tests, slow media measurements (`Media measurements`), `FaceEval` accuracy floors, and clean-profile Windows UI Automation sessions on `windows-2025`. Owner manual checklists (Windows 11 and screen-reader listening passes) are tracked in [docs/manual-testing.md](docs/manual-testing.md).

## Core Invariants

- **UI thread.** Touch WinForms controls only on the UI thread, via `UiHelpers.SafeInvoke` or `RunOnUiThreadAsync`. LibVLC callbacks run on native threads and must only post work to the UI thread — never call back into LibVLC from inside them.
- **LibVLC `MediaPlayer` alias.** Because the root namespace is `MediaPlayer`, files referencing LibVLC's `MediaPlayer` class alias it as `using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;`.
- **Playback seam & serialization.** Route playback operations through `IPlaybackBackend` (`LibVlcPlaybackBackend` in production) and serialize transport, reload, and seek actions (including drag seeks) through `RunPlaybackActionAsync` / `_playbackSemaphore`.
- **Playlist state locking.** Hold `_stateLock` only to read or mutate `_playlist`, `_currentIndex`, `_playerState`, shuffle state, `_playlistPathIndex`, or `_sortStack`. Never hold `_stateLock` across an `await` or UI call. Mutate the sort stack through `ChangeSortStack`.
- **Play order equals view order.** Sorting reorders `_playlist` directly (do not attach a `ListViewItemSorter`), and Next/Previous follow the active filtered view when a search filter is applied.
- **Atomic writes & DB schema versioning.** Write settings, playlists, and thumbnails to a sibling temp file and move into place. Persist settings through debounced `RequestSaveUserSettings` (`SettingsVersion = 11`). Keep `playlist.db` `PRAGMA user_version` (currently `11`, with `Bookmarks`, `WatchHistory`, `OwnOrder`, `MediaTrackPreferences`, and `v2` `ContentFingerprint` support), `PlaylistUndoHistory`, `PlayNextQueue`, and `MediaFiles`/`PlaybackPositions`/`WatchHistory`/`OwnOrder` synchronized with Add/Remove/Clear/Undo/Redo/Startup restore and Clean Cache (recovering surviving bookmarks, resume positions, records of what was seen, the own order, and track preferences on corrupt-DB quarantine, and never deleting stored `FaceSubjects` on Clear/Open Playlist); encrypt stored face embeddings with Win32 `CryptProtectData` P/Invoke (`CurrentUser`, re-encrypting legacy plaintext blobs on `v4` upgrade). `PlaylistDatabase` is split across `PlaylistDatabase.cs`, `PlaylistDatabase.Schema.cs`, `PlaylistDatabase.MediaFiles.cs`, `PlaylistDatabase.Bookmarks.cs`, `PlaylistDatabase.MovedFiles.cs`, `PlaylistDatabase.TrackPreferences.cs`, `PlaylistDatabase.FaceSubjects.cs`, `PlaylistDatabase.Relink.cs`, `PlaylistDatabase.Recovery.cs`, `PlaylistDatabase.RecoveryReads.cs`, `PlaylistDatabase.RecoveryUserReads.cs`, `PlaylistDatabase.WatchHistory.cs`, and `PlaylistDatabase.OwnOrder.cs`, each covered by exactly one `tests/MediaPlayer.Tests/stryker-db-*.json` config in `.github/workflows/mutation.yml`, alongside `SqliteBtreeFallbackReader.cs` (`tests/MediaPlayer.Tests/stryker-db-fallback.json`).
- **Localization resources.** Keep all user-visible UI, status, and progress strings in `src/MediaPlayer/Resources/Strings.resx` via `UiStrings` (enforced by `LocalizationAndPseudoLocaleTests`). Never ship `qps-ploc` pseudo-locale assemblies in release publishes.
- **Safe child processes.** Resolve `ffmpeg.exe` / `ffprobe.exe` strictly from absolute local `PATH` entries via `FfmpegBinaryResolver` (never CWD or `ffmpeg.config.json`) and pass arguments through `FfmpegProcessRunner` using `ProcessStartInfo.ArgumentList` rather than interpolated shell strings.
- **Fail-closed models & privacy.** Every ONNX model load enforces `FaceOnnxModelManager.IsVerifiedModel`; default scans use MIT YuNet + Apache-2.0 SFace; live analysis captures frames strictly in memory (`CaptureFrameInMemory`) without writing snapshot files to disk; first-use consent is required before any model download or scan.
- **Shortcuts.** Keep `MainForm.KeyboardShortcuts` (displayed in the `F1` dialog) in sync with every shortcut.
- **Dependencies.** Manage all package versions in `Directory.Packages.props` with stable releases. Use `Microsoft.Data.Sqlite` for SQLite databases and `System.Text.Json` for new JSON code.

## Testing Patterns

- `InternalsVisibleTo("MediaPlayer.Tests")` and `InternalsVisibleTo("MediaPlayer.Measurements")` expose internal types to the test projects.
- WinForms control tests run on an STA thread via `StaTestHelper` and isolate storage via `AppPaths.OverrideDataDirectoryForTests` so no test touches `%LocalAppData%\MediaPlayer`.
- Database tests use `PersistentDiskDatabase.CreateIsolatedForTests(dbPath, diskRoot)` or a temp `playlist.db` and belong to `[Collection("DiskDatabase")]`.
- Smoke tests (`Category=Smoke`) consist of two isolated in-process STA tests (`MainForm` construction defaults and `MainForm.Show()` reaching `IsReady` with `playlist.db` initialized) plus one out-of-process test (`BuiltExecutable_StartsReachesReadyAndShutsDownCleanly`) that launches the built `MediaPlayer.exe` with `MEDIAPLAYER_DATA_DIR`, asserts a visible responsive window, `playlist.db`, and `"MainForm ready"` in `app.log`, and verifies clean shutdown (exit code `0` and `settings.json` saved).
- Real-model end-to-end tests (`Category=FaceModels`) verify SHA-256 pins for all 6 models (including MIT YuNet and Apache-2.0 SFace), session loading, zero-FP blank detection, and batched vs single-face ONNX equivalence on synthetic frames without committing real-person photographs.
- UI scale tests (`Category=Scale`) exercise `RefreshPlaylistViewAsync` on a real `PlaylistListView` with 25,000 entries.
- Tests that compare pictures of real playback (`Category=Pictures`) run in CI, but not in the mutation run: they take four tenths of the time and say nothing about the files that it changes.
- Tests that need FFmpeg (`Category=Ffmpeg`, unless they are `Pictures`) stay out of the mutation run too, because its computers have no FFmpeg. A test that fails there before anything is changed ends the run (`break-on-initial-test-failure`).

## Git and Release Rules

- Work in a single workspace copy only; never create a second clone or `git worktree`. Keep `SESSION_STATE.md` out of git via `.git/info/exclude`.
- Cap local parallelism at 2 jobs (`-m:2`, or `-m:1` for single-project compilation via `tools/Push-Checked.ps1`) and run at most one build or test process at a time across all sessions (`Get-Process cl,clang-cl,dotnet,testhost,ninja`). Never run full solution builds, full test suites, benchmarks, or fuzzing locally.
- Use Conventional Commits with one focused, passing change per commit. Stage files explicitly and never commit runtime data (`*.db`, `*.log`, `artifacts/`).
- Push every work branch within the hour you write it through `tools/Push-Checked.ps1`, without a pull request until you want its checks (non-`main` pushes start no CI). Up to two non-overlapping pull requests may be open at once (compare changed files via `gh pr diff <n> --name-only`), merged one at a time.
- Follow the CI budget: draft pull requests run quick checks only (`Check tree and changes`, `Build and test`, and `Media measurements`); mark a pull request ready only when finished, up to date with `main`, and after quick checks and automated review comments are addressed. Docs-only pull requests (`*.md`, `docs/`) run `Check tree and changes` only. Every workflow job must set `timeout-minutes <= 60`.
- Before every merge, confirm recent `main` push workflows are green, bring the pull request up to current `main`, confirm the full set of required jobs ran and passed on that exact head commit (not skipped), and wait for automated reviewers — answer and resolve every review thread before merging (never merge with an open review thread).
- On `push` to `main`, `Check tree and changes` looks for a completed successful full run on the same tree (`HEAD^{tree}`) via `tools/Find-SameTreeRun.ps1` and skips duplicate code jobs when found; the release gate accepts that same-tree full run for every required job.
- List every changed test, script, or workflow assertion, limit, tolerance, accepted value, retry, or time window under `## Changed checks` in the pull request description with its old value, new value, and backing measurement. Run new UI Automation sessions standalone until they pass twice in a row before launching full CI.
- Wait on CI only with `gh run watch` or `gh pr checks --watch` (`--interval 300`); start PowerShell scripts with `pwsh -NonInteractive`.
- Keep only `main` on the remote and locally at release completion, with no open pull requests and no leftover drafts. No branch waits for a later release or later item; while working, only the branches of the item in progress and at most the next item of the current release exist. Delete work branches on merge; keep commits for unmerged experiments/proof PRs reachable via closed PR refs before deleting their branches.
- Never force-push, rewrite or move published history, delete or move tags or releases, delete `main`, weaken tests/thresholds/floors/gates, add `continue-on-error`, use billed GitHub runners/features, or build/upload release binaries by hand.
- Publish releases only through `.github/workflows/release.yml` after every push workflow's full jobs are green on the exact commit or an equal tree, `CHANGELOG.md` is dated with the UTC day of the tag commit, mutation baselines compare against released commits only, and a pre-tag dry run has verified the real zip, byte-identical final notes, pre-publish regression checks, and draft cleanup. Verify published asset digests after publish via `tools/Test-PublishedReleaseDigest.ps1`.
- Record every cited CI run (including failures, cancellations, and branch dispositions) in `docs/VERIFICATION.md`. Use CI runs as evidence of record — never cite laptop figures as public evidence.
