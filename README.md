# Media Player

[![CI](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml/badge.svg)](https://github.com/mkduncan/Media-Player/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![Platform: Windows 10 | Server 2025](https://img.shields.io/badge/Platform-Windows%2010%20%7C%20Server%202025-0078D6.svg)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)

A keyboard-friendly Windows (x64) desktop video player and media library browser built with C#, WinForms, LibVLC, and .NET 10. Verified on GitHub-hosted Windows Server 2025 runners; tested on Windows 10 (last manual/local clean-profile run was on `v1.3.1`); Windows 11 (x64) is expected to work but untested.

![Media Player in Dark theme playing a video alongside the playlist metadata columns](docs/images/main-window.png)

## Requirements

- **OS:** Windows 10 (1809 / build 17763+, x64). Verified on GitHub-hosted Windows Server 2025 runners; tested on Windows 10 (last manual/local clean-profile run was on `v1.3.1`); Windows 11 (x64) is expected to work but untested.
- **Runtime:** None required for release binaries (the self-contained build bundles .NET 10 and LibVLC). Building from source requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).
- **Optional — FFmpeg on `PATH`:** Stream metadata (duration, resolution, codecs, frame rate, embedded tags), video thumbnails, and playlist face-scan frame extraction use `ffprobe.exe` and `ffmpeg.exe` resolved explicitly from absolute local directories on `PATH` once at startup (the current working directory, relative/UNC `PATH` segments, and `ffmpeg.config.json` are ignored). **If FFmpeg is not installed**, playback, playlist management, filename/extension filtering, themes, and keyboard controls continue to work normally while metadata columns and thumbnail previews remain empty; Media Player shows a single dismissible banner explaining how to install FFmpeg (for example, `winget install Gyan.FFmpeg`).

## Install

1. Download `MediaPlayer-1.21.0-win-x64.zip` and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/mkduncan/Media-Player/releases) (or substitute the latest published release version).
2. Verify the archive checksum in PowerShell:

   ```powershell
   $actual = (Get-FileHash .\MediaPlayer-1.21.0-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()
   $expected = (Get-Content .\SHA256SUMS.txt).Split()[0]
   if ($actual -eq $expected) { "Checksum OK" } else { throw "Checksum mismatch: $actual != $expected" }
   ```

3. Extract the archive (containing `MediaPlayer.exe`, `LICENSE`, and `THIRD-PARTY-NOTICES.txt`) and run `MediaPlayer.exe`.

> **Note:** On the first launch of a release build, the self-contained single-file executable extracts LibVLC's native libraries into its local cache, so initial startup takes noticeably longer than subsequent launches that reuse the extracted cache.

## Features

