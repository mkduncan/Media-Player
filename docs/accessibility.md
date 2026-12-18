# Accessibility

This document records the accessibility checks, keyboard navigation coverage, contrast verification, screen-reader manual walkthrough procedure, and known limits for Media Player.

## Automated Checks (`tests/MediaPlayer.Tests`)

1. **Theme & live-control WCAG contrast verification** (`IconRendererTests.ThemePalette_MeetsWcagContrastTargetsInEveryTheme`, `RobustnessAndAccessibilityTests.MainForm_LiveControlColorsPanelsAndTabOrder_MeetAccessibilityRequirements`):
   - Verified across all five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**):
     - Theme palette text foregrounds and live constructed `MainForm` controls (FFmpeg notice banner, playlist filter box, status strip label, Keyboard Shortcuts group headers via `MainForm.GetShortcutGroupHeaderColors`) meet **WCAG AA >= 4.5:1**.
     - Active-mode icon accents and primary transport glyphs meet **WCAG 1.4.11 >= 3.0:1**.
2. **Keyboard Shortcuts dialog** (`RobustnessAndAccessibilityTests.KeyboardShortcutsDialog_RendersAllGroupsAndShortcutsWithAccessibleContrast`, `KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates_AndMatchesReadmeTable`):
   - Constructs `MainForm.CreateKeyboardShortcutsDialog` for every `UITheme`, verifies **>= 4.5:1** contrast on every group header and shortcut row, verifies the list exposes a non-empty `AccessibleName`, and checks one-to-one parity between `MainForm.KeyboardShortcuts` and the `README.md` table.
3. **Interactive control accessible names, named panels, and tab order**:
   - `MainForm_AllInteractiveControlsHaveAccessibleNames_AndFfmpegNoticeDismisses` initializes `MainForm` in an isolated data directory and verifies that every interactive `Button`, `TransportButton`, `TrackBar` (`SeekTrackBar`), `ListView`, `TextBox`, `ComboBox`, `ProgressBar`, `MenuStrip`, and `StatusStrip` exposes a non-empty `AccessibleName`, that all face-analysis menu items (`Scan Playlist for Faces`, `Rescan Playlist for Faces`, `Auto-Scan Added Videos for Faces`, `Link Face Subjects Across Videos`, `Manage Face Subjects...`, `Clear Face Data...`) are present and named, and that every opt-in face toggle defaults to off.
   - `MainForm_LiveControlColorsPanelsAndTabOrder_MeetAccessibilityRequirements` verifies live control contrast (`>= 4.5:1`) across all five themes, checks the named container `Panel`s (`Playback controls`, `Playlist container`, `Video container`), and verifies deterministic tab-index order across the primary regions (`Playlist` → `Transport` → `Seek` → `Volume`, with the filter input reachable via `Ctrl+F` and Tab). `SeekTrackBar` preserves native `AccessibleRole.Slider`, handles keyboard `Scroll` seeking (`PlaybackBackendAndConformanceTests`), and exposes formatted `"mm:ss / mm:ss"` playback time in `AccessibleDescription` (`AccessibleTimeValue`).
   - `UiConformanceTests` verifies main-menu keyboard access (`View > Sort By`, `View > Columns`, `File > Clear Playlist...`, `File > Open File Location`), `ComboBox` arrow/typing key preservation (`UiInputFocus`), and keyboard `WM_CONTEXTMENU` (`Shift+F10` / `Apps`, `lParam == -1`) on `PlaylistListView`.
   - `DatabaseViewerForm_AllInteractiveControlsHaveAccessibleNames`, `ManageFaceSubjectsForm_AllInteractiveControlsHaveAccessibleNamesAndContrast`, and `PlaybackFeatures150Tests.PictureAndSoundForm_ControlsPresetsResetAndContrastAcrossThemes_MeetAccessibilityRequirements` verify every interactive control across all three dialogs exposes a non-empty `AccessibleName` (`21` named controls with `TabStop = true` in `Picture & Sound`, including `Crop preset` and `Zoom to fill`), meets **>= 4.5:1** contrast across all five themes, and adapts cleanly to High Contrast `SystemColors`.
   - `PlaybackFeatures150Tests.MainForm_ResumeChaptersAndCleanCacheBehavior_WorkDeterministically` verifies **Playback > Resume Playback**, **Playback > Picture & Sound...** (`Ctrl+E`), and conditional **Playback > Chapters** visibility/items (`Ctrl+Shift+N` / `Ctrl+Shift+P`) against the fake playback backend. Starting in `v1.5.1`, `tools/Test-CleanProfileUia.ps1` runs 4 sessions: confirming `0` unnamed controls and `AutomationElement.FocusedElement` landing on all `18/18` focusable main-window controls (`12` core HWND controls + `6` `MenuBar` items; the remaining `4` of `22` checked controls are non-focusable status/time labels) in every session, verifying `Picture & Sound` (`Ctrl+E` open, `Esc` close, focus confirmed on all `21/21` named focusable controls in `v1.6.0`, `19/19` in `v1.5.1`), and (Session 4) opening a 3-chapter MKV clip to exercise **Playback > Chapters** (chapter list, next, previous) via keyboard. *(In `v1.5.0`, the script only asserted that `Chapters` stayed hidden when no chaptered media was loaded and confirmed focus on `5` of `19` controls inside `Picture & Sound`.)*
