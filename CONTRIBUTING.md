# Contributing

Thanks for helping improve Media Player. This guide covers building, testing, and submitting changes. Read [docs/architecture.md](docs/architecture.md) before changing threading, playback, playlist ordering, or persistence code.

## Setup

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download) on Windows 10 (1809+, x64; Windows 11 x64 is expected to work but untested).
2. Optionally install `ffmpeg` and `ffprobe` on `PATH` (for example, `winget install Gyan.FFmpeg`). Without them, metadata and thumbnail columns stay empty while everything else works.
3. Build and run the tests:

```bash
dotnet build MediaPlayer.sln
dotnet test MediaPlayer.sln
```

Run just the smoke tests during iteration:

```bash
dotnet test MediaPlayer.sln --filter "Category=Smoke"
```

## Build Checks

- **Warnings are errors**, with latest .NET analyzers, overflow/underflow checks, single-file analysis, and code-style enforcement from `.editorconfig`. Fix root causes instead of suppressing warnings.
- **Central package management.** All NuGet package versions live in `Directory.Packages.props` with transitive pinning enabled. Use stable releases.
- **Dependency auditing.** NuGet audit runs at all severity levels, and CI fails on any known direct or transitive vulnerability.

## Code Conventions

- C# with nullable reference types and tabs (see `.editorconfig`), under the root namespace `MediaPlayer` (and `MediaPlayer.FaceAnalysis` for face analysis).
- Keep non-UI logic outside `MainForm` in `Playback/`, `Playlist/`, `Library/`, or `Infrastructure/`, and add unit tests for it.
- Respect the threading rules in [docs/architecture.md](docs/architecture.md#threading-rules):
  - touch controls only on the UI thread (`UiHelpers.SafeInvoke` or `RunOnUiThreadAsync`);
  - route playback actions through `RunPlaybackActionAsync`;
  - hold `_stateLock` only around playlist/playback state reads and writes, never across `await`;
  - never call LibVLC directly from inside a LibVLC event callback.
- Log via `Logger.Log(Logger.Level.*, message)`.
- Write user-facing files (settings, playlists, thumbnails) atomically using a temporary sibling file moved into place.
- Use `Microsoft.Data.Sqlite` for SQLite databases and `System.Text.Json` for new JSON serialization.
- Use plain language and sentence case in UI labels. Menu items that open dialogs end with `...`. Keep `MainForm.KeyboardShortcuts` in sync whenever adding or changing shortcuts.

## Testing

- Place new tests in `tests/MediaPlayer.Tests`.
- Run WinForms control tests on an STA thread with `StaTestHelper`.
- Use isolated temporary files for database tests and mark them with `[Collection("DiskDatabase")]`.
- Because unit tests cannot cover real LibVLC video rendering, manually verify playback changes by running `dotnet run --project src/MediaPlayer` with real clips:
  - add files and folders;
  - exercise play, pause, stop, next, previous, seek drag, speed, rotation, and audio normalization;
  - check shuffle, repeat, full screen, and clean shutdown during playback;
  - with two sound devices, such as a TV and a headset: pick one in **Playback > Sound Device** while a film plays, unplug it, and plug it in again. The film goes on, the sound comes from Windows' default device in between, and the status bar says both. The CI computers have no sound device, so only a person can hear this.

## Commits and Pull Requests

- Use [Conventional Commits](https://www.conventionalcommits.org/) (`feat(ui): ...`, `fix(playback): ...`, `docs: ...`).
- Keep each commit focused, warning-free, and passing all tests.
- Record user-visible changes in [CHANGELOG.md](CHANGELOG.md).

## Releasing

1. Update `<Version>` in `Directory.Build.props`.
2. Update [CHANGELOG.md](CHANGELOG.md) with the version and release date.
3. Commit, tag `vX.Y.Z`, and push the tag. `.github/workflows/release.yml` runs the vulnerability gate, build, and tests, publishes `MediaPlayer-<version>-win-x64.zip` (with `LICENSE` and `THIRD-PARTY-NOTICES.txt`) plus `SHA256SUMS.txt`, and creates the GitHub release.

## App Icon

`src/MediaPlayer/Assets/AppIcon.ico` is generated procedurally. Edit `tools/New-AppIcon.ps1` and regenerate it from the repository root with PowerShell 7+:

```bash
pwsh tools/New-AppIcon.ps1
```
