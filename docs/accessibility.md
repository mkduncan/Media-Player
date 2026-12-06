# Accessibility

This document records the accessibility checks, keyboard navigation coverage, contrast verification, screen-reader manual walkthrough procedure, and known limits for Media Player.

## Automated Checks (`tests/MediaPlayer.Tests`)

1. **Theme WCAG contrast verification** (`IconRendererTests.ThemePalette_MeetsWcagContrastTargetsInEveryTheme`):
   - Verified across all five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**):
     - Text foreground against window background, menu bar, control panel, playlist, filter input, hover/selected/pressed blends, empty-playlist hint, Keyboard Shortcuts group headers (`MainForm.GetShortcutGroupHeaderColors`), and the missing-FFmpeg notice banner all meet **WCAG AA >= 4.5:1**.
     - Active-mode icon accents and primary transport glyphs meet **WCAG 1.4.11 >= 3.0:1**.
2. **Keyboard Shortcuts dialog** (`RobustnessAndAccessibilityTests.KeyboardShortcutsDialog_RendersAllGroupsAndShortcutsWithAccessibleContrast`):
   - Constructs `MainForm.CreateKeyboardShortcutsDialog` for every `UITheme` and verifies that every group header and shortcut row meets **>= 4.5:1** contrast and that the list exposes a non-empty `AccessibleName`.
3. **Interactive control accessible names**:
   - `MainForm_AllInteractiveControlsHaveAccessibleNames_AndFfmpegNoticeDismisses` initializes `MainForm` in an isolated data directory and verifies that every `Button`, `TransportButton`, `TrackBar`, `ListView`, `TextBox`, `ComboBox`, `ProgressBar`, `MenuStrip`, and `StatusStrip` exposes a non-empty `AccessibleName` (including the missing-FFmpeg notice banner and its `Dismiss` button), that all v1.2 face-analysis menu items (`Scan Playlist for Faces`, `Auto-Scan Added Videos for Faces`, `Link Face Subjects Across Videos`, `Manage Face Subjects...`, `Clear Face Data...`) are present and named, and that every opt-in face toggle defaults to off.
   - `DatabaseViewerForm_AllInteractiveControlsHaveAccessibleNames` verifies every `Button`, `TextBox`, `ComboBox`, and `DataGridView` in `DatabaseViewerForm` exposes a non-empty `AccessibleName`.
   - `ManageFaceSubjectsForm_AllInteractiveControlsHaveAccessibleNamesAndContrast` verifies every `Button`, `TextBox`, `ListView`, and `Label` in `ManageFaceSubjectsForm` exposes a non-empty `AccessibleName` and meets **>= 4.5:1** button contrast in both Dark and Light themes.

## Live UI Automation Inspection

Inspected the running `MediaPlayer.exe` (`Windows 10 Pro x64 10.0.19045`) through Windows UI Automation (`System.Windows.Automation`, the accessibility tree consumed by Windows Narrator and NVDA):

- **Main window:** Every interactive UIA element (`Button`, `Edit`, `ComboBox`, `Slider`, `List`, `MenuBar`, `MenuItem`) exposes a non-empty `Name` — **0 unnamed controls**.
- **View and Tools face controls:** Named menu items `Enable Face Detection`, `Show Face Bounding Boxes`, `Estimate Age and Gender`, `Estimate Race / Ethnicity`, `Auto-Scan Added Videos for Faces`, `Link Face Subjects Across Videos`, `Scan Playlist for Faces...`, `Manage Face Subjects...`, and `Clear Face Data...` are all keyboard- and UIA-invokable.
- **Missing-FFmpeg notice:** Confirmed `FFmpeg unavailable notice` and `Dismiss FFmpeg notice` appear in the UIA tree when `ffprobe` is absent on `PATH`, and invoking `Dismiss` removes the banner cleanly.

## Keyboard-Only Operation

Every primary workflow can be driven without a mouse:

| Area | Keys | Behavior |
| --- | --- | --- |
| Menu bar | `Alt`, `Alt+F`, `Alt+P`, `Alt+V`, `Alt+T`, `Alt+H` | Opens File, Playback, View, Tools, and Help menus |
| Playback transport | `Space` / `Ctrl+P`, `Ctrl+Shift+S`, `N` / `Ctrl+N`, `P` / `Ctrl+B`, `Left`/`Right`, `Shift+Left`/`Shift+Right`, `[`/`]`, `Up`/`Down`, `M` | Full playback, seek, speed, volume, and mute control; `Space` respects focused buttons instead of hijacking activation |
| Transport mode pickers | `Tab` to Mute / Shuffle / Repeat + `Shift+F10` or `Apps` | Opens the mode context menu via keyboard |
| Playlist & filter | `Ctrl+F`, `Tab`, `Up`/`Down`, `Enter`, `Delete`, `Ctrl+Up`/`Ctrl+Down` | Focuses filter box (suppressing single-key playback hotkeys while typing), navigates/plays/removes items, adjusts volume without losing playlist focus |
| Face Subjects manager | `Alt+T` → `Manage Face Subjects...`, `Tab`, `Up`/`Down`, `Alt+N`, `Alt+R`, `Alt+M`, `Esc` | Selects subjects, edits custom name, renames or merges selected subjects, and closes the dialog |
| Full screen & dialogs | `F` / `F11`, `Esc`, `F1` | Enters/exits full screen even while the menu bar is hidden; `F1` opens Keyboard Shortcuts; `Esc` closes Keyboard Shortcuts, Manage Face Subjects, and Database Viewer |
| Dismissible FFmpeg notice | `Tab` to `Dismiss` + `Space` / `Enter` | Dismisses the banner for the session |

## Manual Screen-Reader Walkthrough (Narrator / NVDA)

Before cutting a public release on an interactive desktop with audio output, run this short walkthrough with **Windows Narrator (`Win+Ctrl+Enter`)** or **NVDA**:

1. Launch `MediaPlayer.exe` and `Tab` through the main window: confirm the playlist, filter text box, filter field combo box, transport buttons, seek slider, and volume slider announce their exact names and states.
2. Press `Alt+V` and arrow through the View menu: confirm all face-analysis toggles announce checked/unchecked state and default to unchecked on a fresh profile.
3. Press `Alt+T` → `Manage Face Subjects...`: confirm the list view announces subject rows, `Alt+N` focuses `Subject name`, `Alt+R` announces `Rename`, `Alt+M` announces `Merge Selected`, and `Esc` returns focus cleanly to the main window.
4. Press `F1`: confirm Keyboard Shortcuts opens without announcing a focus trap on group headers and closes cleanly on `Esc`.
5. Press `Ctrl+F`, type `gender:female` or `uncertain`, press `Tab` into the playlist, and verify filtered rows announce normally.

## Known Limits

- **Live screen-reader audio pass:** Automated UI Automation tree verification confirms the exact names, roles, and invokable patterns Windows Narrator and NVDA consume, but live spoken announcement quality and reading cadence with Narrator/NVDA audio enabled have **not** been verified by ear in this automated environment.
- **Native WinForms `TrackBar` value announcements:** Seek and volume sliders rely on standard WinForms `TrackBar` UIA providers; time/percentage tooltips appear on pointer interaction while UIA exposes the numeric slider value.