### Playback
- Plays local video and animated-image files across 47 supported extensions (including MP4, MKV, AVI, MOV, WebM, TS, MPEG, WMV, FLV, GIF, and WebP) via LibVLC.
- Play/pause, stop, next/previous, live seek scrubbing with time preview tooltips, hover and keyboard (`,` / `.` / `Enter` / `Esc`) preview pictures above the seek bar (with FFmpeg on `PATH`; time-only without FFmpeg, showing bookmark names over bookmark ticks and upright aspect-preserved frames for rotated phone videos), keyboard/UIA-operable `Seek` slider (native `Slider` role with formatted `"mm:ss / mm:ss"` accessible descriptions), and 5 s / 30 s keyboard jumps.
- Automatic per-file playback-position resume (**Playback > Resume Playback**, enabled by default): saves playback positions in `playlist.db`, skips resume within the first 5 seconds or last 5% of a file, clears finished files on completion, and clears saved positions via **Tools > Clean Cache...** (with an option to keep remembered audio/subtitle tracks and delays).
- **Continue Watching** (**File > Continue Watching**, `Ctrl+R`): one key goes on with the video that was played last, at its place, also after a restart. After one that you have seen to its end, it is the next video of the list. When the file is not there, the player says so and offers the one that you watched before it.
- **Stop After** (**Playback > Stop After**, also in the menu of the video): playback ends after this video, or after 30, 60, or 90 minutes. The status bar says what is set, and in full screen a message on the picture. The last ten seconds get quieter, the place is kept, and the volume is as before when you play again. Windows may then put the computer to sleep as it is set up to.
- **Sound Device** (**Playback > Sound Device**, also in the menu of the video): plays the sound on a TV, a headset, or the speakers, and keeps the choice. When that device goes away, the video goes on with Windows' default device, and the sound returns when the device does; the status bar says both.
- Embedded chapter navigation (**Playback > Chapters**) with next (`Ctrl+Shift+N`), previous (`Ctrl+Shift+P`), and a chapter list; hidden automatically when the current media has no chapters.
- **Subtitles that can be read from the sofa** (`Ctrl+E`): **Picture & Sound** also sets their size from 50% to 300%, their color, and a background behind the text, for all videos. It works for text subtitles such as SRT. Subtitles with a style of their own (ASS, SSA) keep it, and subtitles that are pictures (DVD, Blu-ray) stay as they are. The video starts again at the same place after a change, because VLC reads these settings only when it starts.
- **Picture & Sound...** (`Ctrl+E` / **Playback > Picture & Sound...**): live video adjustments (**Brightness**, **Contrast**, **Saturation**, and **Gamma** via LibVLC's adjust filter), **crop presets** (`None`, `16:9`, `4:3`, `1.85:1`, `2.35:1`; cycle with `C`), **zoom-to-fill** mode (`Z`), **deinterlace mode** (`Off`, `Auto`, `Blend`, `Bob`, `Yadif`, `Yadif 2x`; **Playback > Deinterlace** or cycle with `D`), and a **10-band equalizer** with LibVLC presets and **Reset**, persisted across restarts (`SettingsVersion = 11`).
- Variable playback speed (`0.25×` to `4×`), volume control with mute (exposing `"Volume <N>%"` / `"Muted"` in accessible description and UIA `HelpText`), **Volume normalizer** (LibVLC dynamic `normvol`) or **ReplayGain** track-tag normalization, subtitle track selection & external subtitle loading (`Ctrl+Shift+T`, covering 25 LibVLC-supported formats such as `.srt`, `.ass`, `.ssa`, `.vtt`, `.sub`, `.idx`, and `.smi`, with optional automatic local sidecar loading enabled by default in **Playback > Subtitles** for exact stems, language/variant suffixes, `Subs/` / `Subtitles/` subfolders, and user-configured **Extra Subtitle Folders...**), audio track selection (**Playback > Audio Track**), per-file remembered audio/subtitle tracks and timing delays (restored across restarts and moves via `MediaTrackPreferences` in `playlist.db`; **Playback > Remember Track Preferences** turns this off), a preferred audio and subtitle language for files that you have not opened before (**Playback > Audio Track > Preferred Audio Language**, **Playback > Subtitles > Preferred Subtitle Language**), and video rotation in 90° steps.
- **Find in Subtitles** (**Playback > Find in Subtitles...**, `Ctrl+Shift+L`): lists every line of the subtitles with its time, for each track of the video and for loaded `.srt`, `.vtt`, `.ass`, and `.ssa` files. Type a word, press Enter, and the video jumps to where it is said; the window stays open. Subtitles inside the video need FFmpeg on `PATH`; subtitles that are pictures cannot be searched.
- **Bookmarks** (**Playback > Bookmarks**): add named per-file bookmarks at the current playback time (`Ctrl+D`), see bookmark tick markers along the seek bar, with the name and time in the window above the bar when the mouse is over a tick (elsewhere it names the chapter) (contrast-checked at `>= 3:1` across every theme and high contrast; toggle via **Playback > Bookmarks > Show Seek Bar Bookmark Ticks**), read the nearest bookmark from the `Seek` slider's accessible description / UIA `HelpText`, step between them with **Next Bookmark** (`F2`) and **Previous Bookmark** (`Shift+F2`) with UIA navigation announcements, list and jump to them from **Playback > Bookmarks**, jump/rename/delete them in the accessible **Manage Bookmarks...** dialog (`Ctrl+Shift+B`), fill them from the file's own chapters (**Import Chapters as Bookmarks**), or export them as embedded chapters via **Export Bookmarks as Chapters...** (FFmpeg `-c copy` to a new file copy, leaving the original untouched; the progress is shown, and **Cancel Export** stops it without leaving a partial file). Bookmarks, resume positions, and remembered track preferences are stored in `playlist.db` (`user_version = 11`) keyed by both file path and a lightweight version 2 content fingerprint (file size plus SHA-256 of 64 KiB samples at the start, 25%, 50%, 75%, and end; legacy `v1:` rows re-key on next open without loss) so they automatically reattach when a video is moved or renamed (and copy independently when a duplicate file exists alongside the original, so neither file takes the other's bookmarks), are recovered when a damaged `playlist.db` is rebuilt, and are cleared via **Tools > Clean Cache...** (with a checkbox to keep remembered track preferences).
- **Phone videos the right way up:** the rotation and mirror display matrix that a phone writes into MP4, MOV, M4V, and 3GP videos (including mirrored front-camera clips) are honoured on the screen, in still pictures, after exact jumps, in thumbnails, and above the seek bar, including with **Playback > Rotation** applied on top.
- **Exact jumps:** while paused, **Go to Time** (`Ctrl+G`, to the millisecond), a bookmark and a chapter show the first frame at or after that time, checked against FFmpeg. Without FFmpeg, or in the last few frames of a file, VLC may stop a few frames beside it.
- **Playback tools:** single-frame stepping while paused, forward (**Playback > Frame Step**, `E`) and, with FFmpeg on `PATH`, back (**Playback > Frame Step Back**, `Shift+E`), atomic non-overwriting PNG still-frame capture into a configurable folder (**Playback > Save Still Frame**, `Shift+S`, **Set Still Frame Folder...**), **A–B repeat** (**Playback > A-B Repeat**, `Shift+A` / `Shift+B` / `Shift+C`, survives seeks inside the loop and clears on file change), **Save Clip...** (**Playback > Save Clip...**, enabled when A and B are marked or the list of clips is not empty: writes the A–B part to a new file via FFmpeg stream copy with audio tracks, embedded subtitles, cover picture, and rotation preserved after showing where the key-frame start falls, or re-encodes video from A with **Exact start (slower)**; keeps MP4/M4V/MOV/MKV and saves other videos as MKV; refuses raw streams and picture files; external subtitle files beside the video are not included; a text subtitle that is on the screen at A begins with the clip; **Add to List** collects several ranges of a video, and **Save All...** writes them as numbered files into one folder, or, with **One file with all of them**, one after another into one file with a chapter for each, without encoding the video again where that is possible), and subtitle/audio delay in 50 ms steps (**Playback > Timing & Delay**, `G`/`H`, `J`/`K`, `Shift+D`, shown in the status bar, remembered per file in `playlist.db` across file changes and restarts, and reset to 0 ms with `Shift+D`).
- **The mouse on the video:** a double click turns full screen on and off, the wheel changes the volume in steps of 5, and a right click, or `Shift+F10`, opens a menu with play and pause, previous and next, when to stop, the sound track and device, the subtitles, the aspect ratio, and full screen. The pointer goes away when it has not moved for three seconds while a video plays.
- **Full screen** (`F`, `F11`, or a double click on the video): the picture takes the whole screen. The controls lie above its lower edge while the mouse moves or one of them has the keyboard focus, and go away three seconds later; `Tab` brings them back. Messages such as the volume appear in a corner of the picture for two seconds. The controls stay for someone who uses a screen reader, or who has told Windows to show notifications for longer than five seconds, and the messages then stay as long as Windows says.
- **Media keys and Windows' media controls:** the play, pause, next, previous, and stop keys of a keyboard or a headset work while another program is in front, and Windows shows the video in its own media controls with title, place, and length. That means that **the name of the video can be seen there and on the lock screen**. **View > Show in Windows Media Controls** turns it off; then the keys work only while the player is in front.
- **Larger text** (**View > Text Size**): the playlist and every dialog at up to 150%; the choice is saved.
- Fit-to-window, stretch-to-fill, original-size, and full-screen display modes.
- Shuffle all, random, repeat one, and repeat all modes with right-click and keyboard (`Shift+F10` / `Apps`) mode pickers, plus a FIFO **Play Next Queue** (`Q`, playlist context menu, and **Playback > Play Next Queue**) that plays queued entries next without changing the visible playlist order or filter.
- Automatic failure recovery: unplayable files are skipped after a brief status notice, and playback stops after consecutive failures rather than looping indefinitely.

### Playlist and Library
- **File > Relink Moved Folder...** finds folders that are missing and, once you choose where such a folder is now, updates every playlist entry, bookmark, resume position, record of what was seen, and remembered track at once.
- Add individual files (`Ctrl+O`), entire folders recursively (`Ctrl+Shift+O`), or drag and drop files, folders, and playlists onto the window. Additions made while a scan is already running are queued automatically and processed when the current scan finishes.
- **Watched folders** (**Tools > Watched Folders...**): new files in the local folders you choose appear in the playlist by themselves. Files that are gone stay in it, marked **(missing)**, and what you remove stays out.
- Background folder enumeration and `ffprobe` scanning with live progress, cancellation (`Tools > Cancel Background Task`), and per-volume SQLite caching so rescans only probe new or changed files.
- **What was seen:** the list shows for each video whether it is **New**, **Half seen** (with how far, and a bar for it), or **Seen**, and the day it was last played. Both can be sorted and filtered (`seen:half`, `played:2026-12`); a video that you play stays in the filtered list until you change the filter. A video is seen when it was played to its end or into its last 5%, and one that is watched again is half seen until then. **Mark as Seen** and **Mark as New** in the menu of the list change it for all selected videos, and `Ctrl+Z` takes that back. Only videos played with version 1.21.0 or later are known as seen; before, only the place in a half seen one was kept.
- **An order of your own:** drag videos in the list to another place, or move them with `Alt+Up` and `Alt+Down`, one or several at once, with undo. The list keeps this order as **View > Sort By > Own Order** beside the sortings by column, across restarts and after **Relink Moved Folder...**. New videos go to its end.
- Persistent playlist restoration from `playlist.db` at startup, kept in sync when adding files, removing single or multi-selected entries (`MultiSelect = true`, `Shift`/`Ctrl` selection, `Delete`), undoing/redoing removals, moves, marks as seen or new, or clear (**Undo `Ctrl+Z`** / **Redo `Ctrl+Y`**), or clearing the playlist (**File > Clear Playlist...** — clearing or replacing the playlist never deletes stored face subjects; use **Tools > Clear Face Data...** for face-data deletion).
- Open and save **M3U**, **M3U8**, **XSPF**, and **JSON** playlists with local-only path validation (rejecting UNC, `file://host`, device, and extended paths), atomic writes, 16 MB / 100,000-entry limits with truncation reporting, privacy-preserving JSON export (`face_*` metadata omitted unless opted in), and portable bookmark export/import (in **JSON** and in **XSPF** `<extension>` elements under `https://github.com/mkduncan/Media-Player/ns/xspf/1`, keyed by content fingerprint and verified backward-compatible with `v1.9.0` XSPF import).
- **21 columns by default** and **44 in the extended view** (**View > Show All Metadata Columns**), extracted via `ffprobe`: default columns are **Display Name**, **Duration**, **Resolution**, **Has Audio**, **Seen**, **Last Played**, **Video Codec**, **Audio Codec**, **File Size**, **Title**, **Artist**, **Album**, **Genre**, **Comment**, **Frame Rate**, **Format**, **Filename**, **Extension**, **Directory**, **Face Subjects**, and **Probe Error**; the extended view includes those 21 plus 23 additional columns (exact millisecond duration, pixel dimensions, aspect ratio, pixel format, bitrates, audio channels/sample rate, file path, exact byte size, timestamps, file hash, thumbnail path, scan stats, unique subject count, face-scan hash, and full metadata).
- Show, hide, reorder (drag headers, **View > Columns > Move Column Left / Move Column Right**, column header context menu, or `Ctrl+Shift+Left` / `Ctrl+Shift+Right`), resize, and multi-level sort columns (up to 3 sort keys) from either column headers or keyboard menus (**View > Sort By**, **View > Columns**). Display order, hidden columns, and logical column widths are persisted across sessions (`SettingsVersion = 5`), and **View > Reset Columns** restores defaults (preserving or resetting widths via **View > Columns**). The visible (and filtered) playlist order is always the play order.
- **Details**, **Thumbnails**, and **Hidden** playlist views (**View > Playlist View**), with visible-first background thumbnail generation, on-scroll reload of evicted rows, and an LRU-bounded 2 GB on-disk cache.
- Built-in **Database Viewer** (**Tools > Database Viewer...**) with full metadata search (including indexed face-subject tags) and CSV export.

### Filter Syntax (`Ctrl+F`)

Press `Ctrl+F` to focus the filter input and choose a target column (or **All fields**) in the field dropdown.

- **Clause separators:** Separate arbitrary AND-clauses with a semicolon (`;`), e.g. `codec:h264; res:1920; gender:female`. Alternatively, write two or more recognized space-separated `tag:value` clauses starting at the beginning of the query to preserve multi-word values inside each tag, e.g. `gender:female race:east asian age:25-40`.
- **Matching & case rules:** Text fields use case-insensitive substring matching. Face-attribute filters match confident predictions by default, support numeric age ranges/comparators (`age:25-40`, `age:>=30`, `age:<18`), gender aliases (`f`/`female`/`woman`, `m`/`male`/`man`), and race/ethnicity aliases (`se asian` ↔ `southeast asian`, `latino`/`hispanic` ↔ `latino/hispanic`, `asian`). Query abstained attributes explicitly with `uncertain`, `age:uncertain`, `gender:uncertain`, or `race:uncertain`, or append `include:uncertain` to widen a query (standalone `include:uncertain` matches items with any uncertain attribute).
- **Unknown tags:** A `foo:bar` token whose tag name is not recognized below is treated as a literal substring search in the currently selected filter field rather than failing.
- **Recognized tags and aliases:**

| Target Field | Tags / Aliases |
| --- | --- |
| Display Name | `name`, `display`, `displayname` |
| Title | `title` |
| Artist | `artist` |
| Album | `album` |
| Genre | `genre` |
| Comment | `comment` |
| Filename | `file`, `filename` |
| Directory | `dir`, `directory`, `folder` |
| File Path | `path` |
| Extension | `ext`, `extension` |
| Container Format | `format`, `container` |
| Video Codec *(also checks Audio Codec)* | `codec`, `vcodec`, `video` |
| Audio Codec *(also checks Video Codec)* | `acodec`, `audio` |
| Resolution | `res`, `resolution` |
| All Metadata (`key=value`) | `meta`, `metadata`, `tag`, `facehash`, `scanhash` |
| Face Subjects *(also checks Race aliases)* | `subject`, `subjects`, `person`, `people`, `face`, `faces` |
| Subject Age / Range | `age`, `ages` |
| Subject Gender | `gender`, `genders`, `sex` |
| Subject Race / Ethnicity | `race`, `races`, `ethnicity` |
| Seen *(`new`, `half seen`, or `seen`, also only the beginning of it)* | `seen`, `watched` |
| Last Played *(a day or a part of one such as `2026-12`, with `<`, `<=`, `>`, or `>=` before it, or `today`, `yesterday`, `never`)* | `played`, `lastplayed` |
| Abstention Modifier | `include:uncertain` |

### Desktop Integration and Polish
- Single instance per Windows user: opening files from Explorer or "Open with" forwards them to the running window over a current-user named pipe with bounded reads.
- Five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**) meeting WCAG 2.2 AA contrast targets (`>= 4.5:1` normal text, `>= 3:1` large text / UI components, checked by an independent relative-luminance formula including live dialogs), plus automatic Windows High Contrast adaptation (`SystemColors` across forms, owner-drawn controls, menus, and dialogs, switching live on `SystemEvents.UserPreferenceChanged` without overwriting your saved custom theme), matching Windows title bars, menus, scroll bars, headers, flat input borders, and DPI-crisp procedural vector icons.
- Persistent window geometry, splitter position, theme, volume, playback preferences, filter, column order/visibility/widths, multi-column sort order, and playlist entries.
- Full keyboard navigation with accessible names, formatted seek announcements, and tab-order verification (see [docs/accessibility.md](docs/accessibility.md)), plus automatic quarantine and recovery for open-time and post-open corrupt SQLite databases with a status-bar notification.
- Optional on-device face analysis (off by default, gated behind a first-use consent dialog): MIT-licensed OpenCV **YuNet** live face detection and Apache-2.0 OpenCV **SFace** playlist subject scanning, persistent subject management (**Tools > Manage Face Subjects...**), optional calibrated age/gender/race estimation with honest `"uncertain"` abstention, Windows DPAPI encryption of stored embeddings, and one-click **Tools > Clear Face Data...** (see [Face Analysis](#face-analysis) and [Privacy and Legal](#privacy-and-legal)).

## Screenshots

### Playlist Face Subjects Column (Calibrated Age Ranges & Grouping)
![Playlist Face Subjects column displaying unique subjects, calibrated age ranges, and confidences across synthetic studio clips](docs/images/face-subjects.png)
*(Rendered using synthetic AI-generated studio portraits — see [docs/images/PROVENANCE.md](docs/images/PROVENANCE.md) for generator, model, date, prompts, and licence details. The current repository tree contains no real-person photographs.)*

### Thumbnail View and Metadata Filtering (`codec:h264`)
![Thumbnail view showing generated video thumbnails filtered by codec:h264](docs/images/thumbnails-filter.png)

### Light Theme and Library Metadata
![Media Player in Light theme showing themed title bar, crisp input borders, metadata columns, and live playback](docs/images/light-theme.png)

### Keyboard Shortcuts Reference (`F1`)
![Keyboard Shortcuts dialog captured when 19 grouped keyboard bindings existed; the app dialog and table below list all 56](docs/images/keyboard-shortcuts.png)

## Keyboard Shortcuts

Press **F1** inside the app to open the shortcut reference. The table below matches `Help > Keyboard Shortcuts...` (`MainForm.KeyboardShortcuts`) one-to-one:

| Group | Keys | Action |
|---|---|---|
| Playback | `Space` or `Ctrl+P` | Play / pause |
| Playback | `Ctrl+Shift+S` | Stop |
| Playback | `N` or `Ctrl+N` | Next |
| Playback | `P` or `Ctrl+B` | Previous |
| Playback | Media keys | Play / pause, stop, next, previous |
| Playback | `Left` / `Right` | Seek 5 seconds |
| Playback | `Shift+Left` / `Shift+Right` | Seek 30 seconds |
| Playback | `, / .` | Preview seek bar position (on Seek bar; Enter to jump, Esc to close) |
| Playback | `[` / `]` | Slower / faster |
| Playback | `Up` / `Down` | Volume (`Ctrl+Up` / `Ctrl+Down` in the playlist, also `Left` / `Right` on the volume bar) |
| Playback | `M` | Mute |
| Playback | `Ctrl+Shift+N` | Next chapter |
| Playback | `Ctrl+Shift+P` | Previous chapter |
| Playback | `Ctrl+E` | Picture & Sound |
| Playback | `C` | Cycle crop preset |
| Playback | `Z` | Toggle zoom to fill |
| Playback | `D` | Cycle deinterlace mode |
| Playback | `E` | Step forward one frame (while paused) |
| Playback | `Shift+E` | Step back one frame (while paused, needs FFmpeg) |
| Playback | `Shift+S` | Save still frame (PNG) |
| Playback | `Shift+A` | Mark A-B repeat start (A) |
| Playback | `Shift+B` | Mark A-B repeat end (B) |
| Playback | `Shift+C` | Clear A-B repeat |
| Playback | `Ctrl+Shift+T` | Load subtitle file |
| Playback | `Ctrl+Shift+L` | Find a line in the subtitles |
| Playback | `G / H` | Subtitle delay -50 ms / +50 ms |
| Playback | `J / K` | Audio delay -50 ms / +50 ms |
| Playback | `Shift+D` | Reset subtitle and audio delays |
| Playback | `Ctrl+D` | Add bookmark |
| Playback | `Ctrl+G` | Go to time |
| Playback | `Ctrl+Shift+B` | Manage bookmarks |
| Playback | `Ctrl+Shift+F` | Find bookmark in library |
| Playback | `Ctrl+Left` / `Ctrl+Right` | Scroll long bookmark names (Left / Right for small steps in Manage Bookmarks) |
| Playback | `Shift+Home` / `Shift+End` | Jump to start / end of bookmark name (in Manage Bookmarks) |
| Playback | `F2` | Next bookmark |
| Playback | `Shift+F2` | Previous bookmark |
| View | `F` or `F11` | Full screen |
| View | `Esc` | Leave full screen |
| View | `Tab` | Show the controls (in full screen) |
| View | `Shift+F10` | Menu of the video |
| Playlist | `Ctrl+F` | Focus playlist filter |
| Playlist | `Enter` | Play the selected file |
| Playlist | `Delete` | Remove the selected file |
| Playlist | `Alt+Up` / `Alt+Down` | Move the selected videos up / down in the playlist |
| Playlist | `Ctrl+Z` | Undo playlist edit |
| Playlist | `Ctrl+Y` | Redo playlist edit |
| Playlist | `Q` | Queue selected file to play next |
| Playlist | `Ctrl+Shift+Q` | Manage Play Next queue (reorder or remove) |
| Playlist | `Ctrl+Shift+Left` | Move playlist column left |
| Playlist | `Ctrl+Shift+Right` | Move playlist column right |
| Files | `Ctrl+R` | Continue the video that was played last |
| Files | `Ctrl+O` | Add files |
| Files | `Ctrl+Shift+O` | Add a folder |
| Files | `Ctrl+L` | Open a playlist |
| Files | `Ctrl+S` | Save the playlist |
| Help | `F1` | Keyboard shortcuts |

Single-key shortcuts are ignored while typing in the filter input, arrow/typing keys are preserved when the filter-field `ComboBox` has focus, `Left`/`Right` navigate thumbnails rather than seeking when Thumbnails view has focus, and a button with the keyboard focus takes `Space` and `Enter` while the arrow keys stay with the video. On the volume bar `Left`/`Right` change the volume.

## Build from Source

Requires Windows 10 (1809+, x64; Windows 11 x64 is expected to work but untested) and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
# Build (warnings are errors)
dotnet build MediaPlayer.sln

# Run the full test suite (0 skipped; exact counts and coverage reported by CI)
dotnet test MediaPlayer.sln

# Run unit/UI/database tests without cached ONNX models, 25k UI scale, or exe smoke launches
dotnet test MediaPlayer.sln --filter "Category!=FaceModels&Category!=Scale&Category!=Smoke"

# Run the application
dotnet run --project src/MediaPlayer

# Publish a self-contained single-file win-x64 build to artifacts/publish/win-x64/
dotnet publish src/MediaPlayer -c Release -p:PublishProfile=win-x64
```

The build enforces warnings as errors, central package management with transitive pinning (`Directory.Packages.props`), code-style analyzers (`.editorconfig`), checked arithmetic (`CheckForOverflowUnderflow`), deterministic builds, single-file hazard analysis, and NuGet vulnerability auditing at all severities. See [CONTRIBUTING.md](CONTRIBUTING.md) for development guidelines, [docs/architecture.md](docs/architecture.md) for a technical overview, [docs/accessibility.md](docs/accessibility.md) for accessibility checks, and [docs/manual-testing.md](docs/manual-testing.md) for manual verification records on Windows.

## Data Storage and Cache Management

All user data is stored per Windows user under `%LocalAppData%\MediaPlayer\` (which can be overridden with the `MEDIAPLAYER_DATA_DIR` environment variable):

| Path | Contents |
|---|---|
| `settings.json` | Window layout, theme, column order/visibility/widths, sort stack, consent flag, and playback/picture/crop/deinterlace/equalizer/snapshot/bookmark-tick/subtitle (including their size and colors, and extra local subtitle folders) preferences, whether Windows' media controls show the video, and the watched folders (`SettingsVersion = 11`) |
| `watched-folders.json` | The files of the watched folders that have been in the playlist, so that a file you removed is not added again |
| `playlist.db` | SQLite (`user_version = 11`) index of persistent playlist entries, `PlaybackPositions` resume timestamps, `WatchHistory` (which videos were seen, and when they were last played), `OwnOrder` (the order that you gave the list), per-file `Bookmarks`, and `MediaTrackPreferences` (per-file audio/subtitle tracks and delays; all but `OwnOrder` keyed by file path plus a `v2` `ContentFingerprint` of file size and SHA-256 of 64 KiB samples at the start, 25%, 50%, 75%, and end for rename/move reattachment; legacy `v1:` rows re-key on next open; surviving bookmarks, resume positions, records of what was seen, the own order, and track preferences are recovered when quarantining a corrupt database), indexed face-scan hashes/summaries, and `FaceSubjects` / `VideoFaceSubjects` tables storing DPAPI-encrypted embeddings (legacy plaintext blobs automatically re-encrypted on upgrade; subject names/summaries stored as plaintext for local search), subject names, merges, and structured attribute columns |
| `DiskCache\*_cache.db` | Per-volume media probe, directory scan, and face-scan metadata cache (SQLite; WAL locally, TRUNCATE on network paths) |
| `thumbnails\` | Cached PNG thumbnails, LRU-capped at 2 GB, plus on-demand seek-bar preview PNGs under `thumbnails\seek\` (LRU-capped at 200 MB, cleaned by **Tools > Clean Cache...**) |
| `Models\` | Optional face-analysis ONNX models (`face_detection_yunet_2023mar.onnx`, `face_recognition_sface_2021dec.onnx`, and on-demand `genderage.onnx`, `det_10g.onnx`, `w600k_r50.onnx`, `fairface_ethnicity.onnx`), downloaded only after explicit opt-in and consent |
| `FaceAnalysisSnapshots\` | Temporary `scan_*` BMP frames streamed one at a time during offline playlist face scans (live analysis captures strictly in memory and writes zero files here); deleted immediately after processing each frame and swept unconditionally on startup |
| `Logs\` | Rotating application logs (**Help > Open Log Folder**) |

Use **Tools > Clean Cache...** to prune missing entries, clear saved playback positions, what was seen, and bookmarks, or delete scan caches and thumbnails (keeping settings and models). Use **Tools > Clear Face Data...** to cancel any active face scan or live analysis loop and clear all stored face subjects, custom names, DPAPI-encrypted embeddings, `face_*` metadata tags across `playlist.db` and volume caches (`PRAGMA secure_delete = ON`, `VACUUM`, and verified `PRAGMA wal_checkpoint(TRUNCATE)`), quarantined `*.corrupt.*` database copies, and temporary snapshots in one action without touching your video files or playlists (note: filesystem deletion does not overwrite raw disk sectors, SSD wear-leveling blocks, OS shadow copies, or previously exported JSON playlists / CSV files). Corrupt SQLite database files are quarantined automatically (`.corrupt.<timestamp>`) and recreated with a status notice. Deleting `%LocalAppData%\MediaPlayer\` resets the application completely.

## Face Analysis

All face-analysis features are **off by default**, gated behind a first-use consent dialog (enforced across upgrades via `SettingsVersion = 4`), and run strictly on your local CPU (`CPUExecutionProvider`). No model files are downloaded unless you explicitly opt in and confirm consent. Every switch is independent:

- **Live detection and tracking (`View > Enable Face Detection`):** Captures video frames on the UI thread strictly **in memory** via Win32 `PrintWindow` (writing **zero** temporary PNG files to disk) with a black-frame check that logs and displays a warning after 5 consecutive black frames (which can occur under Direct3D/hardware-decoded video surfaces unreadable by `PrintWindow`). Runs OpenCV Zoo's MIT-licensed **YuNet** detector (`face_detection_yunet_2023mar.onnx`, ~233 KB; automatic offline fallback to cached `det_10g.onnx`) via `FacialAnalyzer.CreateForLiveAnalysis` with EMA box smoothing, per-track quality gating and sliding-window attribute pooling, `"?"` labels for uncertain overlay estimates, and periodic throughput logging to `Logs\app.log`.
- **Automated playlist-wide unique-subject scanning (`Tools > Scan Playlist for Faces`, `Tools > Rescan Playlist for Faces`, & `View > Auto-Scan Added Videos for Faces`):**
  - Uses **MIT YuNet** + **Apache-2.0 OpenCV SFace** (`face_recognition_sface_2021dec.onnx`, ~37 MB, 128-d embeddings) by default — **no playlist scan requires a non-commercial research model** (and missing recognition models fail cleanly rather than falling back to a color histogram).
  - Normalizes video geometry and color spaces during `ffmpeg` extraction (Display Matrix rotation, anamorphic SAR, cinema letterbox matte stripping, HDR10 PQ/HLG tone-mapping via `zscale + tonemap=hable`, and full-range YUV), scales frame budgets with duration (up to 300 frames on multi-hour clips), streams 3-frame consecutive bursts across a **temporal span of `>= 95%` of total duration** on `>= 30 s` clips (recorded in `face_scan_coverage`; note this is span rather than continuous density, ~1% of frames at 3 hours, with each BMP disposed immediately to hold `<= 1` live `Bitmap` in memory), uses `AdaptiveFrameSelector` uniform thinning on `< 30 s` / unknown-duration clips, and falls back to uniform SDR decode on error or timeout.
  - Scores every face on a fixed `112×112` aligned chip with 2×2 area averaging (`FaceQualityScorer`), builds adaptive-gap shot boundaries and two-stage within-shot tracklets (`FaceTrackletBuilder`), clusters quality-gated core tracklets with a weighted 10th-percentile anti-chaining guard and minimum subject evidence (`FaceSubjectClusterer`), and orders subjects by screen time descending then first appearance ascending.
  - **Subject Manager (`Tools > Manage Face Subjects...`):** Inspect, rename, and merge subjects stored in `playlist.db`. Subjects remain **scoped to one video by default** (`View > Link Face Subjects Across Videos` is off by default); custom names and merges survive re-scans (including `v1.2` ArcFace 512-d → `v1.3+` SFace 128-d upgrades via deterministic per-video relinking) without ordinal key reuse or sample-count inflation.
  - **Fast partial content hash (`face_scan_hash`):** Hashes file byte length plus the first, middle, and last 64 KB chunks (plus scanner version, enabled modules, and pinned detector/recognition/label-set versions) so moving, renaming, or touching unchanged videos skips re-scanning immediately while content edits invalidate automatically.
- **Optional age and gender estimation (`View > Estimate Age and Gender`, off by default):** Combines calibrated FairFace age/gender heads with InsightFace `genderage.onnx` via a temperature-scaled log-linear gender ensemble (`0.74 * logP_FairFace + 0.26 * logP_GenderAge`) and derives age ranges from the pooled 9-bucket CDF (central 80% interval, with confidence equal to the probability mass inside the range; a weighted-quantile fallback applies only when scalar-age `genderage.onnx` fallback observations lack bucket probabilities).
- **Optional race/ethnicity classification (`View > Estimate Race / Ethnicity`, off by default):** Evaluates FairFace's 7-class race/ethnicity head (`White`, `Black`, `Latino/Hispanic`, `East Asian`, `Southeast Asian`, `Indian`, `Middle Eastern`) from 5-point similarity-aligned `224×224` face chips (`ArcFaceScaled`, `zoom = 1.15`). Race output is strictly gated on this toggle. Subjects whose faces fail the quality gate emit `"uncertain"` instead of guessing.

### Evaluation & Benchmarks (`tools/FaceEval`)

The `v1.3.1` benchmark harness (`tools/FaceEval`) downloads commit-pinned `HuggingFaceM4/FairFace` Parquet validation files (`revision = 54d573cdb8b5af490ba8da9da2799628f6e5c496`, CC-BY-4.0) verified by default against committed [`tools/FaceEval/fairface-source-checksums.json`](tools/FaceEval/fairface-source-checksums.json) (`2,342` source files), enforces strictly disjoint calibration (`0..699`), test (`700..1399`), and `pairs_cal` (`80` identities / `49,928` impostor pairs) splits, embeds clean-tree `Provenance` in every JSON record (refusing `--write-json` on dirty trees), reports 95% Wilson/bootstrap confidence intervals and warm multi-repetition timing (separating decode from inference), enforces restored `>= v1.2.0` accuracy floors (`21` thresholds, ECE ceilings `0.08`/`0.06`, gender coverage `>= 0.85`), and routes `--grouping-real` through `PlaylistFaceScanner` on `32 s+` seek-burst clips.

Headline `v1.3.1` results (clean commit `7affb4d`, `CPUExecutionProvider`; **provisional single-machine local measurement on 2026-12-07, Honor MagicBook Intel Core i5-1135G7 4 physical cores / 8 logical threads, Windows 10 Pro `10.0.19045`**, backed by committed [`docs/eval/v1.3.1.json`](docs/eval/v1.3.1.json) and [`docs/eval/v1.3.1-live-config.json`](docs/eval/v1.3.1-live-config.json), verified against these docs by `FaceEvalHarnessTests`):

- **Detection (`IoU >= 0.50`, 70 synthetic multi-scale FairFace collages / 150 faces / 10 negative scenes):** Offline tiled YuNet **85.7% F1** (`83.5%` precision, `88.0%` recall, `0` negative FPs, `3.22 FPS` warm median over 5 reps); live single-pass YuNet **77.2% F1** (`86.1%` precision, `70.0%` recall, `0` negative FPs, `12.16 FPS` isolated inference over 3 reps).
- **Attributes (held-out full-frame `FairFace 1.25`, `699/700` detected, `684` quality-eligible):**
  - **Gender (2-class ensemble):** **97.0%** selective accuracy @ `91.1%` coverage (`94.4%` eligible / `92.4%` E2E top-1, **ECE `0.006`**)
  - **Race / Ethnicity (7-class):** **81.1%** selective accuracy @ `74.8%` coverage (`71.1%` eligible / `69.5%` E2E top-1, **ECE `0.033`**)
  - **Age (9-bucket pooled CDF):** **62.8%** selective accuracy @ `85.0%` coverage (`60.2%` eligible / `58.9%` E2E top-1, `96.9%` eligible / `94.8%` E2E ±1 bucket, **MAE `4.72 yr`**, **ECE `0.028`**)
- **Grouping & Video Edge Cases (`PlaylistFaceScanner` on `32 s+` synthetic clips):** Both default Apache-2.0 SFace (`1.28 FPS`, `pairs_cal` 0.1% FMR threshold `0.391`) and optional ArcFace (`1.11 FPS`, 0.1% FMR threshold `0.208`) reached `100.0%` Pairwise/BCubed F1 (`12/12` Pred/True, `0` unmatched, `0` dropped, `0` spurious) and **`5/5`** geometry/color-space edge cases (`rotated_90`, `anamorphic_sar`, `letterboxed`, `hdr10_pq`, `fullrange_yuv`). *(Caveat: synthetic single-portrait clips saturate at 100% and do not discriminate hard unconstrained cinema footage.)*

Full confidence intervals, `v1.2.0` → `v1.3.0` → `v1.3.1` one-change-at-a-time ablations (including the recovered `v1.3.0` pose-cliff regression), per-race gender parity tables, 50k-pair FMR sweeps, and methodology are in [docs/face-analysis.md](docs/face-analysis.md) and [docs/decision-log.md](docs/decision-log.md).

### Model Downloads, Verification, and Third-Party Model Licenses

- **Fail-closed SHA-256 verification:** Every downloaded or extracted model is verified against a hardcoded SHA-256 digest before atomic caching in `%LocalAppData%\MediaPlayer\Models\` and verified uncached via `FaceOnnxModelManager.VerifyModelFileStrict` inside every `FacialAnalyzer.Load*`, `YuNetFaceDetector`, `ScfrdFaceDetector`, and `FaceEval` session open. Unknown filenames and digest mismatches fail closed.
- **OpenCV Zoo YuNet (`face_detection_yunet_2023mar.onnx`, ~233 KB):** **MIT License**, pinned to immutable commit `48b10fa505aeb51fbd127fc60a5c660040e823b7` (https://github.com/opencv/opencv_zoo). Downloaded when **Enable Face Detection** or **Scan Playlist for Faces** is used.
- **OpenCV Zoo SFace (`face_recognition_sface_2021dec.onnx`, ~37 MB):** **Apache-2.0 License**, pinned to immutable commit `48b10fa505aeb51fbd127fc60a5c660040e823b7` (https://github.com/opencv/opencv_zoo). Default recognition model for **Scan Playlist for Faces**; no playlist scan requires a non-commercial model.
- **InsightFace `buffalo_l` (`genderage.onnx`, fallback `det_10g.onnx`, optional `w600k_r50.onnx`, ~288 MB GitHub Release archive):** Distributed for **non-commercial research purposes only** (https://github.com/deepinsight/insightface). Downloaded **only** if **Estimate Age and Gender** is explicitly enabled. Download availability depends on upstream GitHub Release hosting; SHA-256 checks prevent silent substitution.
- **FairFace (`fairface_ethnicity.onnx`, ~81 MB / `85,160,429` bytes, GitHub Release asset):** Neither upstream repository (https://github.com/joojs/fairface nor https://github.com/yakhyo/fairface-onnx) publishes a software or model license; under default copyright law no explicit license grant exists—evaluate legal suitability before commercial use or redistribution. Downloaded **only** if **Estimate Race / Ethnicity** or **Estimate Age and Gender** is explicitly enabled.

## Privacy and Legal

- **Local-only processing:** All face detection, embedding extraction, clustering, and demographic estimation runs locally on your CPU via ONNX Runtime. Media Player never transmits video frames, face crops, embeddings, subject names, or metadata to any remote server. (Network traffic occurs only after opt-in and consent when downloading a missing verified ONNX model.)
- **Opt-in, first-use consent, and scoped by default:** Every face-analysis toggle (`Enable Face Detection`, `Estimate Age and Gender`, `Estimate Race / Ethnicity`, `Auto-Scan Added Videos for Faces`, and `Link Face Subjects Across Videos`) defaults to **off**, and a first-use consent dialog explains storage, clearing, model licences, and legal responsibilities before any download or scan starts (including for upgraded `v1.2` profiles via `SettingsVersion = 4`). Even when playlist scanning is run, subjects remain scoped to individual videos unless you explicitly opt in to cross-video linking.
- **Encrypted embeddings, zero-disk live analysis, and verified local clearing:** Stored face embeddings in `playlist.db` are encrypted at rest for your Windows user account via Win32 `CryptProtectData` P/Invoke (current-user scope; `playlist.db` `user_version = 4` automatically re-encrypts any legacy `v1.0–v1.2` plaintext embedding blobs and runs `VACUUM` once on upgrade, while subject names and summary text remain plaintext for local filtering). JSON playlist exports omit `face_*` tags unless explicitly opted in; live analysis captures frames strictly in memory without writing temporary PNG files to disk. Removing a video from the playlist removes its video-face links without destroying unrelated subjects; clearing or opening a playlist preserves stored face subjects. **Tools > Clear Face Data...** cancels any active face scan or live loop, clears stored face rows and `face_*` tags (`PRAGMA secure_delete = ON`, `VACUUM`, verified `PRAGMA wal_checkpoint(TRUNCATE)`, `*.corrupt.*` deletion, and snapshot cleanup), and surfaces any errors (note: filesystem deletion does not overwrite raw disk sectors, SSD wear-leveling blocks, OS shadow copies, or previously exported JSON playlists / CSV files).
- **Legal and regulatory compliance (user responsibility):** Automated biometric identifiers (face embeddings) and demographic inference (age, gender, race/ethnicity) are regulated or prohibited in certain jurisdictions and contexts—including **Article 5(1)(g) of the EU AI Act** (which restricts biometric categorization systems inferring sensitive traits such as race or ethnicity in covered use cases) and the **Illinois Biometric Information Privacy Act (BIPA)** (which governs collection, retention, written notice, and informed consent for faceprints/biometric identifiers). Media Player provides these optional capabilities strictly as local, opt-in desktop tools; **you are solely responsible** for determining whether enabling face recognition or demographic estimation is lawful in your jurisdiction and for obtaining any required notice or consent before scanning footage containing identifiable people.

## Known Limits

- **Local files only:** Media Player intentionally rejects network URLs, UNC paths (`\\server\share`), device paths (`\\.\`), and extended namespaces (`\\?\`) in playlists and path validation.
- **CPU-only face analysis:** ONNX Runtime runs strictly on CPU (`CPUExecutionProvider`); DirectML GPU acceleration is not bundled.
- **Cache tools & folder scanning:** **Tools > Clean Cache...** and **Cache Statistics** inspect fixed local drives only; recursive folder discovery stops at depth 20 and skips reparse points (symlinks/junctions) and protected Windows OS folders.
- **UI & accessibility limits:** The shipped release is English-only (neutral `en-US` `.resx` resources in `src/MediaPlayer/Resources/Strings.resx`; no machine translations ship). A test-only pseudo-locale build (`-p:PseudoLocale=true`, generating `qps-ploc` accented/lengthened strings) verifies localization readiness and anti-clipping layouts in CI. See [docs/accessibility.md](docs/accessibility.md#known-limits).
- **Deinterlacing & bookmarks:** Deinterlacing relies on LibVLC's built-in deinterlace filter (`LibVLC` starts with `--deinterlace=-1 --deinterlace-mode=auto`; `Blend`, `Bob`, `Yadif`, and `Yadif 2x` force `:deinterlace=1`, and live switches call `libvlc_video_set_deinterlace`, reinitializing the player engine after a 300 ms debounce when returning to `Auto` after an explicit mode or `Off` because LibVLC 3.0's `libvlc_video_set_deinterlace` does not accept `"auto"`). Bookmark and resume-position reattachment on move/rename matches a partial version 2 content fingerprint (exact byte length plus SHA-256 of 64 KiB samples at the start, 25%, 50%, 75%, and end; legacy `v1:` rows re-key to `v2:` when their file is next opened) rather than a full-file hash, moving rows only when the previous path no longer exists on disk and copying rows independently when both files exist (so two distinct local files of identical length that share all five sampled 64 KiB regions would still collide or copy each other's rows, and edits that change file size or any sampled region will not reattach across a rename); both bookmarks and saved resume positions are cleared together via **Tools > Clean Cache...**. A jump during playback starts where VLC finds a place to start decoding; only a jump while paused is exact.
- **Subtitles, still frames & timing scope:** External subtitle loading and sidecar auto-load cover 25 LibVLC-supported local subtitle formats (`.txt` is excluded so plain-text notes beside a video are not auto-loaded), matching exact stems and language/variant suffixes in the video's folder, `Subs/` and `Subtitles/` subfolders, and any configured **Extra Subtitle Folders...** while skipping reparse points and rejecting non-local paths; still-frame capture saves PNG images with the brightness, contrast, saturation and gamma chosen under **Picture & Sound**. See [docs/VERIFICATION.md](docs/VERIFICATION.md) for the single-run hosted-runner CPU-only `FaceEval` per-clip timing measurement alongside the laptop figures above.

## Security

See [SECURITY.md](SECURITY.md) for private vulnerability reporting ([GitHub Security Advisories](https://github.com/mkduncan/Media-Player/security/advisories/new)) and a summary of safeguards implemented for playlist parsing, path validation, explicit `PATH` `ffmpeg`/`ffprobe` resolution, fail-closed SHA-256 model loading, DPAPI embedding encryption, CodeQL scanning, pinned CI actions, and single-instance IPC.

## Development Approach

The repository owner designs, specifies, reviews, and verifies the application and directs AI coding agents through implementation using the engineering conventions and invariants in [AGENTS.md](AGENTS.md). Changes are validated against strict compiler/analyzer settings (`TreatWarningsAsErrors`, `AnalysisLevel=latest`, `CheckForOverflowUnderflow`), xUnit test runs with 0 skipped tests (`843` test cases, `0` skipped, measured on `f904351` before the `v1.15.0` tag), `FaceEval` accuracy floor checks (`21/21` on `windows-2025`), live NuGet vulnerability auditing (`0` advisories), CodeQL static analysis (`0` open alerts), clean-profile Windows UI Automation verification (`windows-2025`, 5 sessions including a forced high-contrast session, a 3-chapter keyboard session, and a test-only `qps-ploc` pseudo-locale session with `ALL_UIA_CHECKS_PASSED=True`, [`tools/Test-CleanProfileUia.ps1`](tools/Test-CleanProfileUia.ps1)) recorded in [docs/manual-testing.md](docs/manual-testing.md), and 11-job Stryker.NET mutation testing across 18 core non-UI source files ([`docs/mutation-equivalents.md`](docs/mutation-equivalents.md)). Every CI and local verification record (with per-commit coverage, mutation scores, and workflow run URLs) is logged in [docs/VERIFICATION.md](docs/VERIFICATION.md).

## License

This project is licensed under the [MIT License](LICENSE).

Self-contained releases include [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) with full attribution and license texts for bundled dependencies, including:
- **LibVLC** and **LibVLCSharp** — LGPL-2.1-or-later
- **SQLitePCLRaw** — Apache-2.0 (bundling **SQLite**, Public Domain)
- **.NET Runtime**, **ONNX Runtime**, **Microsoft.Data.Sqlite**, **System.Numerics.Tensors**, and **Newtonsoft.Json** — MIT