4. **Windows High Contrast support** (`HighContrastThemeTests`, `tools/Test-CleanProfileUia.ps1`):
   - `ThemeManager.ResolveThemeColors` switches all forms, owner-drawn controls (`PlaylistListView`, `TransportButton`, `SeekTrackBar`, `ThumbnailPlaceholder`, `FaceOverlayForm`), menus (`ThemedToolStripRenderer`), and dialogs (`DatabaseViewerForm`, `ManageFaceSubjectsForm`, `KeyboardShortcutsForm`, `PictureAndSoundForm`) to `SystemColors` when Windows High Contrast is active, and responds live to `SystemEvents.UserPreferenceChanged` without restarting or overwriting the saved custom theme.
   - `tools/Test-CleanProfileUia.ps1` runs a forced high-contrast session (Session 3) with `MEDIAPLAYER_FORCE_HIGH_CONTRAST=1`, verifying `0` unnamed controls, `Seek` `Slider` + `ValuePattern`, and (starting in `v1.5.1`) confirming `AutomationElement.FocusedElement` lands on all `18/18` focusable controls after `SetFocus()`. `HighContrastThemeTests.MainForm_WithForcedHighContrastEnv_RendersGridSeekBarAndDialogInSystemColors` also samples rendered pixels from the playlist grid client area, seek bar background, and `KeyboardShortcutsForm` named rows against `SystemColors` (tolerance `±4` per channel). *(In `v1.4.0`/`v1.5.0`, the test compared `BackColor`/`ForeColor` properties without inspecting pixels, Session 2 ran no per-control focus checks, and Session 3 confirmed focus on `5` of `12` targeted interactive controls.)*

## Live UI Automation Inspection

Recorded on `Windows 10 Pro x64 (10.0.19045)` against `MediaPlayer.exe` through Windows UI Automation (`System.Windows.Automation`, the accessibility tree consumed by Windows Narrator and NVDA):

- **Main window:** Every interactive UIA element (`Button`, `Edit`, `ComboBox`, `Slider`, `List`, `MenuBar`, `MenuItem`) exposes a non-empty `Name` — **0 unnamed controls**.
- **View and Tools face controls:** Named menu items `Enable Face Detection`, `Show Face Bounding Boxes`, `Estimate Age and Gender`, `Estimate Race / Ethnicity`, `Auto-Scan Added Videos for Faces`, `Link Face Subjects Across Videos`, `Scan Playlist for Faces`, `Rescan Playlist for Faces`, `Manage Face Subjects...`, and `Clear Face Data...` are keyboard- and UIA-invokable; modal dialogs launched from menu commands defer via `BeginInvoke` so UIA `InvokePattern` never blocks.
- **Missing-FFmpeg notice:** Confirmed `FFmpeg unavailable notice` and `Dismiss FFmpeg notice` appear in the UIA tree when `ffprobe` is absent on `PATH`, and invoking `Dismiss` removes the banner cleanly.

## Keyboard-Only Operation

Every primary workflow can be driven without a mouse:

| Area | Keys | Behavior |
| --- | --- | --- |
| Menu bar | `Alt`, `Alt+F`, `Alt+P`, `Alt+V`, `Alt+T`, `Alt+H` | Opens File, Playback (`Chapters`, `Subtitles`, `Audio Track`, `Audio Normalization`, `Picture & Sound...`, `Resume Playback`), View (`Sort By`, `Columns`, `Playlist View`, `Theme`, face toggles), Tools, and Help menus |
| Playback transport & seek | `Space` / `Ctrl+P`, `Ctrl+Shift+S`, `N` / `Ctrl+N`, `P` / `Ctrl+B`, `Ctrl+Shift+N` / `Ctrl+Shift+P`, `Ctrl+E`, `C`, `Z`, `Left`/`Right`, `Shift+Left`/`Shift+Right`, `[`/`]`, `Up`/`Down`, `M` | Full playback, chapter jump, `Picture & Sound` dialog (`Ctrl+E`), crop preset cycle (`C`), zoom-to-fill toggle (`Z`), seek, speed, volume, and mute control; focusing the `Seek` slider (`SeekTrackBar`) lets `Left`/`Right`/`PageUp`/`PageDown`/`Home`/`End` seek directly via keyboard/UIA; `Space` activates focused buttons normally |
| Transport mode pickers | `Tab` to Mute / Shuffle / Repeat + `Shift+F10` or `Apps` | Opens the mode context menu via keyboard |
| Playlist, sorting, columns & filter | `Ctrl+F`, `Tab`, `Up`/`Down`, `Enter`, `Delete`, `Ctrl+Up`/`Ctrl+Down`, `Shift+F10` / `Apps`, `Alt+V` → `Sort By` / `Columns`, `Alt+F` → `Clear Playlist...` / `Open File Location` | Focuses filter box (suppressing single-key hotkeys while typing), preserves arrow/typing keys inside the filter-field `ComboBox`, opens playlist context menu via keyboard, sorts and toggles columns from the main menu, and reserves `Left`/`Right` for item navigation in Thumbnails view |
| Face Subjects manager | `Alt+T` → `Manage Face Subjects...`, `Tab`, `Up`/`Down`, `Alt+N`, `Alt+R`, `Alt+M`, `Esc` | Selects subjects, edits custom name, renames or merges selected subjects, and closes the dialog |
| Full screen & dialogs | `F` / `F11`, `Esc`, `Ctrl+E`, `F1` | Enters/exits full screen even while the menu bar is hidden; `Ctrl+E` opens `Picture & Sound`; `F1` opens Keyboard Shortcuts; `Esc` closes `Picture & Sound`, Keyboard Shortcuts, Manage Face Subjects, and Database Viewer |
| Dismissible FFmpeg notice | `Tab` to `Dismiss` + `Space` / `Enter` | Dismisses the banner for the session |

## Manual Screen-Reader Walkthrough (Narrator / NVDA)

Before publishing a public release on an interactive desktop with audio output, run this short walkthrough with **Windows Narrator (`Win+Ctrl+Enter`)** or **NVDA**:

1. Launch `MediaPlayer.exe` and `Tab` through the main window: confirm the playlist, filter text box, filter field combo box, transport buttons, `Seek` slider (native `Slider` role with formatted `"mm:ss / mm:ss"` description), and volume slider announce their exact names and states.
2. Press `Alt+V` and navigate **Sort By**, **Columns**, and the face-analysis toggles: confirm all face-analysis toggles announce checked/unchecked state and default to unchecked on a fresh profile.
3. Press `Alt+T` → `Manage Face Subjects...`: confirm the list view announces subject rows, `Alt+N` focuses `Subject name`, `Alt+R` announces `Rename`, `Alt+M` announces `Merge Selected`, and `Esc` returns focus cleanly to the main window.
4. Press `F1`: confirm `Keyboard Shortcuts...` opens without a focus trap on group headers and closes cleanly on `Esc`.
5. Press `Ctrl+F`, type `gender:female` or `uncertain`, press `Tab` into the filter field selector (confirm `Up`/`Down` changes the field without changing volume), then `Tab` into the playlist and verify filtered rows announce normally.

## Known Limits

- **Live screen-reader audio pass pending:** Automated UI Automation tree verification confirms the exact names, roles, formatted `Seek` value, and invokable patterns Windows Narrator and NVDA consume, but live spoken announcement quality and reading cadence with Narrator/NVDA audio enabled have **not** yet been audited by ear.
- **Volume slider value announcements:** The `Seek` slider (`SeekTrackBar`) keeps the native WinForms `TrackBar` `Slider` provider (percentage UIA `ValuePattern`) while publishing formatted `"mm:ss / mm:ss"` playback time in `AccessibleDescription`; the volume slider relies on the standard WinForms `TrackBar` provider (numeric `0–100`) with percentage tooltips on pointer drag.
- **Column drag-reordering:** Column visibility and sort keys are keyboard-accessible via `View > Columns` and `View > Sort By`; dragging column headers to reorder display positions remains pointer-only.
